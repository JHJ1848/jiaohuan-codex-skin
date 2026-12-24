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
    // ===================== Instance Members (Overlays, Hooks, Tray, Render Loop) =====================
    static readonly int[] DustPalette = { 0x3B3B36, 0x504F48, 0x67665D, 0x828077, 0x9B998F };
    static readonly int[] DustFibers = { 0x4A4943, 0x65645B, 0x7E7D74, 0x95938A };
    static float DustRng(ref uint s) { s ^= s << 13; s ^= s >> 17; s ^= s << 5; return (s & 0xFFFFFFu) / 16777216f; }
    static float DustClamp(float v) { return v < 0f ? 0f : (v > 1f ? 1f : v); }
    static float DustFade(float a, float t, float span) { float k = DustClamp((a - t) / span); return k * k * (3f - 2f * k); }
    static float DustMask(float x, float y, float w, float h, bool c)
    {
        float nx = x / w * 2f - 1f, ny = y / h * 2f - 1f, ax = nx < 0f ? -nx : nx, ay = ny < 0f ? -ny : ny;
        float edge = ax > ay ? ax : ay, bot = DustClamp((y / h - (c ? 0.44f : 0.68f)) / (c ? 0.56f : 0.32f));
        float d = DustClamp(edge * 0.50f + bot * 0.52f + DustClamp((ax * ax + ay * ay - 0.52f) / 1.05f) * 0.38f);
        return (ax < 0.78f && ay < 0.68f && bot < 0.18f) ? d * 0.08f : d;
    }
    static void DustPick(ref uint s, float w, float h, bool c, out float x, out float y)
    {
        float m = DustRng(ref s), pad = Math.Min(c ? 22f : 44f, Math.Min(w, h) * 0.30f);
        if (m < 0.46f) { float t = DustRng(ref s); x = DustRng(ref s) * w; y = h - t * t * pad * (c ? 1.05f : 1.35f); }
        else if (m < 0.72f)
        {
            float cx = DustRng(ref s) < 0.5f ? 0f : w, cy = DustRng(ref s) < 0.28f ? 0f : h, tx = DustRng(ref s), ty = DustRng(ref s);
            x = cx + (cx == 0f ? 1f : -1f) * tx * tx * Math.Min(w * 0.36f, pad * 2.4f);
            y = cy + (cy == 0f ? 1f : -1f) * ty * ty * Math.Min(h * 0.40f, pad * 1.9f);
        }
        else if (m < 0.88f)
        {
            float side = DustRng(ref s), t = DustRng(ref s) * DustRng(ref s);
            if (side < 0.44f) { x = t * pad * 0.9f; y = DustRng(ref s) * h; }
            else if (side < 0.88f) { x = w - t * pad * 0.9f; y = DustRng(ref s) * h; }
            else { x = DustRng(ref s) * w; y = t * pad * 0.72f; }
        }
        else { x = DustRng(ref s) * w; y = DustRng(ref s) * h; }
    }
    static void DrawIdleDust(Graphics g, int w, int h, float amount, bool composer)
    {
        if (g == null || w < 2 || h < 2 || amount <= 0f) return;
        float amt = amount > 1f ? 1f : amount; GraphicsState gs = g.Save();
        try
        {
            if (composer) using (GraphicsPath clip = Rim(0f, 0f, w, h, Math.Min(24f, Math.Min(w, h) * 0.5f))) g.SetClip(clip, CombineMode.Intersect);
            else g.SetClip(new RectangleF(0f, 0f, w, h), CombineMode.Intersect);
            g.SmoothingMode = SmoothingMode.AntiAlias; g.PixelOffsetMode = PixelOffsetMode.Half;
            using (GraphicsPath rp = new GraphicsPath())
            {
                rp.AddRectangle(new RectangleF(0f, 0f, w, h));
                using (PathGradientBrush pgb = new PathGradientBrush(rp))
                {
                    Color top = C((int)(24f * amt), 0x56554E), bot = C((int)(52f * amt), 0x4B4A42);
                    pgb.CenterPoint = new PointF(w * 0.5f, h * (composer ? 0.42f : 0.46f)); pgb.CenterColor = Color.FromArgb(0, 0x56, 0x55, 0x4E);
                    pgb.SurroundColors = new Color[] { top, top, bot, bot }; pgb.FocusScales = new PointF(0.62f, 0.54f);
                    Blend b = new Blend(); b.Positions = new float[] { 0f, 0.35f, 0.72f, 1f }; b.Factors = new float[] { 0f, 0.06f, 0.40f, 1f };
                    pgb.Blend = b; g.FillRectangle(pgb, 0f, 0f, w, h);
                }
            }
            float bh = Math.Max(4f, Math.Min(h, h * (composer ? 0.38f : 0.18f)));
            using (LinearGradientBrush lgb = new LinearGradientBrush(new RectangleF(0f, h - bh, w, bh), Color.FromArgb(0, 0x5A, 0x58, 0x50), C((int)(32f * amt), 0x484740), LinearGradientMode.Vertical))
            {
                Blend lb = new Blend(); lb.Positions = new float[] { 0f, 0.48f, 0.82f, 1f }; lb.Factors = new float[] { 0f, 0.10f, 0.48f, 1f };
                lgb.Blend = lb; lgb.WrapMode = WrapMode.TileFlipXY; g.FillRectangle(lgb, 0f, h - bh, w, bh);
            }
            uint seed = composer ? 0x51A93B2Du : 0x7E3C9145u; float sc = (float)Math.Sqrt(Math.Max(1600f, (float)w * h) / 48000f);
            int patches = Math.Max(24, Math.Min(92, (int)((composer ? 36f : 60f) * (0.65f + 0.35f * sc))));
            int grains = Math.Max(200, Math.Min(1050, (int)((composer ? 300f : 600f) * (0.60f + 0.40f * sc))));
            int fibers = Math.Max(24, Math.Min(110, (int)((composer ? 36f : 72f) * (0.60f + 0.40f * sc))));
            int specs = Math.Max(8, Math.Min(36, (int)((composer ? 12f : 24f) * (0.60f + 0.40f * sc))));
            using (SolidBrush br = new SolidBrush(Color.Transparent)) using (Pen pen = new Pen(Color.Transparent, 1f))
            {
                pen.StartCap = LineCap.Round; pen.EndCap = LineCap.Round;
                for (int i = 0; i < patches; i++)
                {
                    float x, y; DustPick(ref seed, w, h, composer, out x, out y);
                    float rx = 7f + DustRng(ref seed) * (composer ? 18f : 32f), ry = rx * (0.28f + DustRng(ref seed) * 0.40f);
                    float r0 = DustRng(ref seed), r1 = DustRng(ref seed), r2 = DustRng(ref seed), m = DustMask(x, y, w, h, composer);
                    float k = DustFade(amt, (1f - m) * 0.66f + r0 * 0.24f, 0.30f); if (k <= 0.01f || m < 0.14f) continue;
                    int a = (int)(k * (7f + r1 * 14f) * (0.25f + 0.75f * m));
                    br.Color = C(a, DustPalette[1 + (int)(r2 * 3f)]); g.FillEllipse(br, x - rx, y - ry, rx * 2f, ry * 2f);
                    br.Color = C((int)(a * 0.68f), DustPalette[(int)(r1 * 2f)]); g.FillEllipse(br, x - rx * 0.42f + (r0 - 0.5f) * rx * 0.46f, y - ry * 0.32f, rx * 0.86f, ry * 0.66f);
                }
                for (int i = 0; i < grains; i++)
                {
                    float x, y; DustPick(ref seed, w, h, composer, out x, out y);
                    float s0 = DustRng(ref seed), s1 = DustRng(ref seed), r0 = DustRng(ref seed), r1 = DustRng(ref seed), r2 = DustRng(ref seed);
                    float sz = 0.65f + s0 * (s1 < 0.84f ? 1.15f : 2.0f), m = DustMask(x, y, w, h, composer);
                    float k = DustFade(amt, (1f - m) * 0.58f + r0 * 0.30f, 0.26f); if (k <= 0.01f) continue;
                    br.Color = C((int)(k * (28f + r1 * 72f) * (0.14f + 0.86f * m)), DustPalette[(int)(r2 * DustPalette.Length)]);
                    g.FillEllipse(br, x - sz * 0.5f, y - sz * 0.42f, sz, sz * (0.76f + r1 * 0.34f));
                }
                for (int i = 0; i < fibers; i++)
                {
                    float x, y; DustPick(ref seed, w, h, composer, out x, out y);
                    float len = 4f + DustRng(ref seed) * (composer ? 10f : 14f), ang = DustRng(ref seed) * 6.283185f;
                    float r0 = DustRng(ref seed), r1 = DustRng(ref seed), r2 = DustRng(ref seed), m = DustMask(x, y, w, h, composer);
                    float k = DustFade(amt, (1f - m) * 0.56f + r0 * 0.30f, 0.28f); if (k <= 0.01f) continue;
                    float dx = (float)Math.Cos(ang) * len, dy = S(ang) * len, nx = -dy * (r1 - 0.5f) * 0.68f, ny = dx * (r1 - 0.5f) * 0.68f;
                    pen.Width = 0.6f + r2 * 0.5f; pen.Color = C((int)(k * (20f + r1 * 48f) * (0.16f + 0.84f * m)), DustFibers[(int)(r2 * DustFibers.Length)]);
                    g.DrawBezier(pen, x, y, x + dx * 0.34f + nx, y + dy * 0.34f + ny, x + dx * 0.68f - nx * 0.55f, y + dy * 0.68f - ny * 0.55f, x + dx, y + dy);
                }
                for (int i = 0; i < specs; i++)
                {
                    float x, y; DustPick(ref seed, w, h, composer, out x, out y);
                    float sz = 0.8f + DustRng(ref seed) * 0.75f, r0 = DustRng(ref seed), r1 = DustRng(ref seed), m = DustMask(x, y, w, h, composer);
                    float k = DustFade(amt, (1f - m) * 0.70f + r0 * 0.20f, 0.22f); if (k <= 0.01f || m < 0.42f) continue;
                    br.Color = C((int)(k * (36f + r1 * 48f) * m), 0xCECCC2); g.FillEllipse(br, x, y, sz, sz);
                }
            }
        }
        finally { g.Restore(gs); }
    }
    static long lastUseMs;
}
