using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Windows.Automation;
using System.Windows.Forms;

partial class Arc
{
    // ===================== Global / Shared State =====================
    protected override bool ShowWithoutActivation { get { return true; } }
    protected override CreateParams CreateParams
    {
        get
        {
            var c = base.CreateParams;
            c.ExStyle |= OVERLAY_EXSTYLE;
            return c;
        }
    }

    static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory;
    static readonly string LogPath = Path.Combine(BaseDir, "status.txt");
    static readonly Stopwatch Clock = Stopwatch.StartNew();

    const int L = 20, T = 96;
    const int MoveSettleMs = 140;
    const double SideTrackIntervalMs = 1000.0/120.0;
    const int SideScrollHoldMs = 420;
    const int SideInertiaQuietMs = 260;

    static long NowUnix() { return (long)(DateTime.UtcNow - new DateTime(1970, 1, 1)).TotalSeconds; }

    static Color C(int a, int rgb)
    {
        return Color.FromArgb(Math.Max(0, Math.Min(255, a)), Color.FromArgb(rgb));
    }

    static float U(Random r) { return (float)r.NextDouble(); }
    static float S(double a) { return (float)Math.Sin(a); }

    static void Stroke(Graphics g, GraphicsPath p, int col, int a, float w)
    {
        if (a <= 0) return;
        using (var pen = new Pen(C(a, col), w))
        {
            pen.LineJoin = LineJoin.Round;
            pen.StartCap = pen.EndCap = LineCap.Round;
            g.DrawPath(pen, p);
        }
    }

