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
    // ===================== Entry Point =====================
    [STAThread]
    static int Main(string[] args)
    {
        try { SetProcessDpiAwarenessContext(new IntPtr(-4)); } catch { }

        if (args.Length > 0)
        {
            if (args[0] == "--self-test")
            {
                return RunSelfTest();
            }
            if (args[0] == "--render-check")
            {
                string outPath = args.Length > 1 ? args[1] : Path.Combine(BaseDir, "render_check.png");
                return RunRenderCheck(outPath);
            }
            if (args[0] == "demo")
            {
                Directory.CreateDirectory("demo");
                var sc = BuildMockScene(1.0f);
                var topCache = new TopChromeCache();
                using (var topSurf = new LayeredSurface())
                using (var compSurf = new LayeredSurface())
                {
                    topSurf.Ensure(sc.TopChromeBounds.Width, sc.TopChromeBounds.Height);
                    for (int i = 0; i < 60; i++)
                    {
                        double t = i / 30.0;
                        if (i >= 12 && i < 42 && i % 4 == 0) Interlocked.Exchange(ref lastKeyMs, (long)(t * 1000));
                        using (var bmp = new Bitmap(1320, 760, PixelFormat.Format32bppPArgb))
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.Clear(Color.Black);
                            g.SmoothingMode = SmoothingMode.AntiAlias;
                            DrawRows(g, sc, t);
                            g.ResetClip();
                            topCache.EnsureStatic(topSurf, sc);
                            TopChromeCache.DrawDynamic(topSurf.Graphics, sc, t, 0.4, 512, false);
                            g.DrawImageUnscaled(topSurf.Bitmap, sc.TopChromeBounds.X, sc.TopChromeBounds.Y);
                            RenderComposerInto(compSurf, sc, t);
                            g.DrawImageUnscaled(compSurf.Bitmap, sc.EditorRect.X - L, sc.EditorRect.Y - T);
                            bmp.Save("demo/" + i.ToString("D3") + ".png", ImageFormat.Png);
                        }
                    }
                }
                return 0;
            }
            return 0;
        }

        bool first;
        using (var m = new Mutex(true, "Local\\ObsidianArcCodex", out first))
        {
            if (!first) return 0;
            try { File.WriteAllText(LogPath, "Waiting for foreground Codex"); } catch { }
            Application.EnableVisualStyles();
            using (var form = new Arc())
            {
                Application.Run();
            }
        }
        return 0;
    }
}
