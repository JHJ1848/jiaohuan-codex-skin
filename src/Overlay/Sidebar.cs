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
    // ===================== Data Structures =====================
    sealed class Row
    {
        public Rectangle Box;
        public long When;
        public bool Current;
        public bool Working;
        public float Recency;
        public bool Folder;
        public string Key;
        public int NominalHeight;
    }

    sealed class SidebarSnapshot
    {
        public long ScanAt;
        public Rectangle[] Toggles=new Rectangle[0];
        public long LayoutEpoch;
        public long Version;
        public long StampMs;
        public Rectangle WinRect;
        public Rectangle SidebarClip;
        public Rectangle SidebarZone;
        public Rectangle SidebarUnion;
        public List<Rectangle> Nav = new List<Rectangle>();
        public List<Row> Rows = new List<Row>();
        public bool Valid;
    }

    sealed class ScrollAncestorCandidate
    {
        public object Handle;
        public Rectangle Bounds;
        public string ClassName;
        public bool HasScrollPattern;
        public bool ClipsOverflowChild;
        public int Depth;
    }

    struct ElementProbeResult
    {
        public bool Available;
        public bool IsOffscreen;
        public Rectangle Bounds;
    }

    sealed class TrackedSidebarItem
    {
        public object Handle;
        public string Key;
        public bool Folder;
        public bool Current;
        public bool Working;
        public float Recency;
        public long When;
        public Rectangle LiveBox;
        public int NominalHeight;
        public bool IsSticky;
        public bool Alive = true;
    }

    sealed class TrackedNavItem
    {
        public Rectangle LiveBox;
    }

    sealed class SidebarTrackEngine
    {
        public long ScanAt;
        public Rectangle[] Toggles=new Rectangle[0];
        public int ToggleShift;
        public readonly List<TrackedSidebarItem> ThreadRows = new List<TrackedSidebarItem>();
        public readonly List<TrackedSidebarItem> FolderRows = new List<TrackedSidebarItem>();
        public readonly List<TrackedSidebarItem> AnchorPool = new List<TrackedSidebarItem>();
        public readonly List<TrackedNavItem> NavItems = new List<TrackedNavItem>();
        public Rectangle ViewportClip = Rectangle.Empty;
        public Rectangle SidebarZone = Rectangle.Empty;
        public Rectangle WinRect = Rectangle.Empty;
        public long LayoutEpoch;
        public float DpiScale = 1f;
        public int CumulativeScrollAbs;
        public int RoundRobinCursor;
        public int TickCounter;
        public bool HasValidAnchors;

        public void Reset()
        {
            ThreadRows.Clear();
            FolderRows.Clear();
            AnchorPool.Clear();
            NavItems.Clear();
            ViewportClip = Rectangle.Empty;
            SidebarZone = Rectangle.Empty;
            WinRect = Rectangle.Empty;
            CumulativeScrollAbs = 0;
            RoundRobinCursor = 0;
            TickCounter = 0;
            HasValidAnchors = false;
            Toggles=new Rectangle[0];ToggleShift=0;ScanAt=0;
        }

        public void ReplaceFromScan(
            List<TrackedSidebarItem> threads,
            List<TrackedSidebarItem> folders,
            List<TrackedSidebarItem> anchors,
            List<TrackedNavItem> navs,
            Rectangle clip,
            Rectangle zone,
            Rectangle winRect,
            long layoutEpochVal,
            float dpiScale)
        {
            ThreadRows.Clear();
            if (threads != null) ThreadRows.AddRange(threads);
            FolderRows.Clear();
            if (folders != null) FolderRows.AddRange(folders);
            AnchorPool.Clear();
            if (anchors != null) AnchorPool.AddRange(anchors);
            NavItems.Clear();
            if (navs != null) NavItems.AddRange(navs);
            ViewportClip = clip;
            SidebarZone = zone;
            WinRect = winRect;
            LayoutEpoch = layoutEpochVal;
            DpiScale = dpiScale > 0.25f ? dpiScale : 1f;
            CumulativeScrollAbs = 0;
            RoundRobinCursor = 0;
            HasValidAnchors = AnchorPool.Count > 0 || ThreadRows.Count > 0;
        }

        public bool StepTick(
            Func<object, ElementProbeResult> probeElement,
            object containerHandle,
            Rectangle clampOuter,
            out int measuredDx,
            out int measuredDy,
            out bool needScopedRefresh)
        {
            measuredDx = 0;
            measuredDy = 0;
            needScopedRefresh = false;
            TickCounter++;

            if (probeElement == null || ViewportClip.IsEmpty)
            {
                needScopedRefresh = true;
                return false;
            }

            // Refresh viewport container clip every 4th tick (1 lightweight call)
            if (containerHandle != null && (TickCounter % 4 == 1))
            {
                ElementProbeResult cp = probeElement(containerHandle);
                if (!cp.Available)
                {
                    needScopedRefresh = true;
                    return false;
                }
                if (!cp.Bounds.IsEmpty && cp.Bounds.Width >= (int)(120 * DpiScale) && cp.Bounds.Height >= (int)(100 * DpiScale))
                {
                    Rectangle updated = clampOuter.IsEmpty ? cp.Bounds : Rectangle.Intersect(cp.Bounds, clampOuter);
                    if (!updated.IsEmpty && updated.Width >= (int)(100 * DpiScale) && updated.Height >= (int)(80 * DpiScale))
                    {
                        ViewportClip = updated;
                    }
                }
            }

            // 1) Measure real (dx, dy) from up to 3 well-positioned NON-FOLDER thread anchors
            var anchorCandidates = PickBestAnchors(3);
            var validAnchors = new List<TrackedSidebarItem>(3);
            var validDeltasX = new List<int>(3);
            var validDeltasY = new List<int>(3);
            var validRects = new List<Rectangle>(3);
            var directlyRead = new HashSet<TrackedSidebarItem>();
            int maxJumpY = Math.Min(Math.Max(220, (int)(ViewportClip.Height * 0.45)), Math.Max(260, (int)Math.Round(360 * DpiScale)));

            for (int i = 0; i < anchorCandidates.Count; i++)
            {
                TrackedSidebarItem a = anchorCandidates[i];
                if (a.Handle == null) { a.Alive = false; continue; }
                ElementProbeResult pr = probeElement(a.Handle);
                if (!IsProbePlausibleForRow(pr, a, ViewportClip, DpiScale, false))
                {
                    a.Alive = false;
                    continue;
                }
                int dx = pr.Bounds.X - a.LiveBox.X;
                int dy = pr.Bounds.Y - a.LiveBox.Y;
                // Guard against virtual-list DOM recycling teleporting a node across the viewport
                if (Math.Abs(dy) > maxJumpY || Math.Abs(dx) > (int)(120 * DpiScale))
                {
                    a.Alive = false;
                    continue;
                }
                validAnchors.Add(a);
                validDeltasX.Add(dx);
                validDeltasY.Add(dy);
                validRects.Add(pr.Bounds);
            }

            if (validDeltasY.Count == 0)
            {
                HasValidAnchors = false;
                needScopedRefresh = true;
                return false;
            }

            HasValidAnchors = true;
            measuredDx = ChooseConsensusDelta(validDeltasX);
            measuredDy = ChooseConsensusDelta(validDeltasY);

            // Apply consensus-verified anchor updates and discard any recycled outlier anchor
            for (int i = 0; i < validAnchors.Count; i++)
            {
                TrackedSidebarItem a = validAnchors[i];
                if (validAnchors.Count >= 2 && Math.Abs(validDeltasY[i] - measuredDy) > 14)
                {
                    a.Alive = false;
                    needScopedRefresh = true;
                    continue;
                }
                Rectangle prBox = validRects[i];
                a.LiveBox = prBox;
                if (prBox.Top >= ViewportClip.Top + 2 && prBox.Bottom <= ViewportClip.Bottom - 2)
                {
                    a.NominalHeight = prBox.Height;
                }
                directlyRead.Add(a);
            }

            // 2) Shift non-directly-read thread rows, remaining anchors, and nav boxes by REAL measured delta
            if (measuredDx != 0 || measuredDy != 0)
            {
                CumulativeScrollAbs += Math.Abs(measuredDy) + Math.Abs(measuredDx);
                for (int i = 0; i < ThreadRows.Count; i++)
                {
                    var tr = ThreadRows[i];
                    if (!tr.Alive || directlyRead.Contains(tr)) continue;
                    tr.LiveBox = OffsetRect(tr.LiveBox, measuredDx, measuredDy);
                }
                for (int i = 0; i < AnchorPool.Count; i++)
                {
                    var ap = AnchorPool[i];
                    if (!ap.Alive || directlyRead.Contains(ap) || ThreadRows.Contains(ap)) continue;
                    ap.LiveBox = OffsetRect(ap.LiveBox, measuredDx, measuredDy);
                }
                for (int i = 0; i < NavItems.Count; i++)
                {
                    NavItems[i].LiveBox = OffsetRect(NavItems[i].LiveBox, measuredDx, measuredDy);
                }
            }

            // 3) Directly probe visible Folder rows (never force thread dy onto sticky folder headers!)
            int folderBudget = Math.Min(FolderRows.Count, 3);
            for (int f = 0; f < FolderRows.Count; f++)
            {
                var fr = FolderRows[f];
                if (!fr.Alive) continue;
                bool prioritize = fr.IsSticky || fr.LiveBox.Top <= ViewportClip.Top + (int)(80 * DpiScale);
                if (folderBudget > 0 && (prioritize || FolderRows.Count <= 3 || ((f + TickCounter) % Math.Max(1, FolderRows.Count) < 2)))
                {
                    folderBudget--;
                    if (fr.Handle != null)
                    {
                        ElementProbeResult pr = probeElement(fr.Handle);
                        if (IsProbePlausibleForRow(pr, fr, ViewportClip, DpiScale, true))
                        {
                            int fdy = pr.Bounds.Y - fr.LiveBox.Y;
                            bool nearTop = pr.Bounds.Top <= ViewportClip.Top + (int)(10 * DpiScale);
                            if (nearTop && Math.Abs(measuredDy) >= 2 && Math.Abs(fdy) <= 1)
                            {
                                fr.IsSticky = true;
                            }
                            else if (!nearTop && Math.Abs(fdy) >= 2)
                            {
                                fr.IsSticky = false;
                            }
                            fr.LiveBox = pr.Bounds;
                            continue;
                        }
                        else
                        {
                            fr.Alive = false;
                            continue;
                        }
                    }
                }
                // Non-probed non-sticky folder moves with scroll only when clearly away from sticky top edge
                if (!fr.IsSticky && (measuredDx != 0 || measuredDy != 0) && fr.LiveBox.Top > ViewportClip.Top + (int)(16 * DpiScale))
                {
                    Rectangle shifted = OffsetRect(fr.LiveBox, measuredDx, measuredDy);
                    if (shifted.Top < ViewportClip.Top) shifted = new Rectangle(shifted.X, ViewportClip.Top, shifted.Width, shifted.Height);
                    fr.LiveBox = shifted;
                }
            }

            // 4) Spend small per-tick budget (up to 3) directly syncing ThreadRows to eliminate any drift
            int threadBudget = 3;
            int count = ThreadRows.Count;
            int deadInsideViewport = 0;
            for (int step = 0; step < count && threadBudget > 0; step++)
            {
                int idx = (RoundRobinCursor + step) % count;
                var tr = ThreadRows[idx];
                if (!tr.Alive || directlyRead.Contains(tr) || tr.Handle == null) continue;
                if (!tr.LiveBox.IntersectsWith(ViewportClip)) continue;
                threadBudget--;
                ElementProbeResult pr = probeElement(tr.Handle);
                if (IsProbePlausibleForRow(pr, tr, ViewportClip, DpiScale, false))
                {
                    int jump = Math.Abs(pr.Bounds.Y - tr.LiveBox.Y);
                    if (jump <= Math.Max(140, ViewportClip.Height / 3))
                    {
                        tr.LiveBox = pr.Bounds;
                    }
                    else
                    {
                        tr.Alive = false;
                        deadInsideViewport++;
                    }
                }
                else
                {
                    bool wasInside = tr.LiveBox.Top >= ViewportClip.Top + 4 && tr.LiveBox.Bottom <= ViewportClip.Bottom - 4;
                    tr.Alive = false;
                    if (wasInside) deadInsideViewport++;
                }
            }
            if (count > 0) RoundRobinCursor = (RoundRobinCursor + 3) % count;

            // Request scoped container refresh when scrolled significantly (to pick up newly visible virtual rows)
            // or when an in-viewport row became stale/recycled
            int refreshThreshold = Math.Max(90, (int)(ViewportClip.Height * 0.25));
            if (CumulativeScrollAbs >= refreshThreshold || deadInsideViewport > 0)
            {
                needScopedRefresh = true;
            }
            return true;
        }

        // A section heading, including an inactive project, can never own a thread frame.
        static bool CrossesHeading(Rectangle box,Rectangle[] toggles){
            int center=box.Top+box.Height/2;
            foreach(var t in toggles)if(center>=t.Top&&center<t.Bottom&&t.Left<box.Right&&t.Right>box.Left)return true;
            return false;
        }
        public SidebarSnapshot BuildSnapshot(long version, long stampMs)
        {
            var snap = new SidebarSnapshot
            {
                LayoutEpoch = LayoutEpoch,
                Version = version,
                StampMs = stampMs,
                ScanAt = this.ScanAt,
                WinRect = WinRect,
                SidebarClip = ViewportClip,
                SidebarZone = SidebarZone,
                Valid = !ViewportClip.IsEmpty
            };

            snap.Toggles=(Rectangle[])Toggles.Clone();
            for(int j=0;j<snap.Toggles.Length;j++)snap.Toggles[j].Offset(0,ToggleShift);
            for (int i = 0; i < FolderRows.Count; i++)
            {
                var fr = FolderRows[i];
                if (!fr.Alive || !IsRowIntersectingClip(fr.LiveBox, ViewportClip, DpiScale, true)) continue;
                snap.Rows.Add(new Row
                {
                    Box = fr.LiveBox,
                    When = fr.When,
                    Folder = true,
                    Key = fr.Key,
                    NominalHeight = fr.NominalHeight
                });
                Rectangle vis = Rectangle.Intersect(fr.LiveBox, ViewportClip);
                if (!vis.IsEmpty) snap.SidebarUnion = snap.SidebarUnion.IsEmpty ? vis : Rectangle.Union(snap.SidebarUnion, vis);
            }

            int visibleRank=0;
            for (int i = 0; i < ThreadRows.Count; i++)
            {
                var tr = ThreadRows[i];
                if (!tr.Alive || !IsRowIntersectingClip(tr.LiveBox, ViewportClip, DpiScale, false)) continue;
                if(CrossesHeading(tr.LiveBox,snap.Toggles))continue;
                tr.Recency=RecentStrength(visibleRank++);
                if(tr.Recency<=0&&!tr.Working&&!tr.Current)continue;
                snap.Rows.Add(new Row
                {
                    Box = tr.LiveBox,
                    When = tr.When,
                    Current = tr.Current,
                    Working = tr.Working,
                    Recency = tr.Recency,
                    Folder = false,
                    Key = tr.Key,
                    NominalHeight = tr.NominalHeight
                });
                Rectangle vis = Rectangle.Intersect(tr.LiveBox, ViewportClip);
                if (!vis.IsEmpty) snap.SidebarUnion = snap.SidebarUnion.IsEmpty ? vis : Rectangle.Union(snap.SidebarUnion, vis);
            }

            for (int i = 0; i < NavItems.Count; i++)
            {
                Rectangle nb = NavItems[i].LiveBox;
                if (IsRowIntersectingClip(nb, ViewportClip, DpiScale, false))
                {
                    snap.Nav.Add(nb);
                }
            }

            return snap;
        }

        List<TrackedSidebarItem> PickBestAnchors(int maxCount)
        {
            var pool = new List<TrackedSidebarItem>();
            int midY = ViewportClip.Top + ViewportClip.Height / 2;

            for (int i = 0; i < ThreadRows.Count; i++)
            {
                var tr = ThreadRows[i];
                if (tr.Alive && !tr.Folder && tr.Handle != null && tr.LiveBox.IntersectsWith(ViewportClip))
                    pool.Add(tr);
            }
            for (int i = 0; i < AnchorPool.Count; i++)
            {
                var ap = AnchorPool[i];
                if (ap.Alive && !ap.Folder && ap.Handle != null && ap.LiveBox.IntersectsWith(ViewportClip) && !pool.Contains(ap))
                    pool.Add(ap);
            }

            // Prefer unclipped rows near the vertical center of the viewport
            pool.Sort(delegate(TrackedSidebarItem a, TrackedSidebarItem b)
            {
                bool aFull = a.LiveBox.Top >= ViewportClip.Top + 4 && a.LiveBox.Bottom <= ViewportClip.Bottom - 4;
                bool bFull = b.LiveBox.Top >= ViewportClip.Top + 4 && b.LiveBox.Bottom <= ViewportClip.Bottom - 4;
                if (aFull != bFull) return aFull ? -1 : 1;
                int da = Math.Abs((a.LiveBox.Top + a.LiveBox.Height / 2) - midY);
                int db = Math.Abs((b.LiveBox.Top + b.LiveBox.Height / 2) - midY);
                return da.CompareTo(db);
            });

            if (pool.Count > maxCount) pool.RemoveRange(maxCount, pool.Count - maxCount);
            return pool;
        }

        static bool IsProbePlausibleForRow(ElementProbeResult pr, TrackedSidebarItem item, Rectangle clip, float scale, bool isFolder)
        {
            if (!pr.Available || pr.IsOffscreen || pr.Bounds.IsEmpty) return false;
            int minW = (int)Math.Round((isFolder ? 90 : 110) * scale);
            int minH = (int)Math.Round(12 * scale);
            int maxH = (int)Math.Round((isFolder ? 96 : 120) * scale);
            if (pr.Bounds.Width < minW || pr.Bounds.Height < minH || pr.Bounds.Height > maxH) return false;
            if (!clip.IsEmpty && (pr.Bounds.Right < clip.Left - (int)(24 * scale) || pr.Bounds.Left > clip.Right + (int)(24 * scale)))
                return false;
            if (item.NominalHeight > 0 && pr.Bounds.Top >= clip.Top + 4 && pr.Bounds.Bottom <= clip.Bottom - 4)
            {
                if (Math.Abs(pr.Bounds.Height - item.NominalHeight) > Math.Max(16, item.NominalHeight / 2))
                    return false;
            }
            return true;
        }

        static int ChooseConsensusDelta(List<int> deltas)
        {
            if (deltas.Count == 1) return deltas[0];
            if (deltas.Count == 2) return (deltas[0] + deltas[1]) / 2;
            // Preserve the pairing of each measured delta with its anchor.
            int a=deltas[0], b=deltas[1], c=deltas[2];
            return Math.Max(Math.Min(a,b), Math.Min(Math.Max(a,b),c));
        }

        static Rectangle OffsetRect(Rectangle r, int dx, int dy)
        {
            return new Rectangle(r.X + dx, r.Y + dy, r.Width, r.Height);
        }
    }

    sealed class Scene
    {
        public Scene Duplicate(){return (Scene)MemberwiseClone();}
        public long SideEpoch;
        public long LayoutEpoch;
        public float DpiScale = 1f;
        public Rectangle WinRect;
        public Rectangle ClientRect;
        public Rectangle EditorRect;
        public bool PanelOnly,GeometryOnly;
        public Rectangle SidebarClip;
        public Rectangle SidebarZone;
        public Rectangle ChatPanelRect;
        public Rectangle SidebarUnion;
        public Rectangle HeaderRect;
        public Rectangle TopChromeBounds;
        public int MenuBarLineY;
        public int HeaderLineY;
        public int HeaderLineLeft;
        public int HeaderLineRight;
        public Rectangle StopRect;
        public Rectangle ModelRect;
        public List<Rectangle> Nav = new List<Rectangle>();
        public List<Row> Rows = new List<Row>();
        public bool Busy, Persistent;
        public int Effort;
        public double Started;
        public long LevelStamp,LastStopMs;
        public bool Mock;
        public bool Idle;
        public bool SidebarValid;
        public string Title = "";
        public long FinishUnix;
    }
}