    static GraphicsPath Rim(float x, float y, float w, float h, float r)
    {
        var p = new GraphicsPath();
        float d = Math.Min(r * 2, Math.Min(w, h));
        if (d < 2f) { p.AddRectangle(new RectangleF(x, y, w, h)); return p; }
        p.AddArc(x, y, d, d, 180, 90);
        p.AddArc(x + w - d, y, d, d, 270, 90);
        p.AddArc(x + w - d, y + h - d, d, d, 0, 90);
        p.AddArc(x, y + h - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    static void Bloom(Graphics g, float x, float y, float w, float h, int rgb, int alpha)
    {
        if (alpha <= 1 || w < 1f || h < 1f) return;
        using (var p = new GraphicsPath())
        {
            p.AddEllipse(x - w, y - h, 2 * w, 2 * h);
            using (var b = new PathGradientBrush(p))
            {
                b.CenterColor = C(alpha, rgb);
                b.SurroundColors = new[] { C(0, rgb) };
                g.FillPath(b, p);
            }
        }
    }

    static void SplitUp(Random r, List<PointF> pts, PointF a, PointF b, float k, int level)
    {
        if (level == 0)
        {
            if (b.Y > 0) b.Y = -b.Y * 0.55f;
            pts.Add(b);
            return;
        }
        var m = new PointF((a.X + b.X) / 2f + (U(r) - 0.5f) * k * 0.58f, (a.Y + b.Y) / 2f + (U(r) - 0.5f) * k);
        SplitUp(r, pts, a, m, k * 0.59f, level - 1);
        SplitUp(r, pts, m, b, k * 0.59f, level - 1);
    }

    static void SplitDown(Random r, List<PointF> pts, PointF a, PointF b, float k, int level, float minY, float maxY)
    {
        if (level == 0)
        {
            if (b.Y < minY) b.Y = minY;
            if (b.Y > maxY) b.Y = maxY;
            pts.Add(b);
            return;
        }
        var m = new PointF((a.X + b.X) / 2f + (U(r) - 0.5f) * k * 0.55f, (a.Y + b.Y) / 2f + (U(r) - 0.5f) * k);
        SplitDown(r, pts, a, m, k * 0.58f, level - 1, minY, maxY);
        SplitDown(r, pts, m, b, k * 0.58f, level - 1, minY, maxY);
    }

    // ===================== SQLite Metadata Cache (Recency Heat Only) =====================
    static Dictionary<string, long> times = new Dictionary<string, long>();
    static Dictionary<string, long> ended = new Dictionary<string, long>();
    static Dictionary<string, long> projects = new Dictionary<string, long>();
    static long nextDbCheckMs = -1;
    static DateTime lastDbWriteUtc = DateTime.MinValue;

    static void ReadTimes()
    {
        long nowMs = Clock.ElapsedMilliseconds;
        if (nowMs < nextDbCheckMs) return;
        nextDbCheckMs = nowMs + 5000;

        IntPtr db = IntPtr.Zero, stmt = IntPtr.Zero;
        try
        {
            var path = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex", "state_5.sqlite");
            if (!File.Exists(path)) return;
            DateTime mtime = File.GetLastWriteTimeUtc(path);
            DateTime walTime = File.GetLastWriteTimeUtc(path + "-wal");
            if (walTime > mtime) mtime = walTime;
            if (mtime == lastDbWriteUtc && times.Count > 0) return;

            if (sqlite3_open_v2(Encoding.UTF8.GetBytes(path + "\0"), out db, 1, IntPtr.Zero) != 0) return;
            if (sqlite3_prepare16_v2(db, "SELECT coalesce(nullif(name,''),title),coalesce(recency_at,updated_at),cwd FROM threads WHERE archived=0", -1, out stmt, IntPtr.Zero) != 0) return;

            var folders = new Dictionary<string, long>();
            var paths = new Dictionary<string, string>();
            var map = new Dictionary<string, long>();
            int rc;
            while ((rc = sqlite3_step(stmt)) == 100)
            {
                string pathName = Marshal.PtrToStringUni(sqlite3_column_text16(stmt, 2)) ?? "";
                if (pathName.Length > 4 && pathName[2] == '?') pathName = pathName.Substring(4);
                string folder = pathName.TrimEnd('\\', '/');
                folder = folder.Substring(1 + Math.Max(folder.LastIndexOf('\\'), folder.LastIndexOf('/')));
                if (folder.Length > 0)
                {
                    if (!folders.ContainsKey(folder)) { folders[folder] = 0; paths[folder] = pathName; }
                    folders[folder] = paths[folder] == pathName ? Math.Max(folders[folder], sqlite3_column_int64(stmt, 1)) : 0;
                }
                string name = Marshal.PtrToStringUni(sqlite3_column_text16(stmt, 0));
                if (string.IsNullOrWhiteSpace(name)) continue;
                name = name.Trim();
                map[name] = map.ContainsKey(name) ? 0 : sqlite3_column_int64(stmt, 1);
            }
            if (rc == 101)
            {
                times = map;
                projects = folders;
                lastDbWriteUtc = mtime;
            }
        }
        catch { }
        finally
        {
            if (stmt != IntPtr.Zero) sqlite3_finalize(stmt);
            if (db != IntPtr.Zero) sqlite3_close(db);
        }
    }

    // ===================== Geometry & Row Clipping Helpers =====================
    static Rectangle Box(System.Windows.Rect r)
    {
        if (r.IsEmpty || double.IsInfinity(r.X) || double.IsInfinity(r.Y) || double.IsNaN(r.X)) return Rectangle.Empty;
        return new Rectangle((int)Math.Round(r.X), (int)Math.Round(r.Y), (int)Math.Round(r.Width), (int)Math.Round(r.Height));
    }

    static float GetWindowDpiScale(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero) return 1f;
        try
        {
            uint dpi = GetDpiForWindow(hwnd);
            if (dpi >= 72 && dpi <= 480) return dpi / 96f;
        }
        catch { }
        return 1f;
    }

    static Rectangle GetClientScreenRect(IntPtr hwnd, Rectangle fallbackWin)
    {
        RECT cr;
        if (hwnd != IntPtr.Zero && GetClientRect(hwnd, out cr))
        {
            var pt = new Point(cr.Left, cr.Top);
            if (ClientToScreen(hwnd, ref pt))
            {
                var r = new Rectangle(pt.X, pt.Y, cr.Right - cr.Left, cr.Bottom - cr.Top);
                if (r.Width > 80 && r.Height > 80) return r;
            }
        }
        return fallbackWin;
    }

    static Rectangle GetWindowScreenRect(IntPtr hwnd)
    {
        RECT wr;
        if (hwnd != IntPtr.Zero && GetWindowRect(hwnd, out wr))
        {
            return Rectangle.FromLTRB(wr.Left, wr.Top, wr.Right, wr.Bottom);
        }
        return Rectangle.Empty;
    }

    static bool IsValidRowGeometry(Rectangle rowBox, float dpiScale, bool isFolder)
    {
        if (rowBox.IsEmpty) return false;
        int minW = (int)Math.Round((isFolder ? 90 : 110) * dpiScale);
        int minH = (int)Math.Round((isFolder ? 18 : 20) * dpiScale);
        int maxH = (int)Math.Round((isFolder ? 96 : 110) * dpiScale);
        return rowBox.Width >= minW && rowBox.Height >= minH && rowBox.Height <= maxH;
    }

    static bool IsRowIntersectingClip(Rectangle rowBox, Rectangle clip, float dpiScale, bool isFolder)
    {
        if (rowBox.IsEmpty || clip.IsEmpty) return false;
        int minW = (int)Math.Round((isFolder ? 90 : 110) * dpiScale);
        int minH = (int)Math.Round(12 * dpiScale);
        int maxH = (int)Math.Round((isFolder ? 96 : 120) * dpiScale);
        if (rowBox.Width < minW || rowBox.Height < minH || rowBox.Height > maxH) return false;
        int padX = Math.Max(6, (int)Math.Round(12 * dpiScale));
        if (rowBox.Left < clip.Left - padX || rowBox.Right > clip.Right + padX) return false;
        Rectangle inter = Rectangle.Intersect(rowBox, clip);
        int minVisH = Math.Max(2, (int)Math.Round(2 * dpiScale));
        return inter.Height >= minVisH && inter.Width >= minW / 2;
    }

    static bool IsScrollOverflowClassName(string className)
    {
        if (string.IsNullOrEmpty(className)) return false;
        string lower = className.ToLowerInvariant();
        return lower.Contains("overflow-y-auto")
            || lower.Contains("overflow-auto")
            || lower.Contains("overflow-y-scroll")
            || lower.Contains("overflow-scroll")
            || lower.Contains("scroller")
            || lower.Contains("scrollable")
            || lower.Contains("scroll-area");
    }

    static ScrollAncestorCandidate SelectScrollableAncestorCandidate(
        List<ScrollAncestorCandidate> candidates,
        List<Rectangle> seedRows,
        Rectangle clientRect,
        Rectangle editorRect,
        int menuBarLineY,
        int topFixedBottom,
        int footerTop,
        float dpiScale)
    {
        if (candidates == null || candidates.Count == 0 || clientRect.IsEmpty) return null;
        float scale = dpiScale > 0.25f ? dpiScale : 1f;
        int minW = (int)Math.Round(130 * scale);
        int minH = (int)Math.Round(120 * scale);
        int maxRight = editorRect.IsEmpty ? clientRect.Right : editorRect.Left + (int)Math.Round(24 * scale);
        int maxW = (int)Math.Round(clientRect.Width * 0.65);

        ScrollAncestorCandidate best = null;
        int bestScore = int.MinValue;

        for (int i = 0; i < candidates.Count; i++)
        {
            var c = candidates[i];
            Rectangle r = c.Bounds;
            if (r.IsEmpty) continue;
            if (r.Width < minW || r.Width > maxW || r.Right > maxRight) continue;
            if (r.Height < minH) continue;
            // Viewport ancestor must fit vertically within client bounds (inner scrolling content overflows client)
            if (r.Top < clientRect.Top - (int)(6 * scale) || r.Bottom > clientRect.Bottom + (int)(6 * scale)) continue;
            if (r.Height > clientRect.Height + (int)(12 * scale)) continue;

            int score = 0;

            int containedSeeds = 0;
            if (seedRows != null && seedRows.Count > 0)
            {
                for (int s = 0; s < seedRows.Count; s++)
                {
                    Rectangle sr = seedRows[s];
                    if (sr.Top >= r.Top - (int)(8 * scale) && sr.Bottom <= r.Bottom + (int)(8 * scale)
                        && sr.Left >= r.Left - (int)(12 * scale) && sr.Right <= r.Right + (int)(12 * scale))
                    {
                        containedSeeds++;
                    }
                }
                if (seedRows.Count >= 2)
                {
                    if (containedSeeds == seedRows.Count) score += 45;
                    else if (containedSeeds > 0) score -= 30;
                    else score -= 60;
                }
                else if (containedSeeds >= 1)
                {
                    score += 15;
                }
            }

            if (c.ClipsOverflowChild) score += 65;
            if (IsScrollOverflowClassName(c.ClassName)) score += 45;
            if (c.HasScrollPattern) score += 30;

            if (topFixedBottom > 0 && r.Top >= topFixedBottom - (int)(8 * scale)) score += 25;
            else if (r.Top > menuBarLineY + (int)(36 * scale)) score += 18;

            if (footerTop > 0 && r.Bottom <= footerTop + (int)(8 * scale)) score += 25;
            else if (r.Bottom < clientRect.Bottom - (int)(24 * scale)) score += 15;

            int topEdge = Math.Max(clientRect.Top, menuBarLineY);
            if (r.Top <= topEdge + (int)(8 * scale)) score -= 22;
            if (r.Bottom >= clientRect.Bottom - (int)(8 * scale)) score -= 18;

            score -= c.Depth * 2;

            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }
        return best;
    }

    static Rectangle ComputeSidebarClipBounds(
        Rectangle ancestorRect,
        Rectangle clientRect,
        int panelLeft,
        int menuBarLineY,
        int topFixedBottom,
        int footerTop,
        float dpiScale)
    {
        if (clientRect.IsEmpty) return Rectangle.Empty;
        float scale = dpiScale > 0.25f ? dpiScale : 1f;
        int left = clientRect.Left;
        int right = Math.Max(clientRect.Left + 20, panelLeft);
        int top = Math.Max(clientRect.Top + (int)Math.Round(40 * scale), menuBarLineY + (int)Math.Round(4 * scale));
        int bottom = clientRect.Bottom - (int)Math.Round(12 * scale);

        if (!ancestorRect.IsEmpty && ancestorRect.Width >= (int)(100 * scale) && ancestorRect.Height >= (int)(100 * scale))
        {
            left = Math.Max(left, ancestorRect.Left);
            right = Math.Min(right, ancestorRect.Right);
            top = Math.Max(top, ancestorRect.Top);
            bottom = Math.Min(bottom, ancestorRect.Bottom);
        }

        if (topFixedBottom > top && topFixedBottom < bottom - (int)(60 * scale))
        {
            top = topFixedBottom;
        }
        if (footerTop > top + (int)(60 * scale) && footerTop < bottom)
        {
            bottom = footerTop;
        }

        if (bottom > top + (int)(24 * scale) && right > left + (int)(80 * scale))
        {
            return Rectangle.FromLTRB(left, top, right, bottom);
        }
        return Rectangle.Empty;
    }

    static void ComputeTopChromeGeometry(Scene sc, int menuBarDetectedBottom)
    {
        float scale = sc.DpiScale;
        Rectangle client = sc.ClientRect;
        if (client.IsEmpty) return;

        int menuY;
        if (menuBarDetectedBottom > client.Top + (int)(18 * scale) && menuBarDetectedBottom < client.Top + (int)(62 * scale))
        {
            menuY = menuBarDetectedBottom;
        }
        else if (!sc.HeaderRect.IsEmpty && sc.HeaderRect.Top > client.Top + (int)(20 * scale) && sc.HeaderRect.Top < client.Top + (int)(62 * scale))
        {
            menuY = sc.HeaderRect.Top - 1;
        }
        else
        {
            menuY = client.Top + (int)Math.Round(34 * scale);
        }
        sc.MenuBarLineY = menuY;

        int headY = 0;
        int headLeft = 0;
        int headRight = 0;
        if (!sc.HeaderRect.IsEmpty)
        {
            headY = sc.HeaderRect.Bottom - (int)Math.Round(2 * scale);
            int panelLeft = !sc.ChatPanelRect.IsEmpty ? sc.ChatPanelRect.Left : Math.Max(client.Left, sc.EditorRect.Left - (int)(12 * scale));
            headLeft = Math.Max(panelLeft + (int)(6 * scale), Math.Min(sc.HeaderRect.Left - (int)(6 * scale), panelLeft + (int)(16 * scale)));
            headRight = client.Right - (int)(12 * scale);
            if (headRight - headLeft < 80)
            {
                headLeft = sc.HeaderRect.Left;
                headRight = sc.HeaderRect.Right;
            }
        }
        sc.HeaderLineY = headY;
        sc.HeaderLineLeft = headLeft;
        sc.HeaderLineRight = headRight;

        int topBound = Math.Max(client.Top, menuY - (int)Math.Round(5 * scale));
        int bottomBase = headY > 0 ? Math.Max(menuY, headY) : menuY;
        int bottomBound = Math.Min(client.Bottom, bottomBase + (int)Math.Round(22 * scale));
        if (bottomBound > topBound + 6 && client.Width > 80)
        {
            sc.TopChromeBounds = Rectangle.FromLTRB(client.Left, topBound, client.Right, bottomBound);
        }
        else
        {
            sc.TopChromeBounds = Rectangle.Empty;
        }
    }
}
