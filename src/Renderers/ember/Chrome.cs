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
    // --- 3. Top Windows Menu-Bar Edge + Session Header Edge (Dark Steel & Molten Copper Arc Theme) ---
    sealed class TopChromeCache
    {
        byte[] staticBytes;
        int cachedW, cachedH;
        int cachedMenuY, cachedHeadY, cachedHeadLeft, cachedHeadRight;
        float cachedScale;
        public int RebuildCount;

        static void DrawBrushedSteelEdge(Graphics g, float x0, float x1, float y, float scale, int seed)
        {
            float w = x1 - x0;
            if (w < 32f) return;

            // Subtle dark shadow groove below edge for forged steel depth
            using (var shadow = new Pen(C(88, 0x050406), Math.Max(1.6f, 2.2f * scale)))
            {
                g.DrawLine(shadow, x0, y + 1.1f * scale, x1, y + 1.1f * scale);
            }

            // Matching dark steel & brushed copper gradient from Composer Rim
            using (var br = new LinearGradientBrush(new PointF(x0, y), new PointF(x1, y), Color.Black, Color.White))
            {
                br.InterpolationColors = new ColorBlend
                {
                    Positions = new float[] { 0f, 0.05f, 0.16f, 0.45f, 0.72f, 0.94f, 1f },
                    Colors = new[]
                    {
                        C(0, 0x493937),
                        C(186, 0xb39181),
                        C(176, 0x493b3b),
                        C(164, 0x2a2425),
                        C(182, 0x553235),
                        C(196, 0x86665b),
                        C(0, 0x312528)
                    }
                };
                using (var pen = new Pen(br, Math.Max(1.1f, 1.35f * scale)))
                {
                    g.DrawLine(pen, x0, y, x1, y);
                }
            }

            // Fine static brushed metallic hairlines strictly along the 1.8px edge band
            var r = new Random(seed);
            int count = Math.Min(420, Math.Max(40, (int)(w * 0.38f)));
            using (var pen = new Pen(Color.White, 1f))
            {
                for (int i = 0; i < count; i++)
                {
                    float xp = x0 + 18f * scale + U(r) * Math.Max(4f, w - 36f * scale);
                    float yp = y - 0.6f * scale + U(r) * (1.2f * scale);
                    float len = (3f + U(r) * 9f) * scale;
                    pen.Color = C(r.Next(10, 38), U(r) < 0.44f ? 0xffdfc5 : 0x050608);
                    g.DrawLine(pen, xp, yp, Math.Min(x1 - 8f, xp + len), yp);
                }
            }
        }

        public void EnsureStatic(LayeredSurface surf, Scene sc)
        {
            Rectangle tb = sc.TopChromeBounds;
            int relMenuY = sc.MenuBarLineY - tb.Top;
            int relHeadY = sc.HeaderLineY > 0 ? sc.HeaderLineY - tb.Top : -1;
            int relHeadL = sc.HeaderLineLeft - tb.Left;
            int relHeadR = sc.HeaderLineRight - tb.Left;

            if (staticBytes != null
                && cachedW == tb.Width && cachedH == tb.Height
                && cachedMenuY == relMenuY && cachedHeadY == relHeadY
                && cachedHeadLeft == relHeadL && cachedHeadRight == relHeadR
                && Math.Abs(cachedScale - sc.DpiScale) < 0.01f)
            {
                surf.CopyFrom(staticBytes);
                return;
            }

            surf.Clear();
            Graphics g = surf.Graphics;
            float scale = sc.DpiScale;

            // Edge A: Windows client top title/menu bar bottom hairline (strictly below File/Edit/View/Help & window buttons)
            float menuPad = 10f * scale;
            if (relMenuY >= 1 && relMenuY < tb.Height - 1)
            {
                DrawBrushedSteelEdge(g, menuPad, tb.Width - menuPad, relMenuY, scale, 419);
            }

            // Edge B: Session header bottom hairline (strictly below title text and right-side tags)
            if (relHeadY >= 1 && relHeadY < tb.Height - 1 && relHeadR - relHeadL > 60)
            {
                DrawBrushedSteelEdge(g, relHeadL, relHeadR, relHeadY, scale, 733);
            }

            g.Flush();
            staticBytes = surf.CaptureBytes();
            cachedW = tb.Width;
            cachedH = tb.Height;
            cachedMenuY = relMenuY;
            cachedHeadY = relHeadY;
            cachedHeadLeft = relHeadL;
            cachedHeadRight = relHeadR;
            cachedScale = scale;
            RebuildCount++;
        }

        public static void DrawDynamic(Graphics g, Scene sc, double t, double arcStartSec, int arcSeed, bool arcWasFinish)
        {
            Rectangle tb = sc.TopChromeBounds;
            if (tb.IsEmpty) return;
            float scale = sc.DpiScale;
            int relMenuY = sc.MenuBarLineY - tb.Top;
            int relHeadY = sc.HeaderLineY > 0 ? sc.HeaderLineY - tb.Top : -1;
            int relHeadL = sc.HeaderLineLeft - tb.Left;
            int relHeadR = sc.HeaderLineRight - tb.Left;

            if (relHeadY > 0 && relHeadY < tb.Height - 1)
                EmberHeader(g, sc, t, relHeadL, relHeadR, relHeadY);
            // 1) Silver-violet reflection while busy (restrained, smooth, zero flicker)
            if (sc.Busy)
            {
                if (relMenuY >= 1 && relMenuY < tb.Height - 1)
                {
                    float x0 = 28f * scale;
                    float span = Math.Max(40f, tb.Width - 56f * scale);
                    float mx = x0 + span * (0.5f + 0.45f * S(t * 1.15));
                    float pulse = 0.78f + 0.22f * S(t * 2.3);
                    Bloom(g, mx, relMenuY + 0.5f * scale, 165f * scale, 4.3f * scale, 0x300710, (int)(110 * pulse));
                    Bloom(g, mx, relMenuY, 99f * scale, 2.5f * scale, 0x7a1621, (int)(178 * pulse));
                    Bloom(g, mx, relMenuY, 22f * scale, 1.0f * scale, 0xa43842, (int)(205 * pulse));
                }

                if (relHeadY >= 1 && relHeadY < tb.Height - 1 && relHeadR - relHeadL > 80)
                {
                    float hx0 = relHeadL + 28f * scale;
                    float hspan = Math.Max(40f, (relHeadR - relHeadL) - 56f * scale);
                    float hx = hx0 + hspan * (0.5f + 0.46f * S(t * 1.65 + 1.2));
                    float pulse = 0.80f + 0.20f * S(t * 3.1);
                    Bloom(g, hx, relHeadY + 0.5f * scale, 176f * scale, 6.5f * scale, 0x451018, (int)(128 * pulse));
                    Bloom(g, hx, relHeadY, 107f * scale, 3.3f * scale, 0x931723, (int)(192 * pulse));
                    Bloom(g, hx, relHeadY, 46f * scale, 1.9f * scale, 0xe2454b, (int)(218 * pulse));
                }
            }
            else
            {
                // Subtle silver idle sheen along session edge (very restrained)
                if (relHeadY >= 1 && relHeadY < tb.Height - 1 && relHeadR - relHeadL > 80)
                {
                    float hx = relHeadL + (relHeadR - relHeadL) * (0.5f + 0.36f * S(t * 0.55));
                    Bloom(g, hx, relHeadY, 72f * scale, 1.4f * scale, 0x641622, 54);
                }
            }

            // 2) Short, restrained forked arc + embers on state transition (cooldown-gated, <= 0.55s, strictly below edge)
            double elapsed = t - arcStartSec;
            if (arcStartSec > 0 && elapsed >= 0 && elapsed < 0.55)
            {
                float fade = (float)Math.Exp(-elapsed * 5.2);
                int targetY = (relHeadY >= 1 && relHeadY < tb.Height - 4 && relHeadR - relHeadL > 80) ? relHeadY : relMenuY;
                float left = (targetY == relHeadY) ? relHeadL + 24f * scale : 32f * scale;
                float right = (targetY == relHeadY) ? relHeadR - 24f * scale : tb.Width - 32f * scale;

                if (right - left > 70f && targetY >= 1 && targetY < tb.Height - 2)
                {
                    var r = new Random(arcSeed);
                    float cx = left + (right - left) * (0.28f + 0.44f * U(r));
                    float halfSpan = Math.Min(68f * scale, Math.Min(cx - left, right - cx));
                    int outerRgb = arcWasFinish ? 0x893649 : 0x950720;
                    int midRgb = arcWasFinish ? 0xc36571 : 0xdf263e;
                    int coreRgb = 0xffd3d1;

                    Bloom(g, cx, targetY + 1f * scale, halfSpan * 1.25f, 4.5f * scale, outerRgb, (int)(110 * fade));
                    Bloom(g, cx, targetY, halfSpan * 0.72f, 2.0f * scale, midRgb, (int)(175 * fade));

                    // Brief forked arc during first 0.18s (hangs slightly BELOW the edge so it never covers text/menu)
                    if (elapsed < 0.18)
                    {
                        float arcFade = (float)(1.0 - elapsed / 0.18);
                        float maxDrop = Math.Min(tb.Height - targetY - 2f, 11.5f * scale);
                        var pts = new List<PointF> { new PointF(cx - halfSpan, targetY) };
                        var midPt = new PointF(cx, targetY + Math.Min(maxDrop, (5.5f + 4.5f * U(r)) * scale));
                        SplitDown(r, pts, pts[0], midPt, 7.5f * scale, 4, targetY, targetY + maxDrop);
                        SplitDown(r, pts, pts[pts.Count - 1], new PointF(cx + halfSpan, targetY), 7.5f * scale, 4, targetY, targetY + maxDrop);

                        using (var path = new GraphicsPath())
                        {
                            path.AddLines(pts.ToArray());
                            // 3 delicate short forks
                            for (int f = 0; f < 3; f++)
                            {
                                var anchor = pts[r.Next(3, Math.Max(4, pts.Count - 3))];
                                var fork = new List<PointF> { anchor };
                                var tip = new PointF(anchor.X + (U(r) - 0.5f) * 28f * scale, Math.Min(targetY + maxDrop, anchor.Y + (3f + 5f * U(r)) * scale));
                                SplitDown(r, fork, anchor, tip, 4.5f * scale, 3, targetY, targetY + maxDrop);
                                using (var wire = new GraphicsPath())
                                {
                                    wire.AddLines(fork.ToArray());
                                    Stroke(g, wire, midRgb, (int)(92 * arcFade), 1.8f * scale);
                                    Stroke(g, wire, coreRgb, (int)(168 * arcFade), 0.75f * scale);
                                }
                            }
                            Stroke(g, path, outerRgb, (int)(44 * arcFade), 6.5f * scale);
                            Stroke(g, path, midRgb, (int)(155 * arcFade), 2.3f * scale);
                            Stroke(g, path, coreRgb, (int)(225 * arcFade), 1.0f * scale);
                        }
                    }

                    // 12 fine molten copper sparks drifting slightly downward below the edge
                    var sr = new Random(arcSeed ^ 0x5A3);
                    for (int j = 0; j < 12; j++)
                    {
                        float vx = (U(sr) - 0.5f) * 145f * scale;
                        float vy = (14f + U(sr) * 32f) * scale;
                        float life = 0.22f + U(sr) * 0.30f;
                        float q = (float)(elapsed / life);
                        if (q >= 1f) continue;

                        float sx = cx + (j % 2 == 0 ? halfSpan * 0.7f : -halfSpan * 0.7f) + vx * (float)elapsed * (1f - 0.45f * (float)elapsed);
                        float sy = targetY + 1f + vy * (float)elapsed + 45f * scale * (float)(elapsed * elapsed);
                        if (sy < targetY || sy >= tb.Height - 1 || sx < 2 || sx >= tb.Width - 2) continue;
                        int a = (int)(210 * (1f - q));
                        using (var pen = new Pen(C(a, q < 0.25f ? coreRgb : midRgb), j % 4 == 0 ? 1.3f * scale : 0.85f * scale))
                        {
                            g.DrawLine(pen, sx, sy, sx - vx * 0.015f, Math.Max(targetY, sy - vy * 0.015f));
                        }
                    }

                    // Subtle mirror glint on top menu hairline if arc occurred on session header
                    if (targetY == relHeadY && relMenuY >= 1 && relMenuY < tb.Height - 1)
                    {
                        Bloom(g, cx, relMenuY, halfSpan * 0.9f, 1.8f * scale, midRgb, (int)(95 * fade));
                    }
                }
            }
        }
    }

    // --- 4. Composer Dark Steel Frame + Interior Smoked Glass & Edge Oxide Plate + Typing Arc & Sparks ---
    static bool composerGlassEnabled = true;
    static int composerPlatePercent = 45; // 0=off, 25=ultra-clear, 45=standard high-translucency, 65=deep smoke
    static bool composerOxideEnabled = true;

    static byte[] metalBytes;
    static int metalW, metalH;
    static bool metalCachedGlass;
    static int metalCachedPlatePercent = -1;
    static bool metalCachedOxide;
    static bool metalCachedOxideLoaded;
    static int metalStaticRebuilds;

    static float SmoothStep(float e0, float e1, float x)
    {
        float t = Math.Max(0f, Math.Min(1f, (x - e0) / Math.Max(0.0001f, e1 - e0)));
        return t * t * (3f - 2f * t);
    }

    static float RoundedRectInsetDist(float px, float py, float x0, float y0, float w, float h, float r)
    {
        float cx = x0 + w * 0.5f;
        float cy = y0 + h * 0.5f;
        float hx = Math.Max(1f, w * 0.5f - r);
        float hy = Math.Max(1f, h * 0.5f - r);
        float dx = Math.Abs(px - cx) - hx;
        float dy = Math.Abs(py - cy) - hy;
        float outDist = (float)Math.Sqrt(Math.Max(dx, 0f) * Math.Max(dx, 0f) + Math.Max(dy, 0f) * Math.Max(dy, 0f));
        float inDist = Math.Min(Math.Max(dx, dy), 0f);
        float sdf = outDist + inDist - r; // negative inside
        return -sdf;
    }

    static Bitmap BuildComposerPlateBitmap(int w, int h, bool glassOn, int platePercent, bool oxideOn)
    {
        var bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        int clampedPct = Math.Max(0, Math.Min(100, platePercent));
        float glassScale = (glassOn && clampedPct > 0) ? (clampedPct / 45f) : 0f;
        bool drawOxide = oxideOn && ComposerOxideTexture.EnsureLoaded();
        if (glassScale <= 0.001f && !drawOxide) return bmp;

        float rustStrength = glassScale > 0.001f
            ? (0.62f + 0.38f * Math.Min(1.35f, glassScale))
            : 0.85f;

        byte[] oxBytes = null;
        int oxStride = 0;
        if (drawOxide)
        {
            using (var sample = ComposerOxideTexture.CreateAspectCroppedSample(w, h))
            {
                if (sample != null)
                {
                    var sData = sample.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.ReadOnly, PixelFormat.Format32bppArgb);
                    try
                    {
                        oxStride = sData.Stride;
                        oxBytes = new byte[oxStride * h];
                        Marshal.Copy(sData.Scan0, oxBytes, 0, oxBytes.Length);
                    }
                    finally { sample.UnlockBits(sData); }
                }
            }
        }

        var dData = bmp.LockBits(new Rectangle(0, 0, w, h), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            int dstStride = dData.Stride;
            var dst = new byte[dstStride * h];
            float invW = 1f / Math.Max(1f, (float)w);
            float invH = 1f / Math.Max(1f, (float)h);
            float radius = Math.Min(23f, Math.Min(w, h) * 0.45f);

            for (int y = 0; y < h; y++)
            {
                int dstRow = y * dstStride;
                int oxRow = y * oxStride;
                float ny = (y + 0.5f) * invH;
                // Keep bottom toolbar/button strip extra clear so buttons & model label never dim
                bool inButtonBand = (y > h - 54);

                for (int x = 0; x < w; x++)
                {
                    float dist = RoundedRectInsetDist(x + 0.5f, y + 0.5f, 1f, 1f, w - 2f, h - 2f, radius);
                    if (dist <= 0f) continue;

                    float edgeAA = dist < 1f ? dist : 1f;
                    float nx = (x + 0.5f) * invW;

                    // 1) High-translucency obsidian dark-smoke base (very low center alpha to preserve text & buttons)
                    float baseA = 0f;
                    float baseR = 11f, baseG = 10f, baseB = 12f;
                    if (glassScale > 0.001f)
                    {
                        float vignette = (float)Math.Exp(-dist / 13.5f);
                        float buttonRelieve = (inButtonBand && x > 26 && x < w - 26) ? 0.52f : 1f;
                        float topDepth = (1f - ny) * 5.5f * glassScale;
                        float centerAlpha = 13.5f * glassScale; // ~5.3% at default 45%
                        float edgeAlpha = 44f * glassScale * vignette * buttonRelieve;
                        baseA = Math.Min(92f, (centerAlpha + topDepth + edgeAlpha) * edgeAA);
                        baseR = 10f + 9f * vignette;
                        baseG = 9f + 6f * vignette;
                        baseB = 11f + 5f * vignette;
                    }

                    // 2) Patchy, discontinuous copper-oxide rust concentrated strictly along the rounded inner rim
                    float outR = baseR, outG = baseG, outB = baseB, outA = baseA;
                    if (oxBytes != null && dist < 44f)
                    {
                        int oIdx = oxRow + x * 4;
                        float srcB = oxBytes[oIdx];
                        float srcG = oxBytes[oIdx + 1];
                        float srcR = oxBytes[oIdx + 2];
                        float srcA = oxBytes[oIdx + 3];
                        if (srcA > 6f)
                        {
                            float rustBand = (float)Math.Exp(-dist / 13.5f);
                            float p1 = (float)Math.Sin(nx * 19.5f + ny * 5.2f + 0.6f);
                            float p2 = (float)Math.Sin(nx * 37.0f - ny * 11.4f + 2.1f);
                            float p3 = (float)Math.Cos(nx * 11.3f + ny * 9.7f - 1.3f);
                            float cornerBoost = (nx < 0.13f || nx > 0.87f) ? 0.24f : 0f;
                            float patch = SmoothStep(0.36f, 0.78f, 0.49f + 0.27f * p1 + 0.16f * p2 + 0.14f * p3 + cornerBoost);

                            if (patch > 0.01f)
                            {
                                float srcNorm = Math.Min(1f, srcA / 116f);
                                float warm = Math.Max(0f, Math.Min(1f, (srcR - srcB) / 68f));
                                float rustGain = 0.50f + 0.50f * warm;
                                float buttonRustFade = (inButtonBand && x > 32 && x < w - 32 && dist > 9f) ? 0.42f : 1f;
                                float rA = Math.Min(142f, 134f * rustStrength * rustBand * patch * srcNorm * rustGain * buttonRustFade * edgeAA);

                                if (rA > 0.5f)
                                {
                                    // Slightly lift copper patina reflectance so rusted patches read realistically on dark smoke
                                    float rR = Math.Min(255f, srcR * 1.18f + 14f * warm);
                                    float rG = Math.Min(255f, srcG * 1.06f + 4f * warm);
                                    float rB = Math.Min(255f, srcB * 0.94f);

                                    float sa = rA / 255f;
                                    float da = outA / 255f;
                                    float oa = sa + da * (1f - sa);
                                    if (oa > 0.0001f)
                                    {
                                        outR = (rR * sa + outR * da * (1f - sa)) / oa;
                                        outG = (rG * sa + outG * da * (1f - sa)) / oa;
                                        outB = (rB * sa + outB * da * (1f - sa)) / oa;
                                        outA = oa * 255f;
                                    }
                                }
                            }
                        }
                    }

                    if (outA > 0.4f)
                    {
                        int aByte = Math.Max(0, Math.Min(255, (int)Math.Round(outA)));
                        float premul = aByte / 255f;
                        int dIdx = dstRow + x * 4;
                        dst[dIdx] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(outB * premul)));
                        dst[dIdx + 1] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(outG * premul)));
                        dst[dIdx + 2] = (byte)Math.Max(0, Math.Min(255, (int)Math.Round(outR * premul)));
                        dst[dIdx + 3] = (byte)aByte;
                    }
                }
            }
            Marshal.Copy(dst, 0, dData.Scan0, dst.Length);
        }
        finally
        {
            bmp.UnlockBits(dData);
        }

        // 3) Thin smoked-glass specular reflection bands & subtle inner bevel highlight strictly inside EditorRect
        if (glassScale > 0.001f)
        {
            using (var pg = Graphics.FromImage(bmp))
            using (var innerPath = Rim(1f, 1f, w - 2f, h - 2f, Math.Min(23f, Math.Min(w, h) * 0.45f)))
            {
                pg.SmoothingMode = SmoothingMode.AntiAlias;
                pg.SetClip(innerPath);

                // Primary wide soft diagonal glass reflection (very low alpha, zero text obscuration)
                int sheenA1 = Math.Min(22, (int)Math.Round(15f * glassScale));
                int sheenA2 = Math.Min(14, (int)Math.Round(9f * glassScale));
                if (sheenA1 > 1)
                {
                    using (var sheen = new LinearGradientBrush(new PointF(w * 0.06f, 0f), new PointF(w * 0.72f, h), Color.Transparent, Color.Transparent))
                    {
                        sheen.InterpolationColors = new ColorBlend
                        {
                            Positions = new float[] { 0f, 0.24f, 0.34f, 0.44f, 0.56f, 0.62f, 0.70f, 1f },
                            Colors = new[]
                            {
                                C(0, 0xdce4ee),
                                C(0, 0xdce4ee),
                                C(sheenA1, 0xe4ecf5),
                                C(0, 0xdce4ee),
                                C(0, 0xe8d8cc),
                                C(sheenA2, 0xf2e4d8),
                                C(0, 0xe8d8cc),
                                C(0, 0xdce4ee)
                            }
                        };
                        pg.FillPath(sheen, innerPath);
                    }
                }

                // Crisp micro-highlight along the top inner glass bevel
                int topSpecA = Math.Min(48, (int)Math.Round(31f * glassScale));
                if (topSpecA > 2)
                {
                    using (var topClip = new Region(innerPath))
                    {
                        topClip.Intersect(new RectangleF(0f, 0f, w, Math.Min(28f, h * 0.35f)));
                        pg.SetClip(topClip, CombineMode.Replace);
                        using (var br = new LinearGradientBrush(new PointF(0f, 0f), new PointF(w, 0f), Color.Transparent, Color.Transparent))
                        {
                            br.InterpolationColors = new ColorBlend
                            {
                                Positions = new float[] { 0f, 0.08f, 0.26f, 0.52f, 0.80f, 0.94f, 1f },
                                Colors = new[]
                                {
                                    C(0, 0xe8eef6),
                                    C(topSpecA / 2, 0xd8e2ee),
                                    C(topSpecA, 0xf2f6fb),
                                    C((int)(topSpecA * 0.72f), 0xebdacc),
                                    C((int)(topSpecA * 0.88f), 0xe6edf5),
                                    C(topSpecA / 3, 0xd8e2ee),
                                    C(0, 0xe8eef6)
                                }
                            };
                            using (var pen = new Pen(br, 1.15f))
                            {
                                pg.DrawPath(pen, innerPath);
                            }
                        }
                    }
                }

                // Faint warm-smoke bottom inner rim reflection
                int botSpecA = Math.Min(28, (int)Math.Round(19f * glassScale));
                if (botSpecA > 2)
                {
                    using (var botClip = new Region(innerPath))
                    {
                        botClip.Intersect(new RectangleF(0f, Math.Max(0f, h - 24f), w, 24f));
                        pg.SetClip(botClip, CombineMode.Replace);
                        using (var br = new LinearGradientBrush(new PointF(0f, h), new PointF(w, h), Color.Transparent, Color.Transparent))
                        {
                            br.InterpolationColors = new ColorBlend
                            {
                                Positions = new float[] { 0f, 0.14f, 0.5f, 0.86f, 1f },
                                Colors = new[]
                                {
                                    C(0, 0xb89684),
                                    C(botSpecA, 0xc9a38e),
                                    C(botSpecA / 2, 0x9aa4b2),
                                    C(botSpecA, 0xc9a38e),
                                    C(0, 0xb89684)
                                }
                            };
                            using (var pen = new Pen(br, 1.0f))
                            {
                                pg.DrawPath(pen, innerPath);
                            }
                        }
                    }
                }
            }
        }

        return bmp;
    }

    static void EnsureMetalStatic(LayeredSurface surf, int w, int h)
    {
        EnsureMetalStatic(surf, w, h, composerGlassEnabled, composerPlatePercent, composerOxideEnabled);
    }

    static void EnsureMetalStatic(LayeredSurface surf, int w, int h, bool glassOn, int platePercent, bool oxideOn)
    {
        int bw = w + 2 * L;
        int bh = h + T + 20;
        bool oxideLoaded = oxideOn && ComposerOxideTexture.EnsureLoaded();
        if (metalBytes != null && metalW == bw && metalH == bh && surf.Width==bw && surf.Height==bh
            && metalCachedGlass == glassOn
            && metalCachedPlatePercent == platePercent
            && metalCachedOxide == oxideOn
            && metalCachedOxideLoaded == oxideLoaded)
        {
            surf.CopyFrom(metalBytes);
            return;
        }

        surf.Ensure(bw, bh);
        surf.Clear();
        Graphics g = surf.Graphics;
        g.ResetClip();
        g.ResetTransform();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(L, T);

        // Interior smoked-glass + aspect-cropped edge copper-oxide plate strictly clipped inside EditorRect
        using (var plate = BuildComposerPlateBitmap(w, h, glassOn, platePercent, oxideOn))
        {
            g.DrawImageUnscaled(plate, 0, 0);
        }

        using (var p = Rim(-1, -1, w + 2, h + 2, 24))
        {
            Stroke(g, p, 0x000000, 85, 6f);
            Stroke(g, p, 0x514342, 155, 2.8f);
            using (var brush = new LinearGradientBrush(new PointF(0, 0), new PointF(w, 32), Color.Black, Color.White))
            {
                brush.InterpolationColors = new ColorBlend
                {
                    Positions = new float[] { 0, 0.08f, 0.16f, 0.46f, 0.73f, 0.93f, 1 },
                    Colors = new[]
                    {
                        C(208, 0x29191a), C(218, 0x673332), C(204, 0x2a1719),
                        C(204, 0x1a1113), C(208, 0x321315), C(226, 0x532322), C(200, 0x201013)
                    }
                };
                using (var pen = new Pen(brush, 1.4f)) g.DrawPath(pen, p);
            }
            var r = new Random(94);
            using (var pen = new Pen(Color.White))
            {
                for (int i = 0; i < w * 2; i++)
                {
                    float xp = 25 + U(r) * Math.Max(10, w - 62);
                    float yp = -2 + U(r) * 2;
                    pen.Color = C(r.Next(8, 45), U(r) < 0.42f ? 0xffdfc5 : 0x030407);
                    g.DrawLine(pen, xp, yp, xp + U(r) * 10, yp);
                }
            }
        }
        g.Flush();
        metalBytes = surf.CaptureBytes();
        metalW = bw;
        metalH = bh;
        metalCachedGlass = glassOn;
        metalCachedPlatePercent = platePercent;
        metalCachedOxide = oxideOn;
        metalCachedOxideLoaded = oxideLoaded;
        metalStaticRebuilds++;
    }

    static float ArcPos(int index, int w)
    {
        return 44 + (w - 88) * (0.5f + 0.38f * S(index * 1.777) + 0.05f * S(index * 0.29));
    }
}
