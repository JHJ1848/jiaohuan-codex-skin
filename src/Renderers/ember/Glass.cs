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
    // ===================== Static Caches & Realistic Steel/Copper Theme Rendering =====================
    static float Heat(double age)
    {
        return (float)Math.Max(0, 1 - Math.Log(1 + Math.Max(age, 0) / 900.0) / Math.Log(97.0));
    }

    // --- 1. Sidebar Rows (Recency Heat + Folder Active Line + Hover Glow, Clipped Strictly & Folder-Isolated) ---
    static void DrawRows(Graphics g, Scene sc, double t)
    {
        if (sc == null || !sc.SidebarValid) return;
        DrawLiveRows(g, sc.Rows, sc.SidebarClip, sc.Busy, t, sc.DpiScale);
        if (sc.Mock) DrawSideFire(g, new Rectangle(0,637,309,55),t);
    }

    // Borders have fixed artwork. Re-use per-size rasterizations and keep
    // animated forks, pointer highlights and sticky intersections live.
    sealed class RailTile {
        public long Stamp;
        public int Width,Height;
        public bool Current,Running;
        public float Heat,Scale;
        public Bitmap Image;
    }
    [ThreadStatic] static RailTile[] railTiles;
    [ThreadStatic] static int nextRail;
    static void PaintEdge(Graphics target,Pen seg,Rectangle b,float dpi,Row row,bool active){
        if(b.Width>1240||b.Height>128){DrawGlassSessionEdge(target,seg,b,dpi,row.Recency,row.Current,active,row.When);return;}
        if(railTiles==null)railTiles=new RailTile[36];
        RailTile found=null;
        for(int i=0;i<railTiles.Length;i++){
            var q=railTiles[i];
            if(q!=null && q.Width==b.Width && q.Height==b.Height && q.Stamp==row.When
                && q.Scale==dpi && q.Heat==row.Recency && q.Current==row.Current && q.Running==active){
                found=q;break;
            }
        }
        if(found==null){
            int slot=nextRail++%railTiles.Length;
            found=railTiles[slot]??(railTiles[slot]=new RailTile());
            if(found.Image==null || found.Width!=b.Width || found.Height!=b.Height) {
                if(found.Image!=null)found.Image.Dispose();
                found.Image=new Bitmap(b.Width,b.Height,PixelFormat.Format32bppPArgb);
            }
            found.Width=b.Width;found.Height=b.Height;found.Current=row.Current;
            found.Running=active;found.Stamp=row.When;found.Heat=row.Recency;found.Scale=dpi;
            using(var g=Graphics.FromImage(found.Image)){
                g.Clear(Color.Transparent);g.SmoothingMode=SmoothingMode.AntiAlias;
                DrawGlassSessionEdge(g,seg,new Rectangle(0,0,b.Width,b.Height),dpi,row.Recency,row.Current,active,row.When);
            }
        }
        target.DrawImageUnscaled(found.Image,b.Left,b.Top);
    }


    static void SidePulse(Graphics g,Rectangle b,float scale,double t,int seed){
        var part=Fx.Side;
        float u=(float)((t*.48*part.Speed+(seed&255)/256.0)%1);
        float pulse=(.5f+.5f*S(u*2*Math.PI));
        float intensity=part.Bright*(.26f+.74f*pulse*pulse);
        int red=FxRgb(0x931523,part);
        float s=scale*part.Size;
        if(part.Style==0){
            float span=b.Width*.26f;
            float x=b.Left+u*(b.Width+span*2)-span;
            var keep=g.Save();
            g.SetClip(b,CombineMode.Intersect);
            Bloom(g,x,b.Bottom-2,span,5*s,red,(int)(115*part.Glow*part.Bright));
            Bloom(g,x,b.Bottom-2,span*.57f,1.4f*s,FxRgb(0xc74137,part),(int)(190*part.Bright));
            g.Restore(keep);return;
        }
        bool inner=part.Style==1;
        var save=g.Save();
        using(var path=Rim(b.X+1,b.Y+1,b.Width-2,b.Height-2,Math.Min(b.Height*.26f,7*scale))){
            if(inner)g.SetClip(path,CombineMode.Intersect);
            else g.SetClip(path,CombineMode.Exclude);
            using(var pen=new Pen(Color.Empty)){
                for(int k=4;k>=1;k--){
                    pen.Width=(inner?4f:2.3f)*k*s;
                    pen.Color=C((int)(intensity*part.Glow*(54-9*k)),red);g.DrawPath(pen,path);
                }
                pen.Width=Math.Max(1,2*s);pen.Color=C((int)(195*intensity),red);g.DrawPath(pen,path);
            }
        }
        g.Restore(save);
    }
    static void DrawLiveRows(Graphics g, List<Row> rows, Rectangle clip, bool busy, double t, float scale)
    {
        if (rows == null || rows.Count == 0) return;
        long nowUnix = NowUnix();

        scale = Math.Max(.75f, Math.Min(4f, scale));
        using (var segPen = new Pen(Color.Transparent, Math.Max(0.7f, 0.75f * scale)))
        {
        // Pass 1: Thread rows clipped strictly to viewport AND excluding any Folder row boxes (never paint rows onto sticky groups!)
        using (var threadClip = clip.IsEmpty ? new Region() : new Region(clip))
        {
            for (int i = 0; i < rows.Count; i++)
            {
                if (rows[i].Folder && !rows[i].Box.IsEmpty)
                {
                    threadClip.Exclude(rows[i].Box);
                }
            }
            g.SetClip(threadClip, CombineMode.Replace);

            for (int i = 0; i < rows.Count; i++)
            {
                var row = rows[i];
                if (row.Folder) continue;
                Rectangle b = row.Box;
                if (b.Width < 8 || b.Height < 8) continue;
                if (!clip.IsEmpty && !b.IntersectsWith(clip)) continue;

                bool run = row.Current ? busy : row.Working;
                if (!run && !row.Current && row.Recency <= 0) continue;
                PaintEdge(g,segPen,b,scale,row,run);
                if (run && !animationsPaused && SidebarMotionEnabled()){
                    int seed=row.Key==null?(int)row.When:row.Key.GetHashCode();
                    SidePulse(g,b,scale,t,seed);
                    if(Fx.Bolt.On)DrawSidebarFork(g,b,scale,t*Fx.Side.Speed,seed);
                }
            }
        }

        // Pass 2: Folder active lines clipped strictly to viewport
        if (!clip.IsEmpty) g.SetClip(clip, CombineMode.Replace);
        else g.ResetClip();

        for (int i = 0; i < rows.Count; i++)
        {
            var row = rows[i];
            if (!row.Folder) continue;
            Rectangle b = row.Box;
            if (b.Width < 20 || b.Height < 8) continue;
            if (!clip.IsEmpty && !b.IntersectsWith(clip)) continue;

            float heat = Heat(nowUnix - row.When);
            DrawGlassFolderEdge(g, segPen, b, scale, heat, row.Current, row.When);
        }
        }
    }

    static void DrawGlassFolderEdge(Graphics g, Pen segPen, Rectangle b, float s, float heat, bool current, long when)
    {
        float strength = current ? Math.Max(0.68f, heat) : heat;
        if (strength <= 0.02f) return;

        float xStart = b.X + Math.Max(10f, 14f * s);
        float maxSpan = b.Width - Math.Max(22f, 28f * s);
        if (maxSpan < 6f) return;

        float span = current
            ? Math.Max(Math.Min(maxSpan, 24f * s), maxSpan * Math.Max(0.45f, heat * 0.85f))
            : Math.Max(Math.Min(maxSpan, 8f * s), maxSpan * heat);
        if (xStart + span > b.Right - 4f) span = (b.Right - 4f) - xStart;
        if (span < 4f) return;

        float y = b.Bottom - Math.Max(1.8f, 2.0f * s);
        int baseRgb = current ? 0x5c353c : 0x433338;
        int specRgb = current ? 0x82555d : 0x5f4a50;
        float lineW = Math.Max(0.95f, 1.15f * s);

        // Dark micro-bevel directly underneath the indicator (stays within 2px of edge)
        segPen.Width = Math.Max(0.75f, 0.85f * s);
        segPen.Color = C((int)(104f * strength), 0x040306);
        float bevelY = y + Math.Max(0.75f, 0.85f * s);
        g.DrawLine(segPen, xStart, bevelY, xStart + span, bevelY);

        // Tapered understated dark iron-crimson glass bottom edge
        var p0 = new PointF(xStart - 0.5f, y);
        var p1 = new PointF(xStart + span + 0.5f, y);
        using (var br = new LinearGradientBrush(p0, p1, C((int)(140f * strength), baseRgb), C((int)(16f * strength), baseRgb)))
        {
            br.WrapMode = WrapMode.TileFlipX;
            var cb = new ColorBlend(3);
            cb.Colors = new[]
            {
                C((int)(122f * strength), baseRgb),
                C((int)(146f * strength), baseRgb),
                C((int)(12f * strength), baseRgb)
            };
            cb.Positions = new[] { 0f, 0.62f, 1f };
            br.InterpolationColors = cb;
            using (var pen = new Pen(br, lineW))
            {
                pen.StartCap = LineCap.Flat;
                pen.EndCap = LineCap.Round;
                g.DrawLine(pen, xStart, y, xStart + span, y);
            }
        }

        // Faint dusty top sliver along the leading portion
        float specLen = Math.Min(span * 0.48f, 40f * s);
        if (specLen >= 4f)
        {
            float sy = y - Math.Max(0.55f, 0.65f * s);
            var sp0 = new PointF(xStart, sy);
            var sp1 = new PointF(xStart + specLen + 0.5f, sy);
            using (var sbr = new LinearGradientBrush(sp0, sp1, C((int)(66f * strength), specRgb), C(0, specRgb)))
            {
                sbr.WrapMode = WrapMode.TileFlipX;
                using (var spen = new Pen(sbr, Math.Max(0.62f, 0.7f * s)))
                {
                    spen.StartCap = LineCap.Flat;
                    spen.EndCap = LineCap.Flat;
                    g.DrawLine(spen, xStart, sy, xStart + specLen, sy);
                }
            }
        }

        // Single restrained micro-glint texture near the tip
        uint seed = GlassRowHash(when, b.Width, b.Height, true);
        if (span > 18f * s)
        {
            float glintStart = xStart + span * (0.28f + 0.32f * GlassUnit(ref seed));
            float glintLen = Math.Min(span * 0.16f, 8.5f * s);
            if (glintStart + glintLen < xStart + span - 2f)
            {
                segPen.Width = Math.Max(0.62f, 0.68f * s);
                segPen.Color = C((int)(40f * strength), specRgb);
                g.DrawLine(segPen, glintStart, y - 0.15f * s, glintStart + glintLen, y - 0.15f * s);
            }
        }
    }

    static void DrawGlassRustRimTexture(
        Graphics g,
        Pen segPen,
        float texL,
        float texR,
        float topY,
        float botY,
        float s,
        long when,
        int width,
        int height,
        int scratchRgb,
        int gritDarkRgb,
        int gritOxideRgb,
        int scratchMaxAlpha,
        int gritMaxAlpha,
        bool dense)
    {
        float texSpan = texR - texL;
        if (texSpan < 16f * s || (scratchMaxAlpha <= 2 && gritMaxAlpha <= 2)) return;

        // Deterministic seed excludes Box.Y so scrolling never shimmers or flickers
        uint seed = GlassRowHash(when, width, height, false);
        LineCap prevStart = segPen.StartCap;
        LineCap prevEnd = segPen.EndCap;
        segPen.StartCap = LineCap.Flat;
        segPen.EndCap = LineCap.Flat;

        // Fine brushed scratches hugging top & bottom edges
        if (scratchMaxAlpha > 2)
        {
            segPen.Width = Math.Max(0.6f, 0.7f * s);
            int topCount = dense ? 6 : 4;
            float cursor = texL + (2f + 10f * GlassUnit(ref seed)) * s;
            for (int k = 0; k < topCount && cursor < texR - 6f * s; k++)
            {
                float len = (3.5f + 12f * GlassUnit(ref seed)) * s;
                float end = Math.Min(texR - 2f * s, cursor + len);
                float posNorm = (cursor - texL) / texSpan;
                float edgeAtten = 1f - 0.58f * posNorm;
                int a = (int)(scratchMaxAlpha * (0.36f + 0.64f * GlassUnit(ref seed)) * edgeAtten);
                if (a > 2 && end > cursor + 1.5f)
                {
                    float dy = (GlassUnit(ref seed) < 0.35f ? 0.48f : -0.1f) * s;
                    segPen.Color = C(a, (k & 1) == 0 ? scratchRgb : gritOxideRgb);
                    g.DrawLine(segPen, cursor, topY + dy, end, topY + dy);
                }
                cursor = end + (8f + 18f * GlassUnit(ref seed)) * s;
            }

            int botCount = dense ? 4 : 2;
            float bCursor = texL + (8f + 20f * GlassUnit(ref seed)) * s;
            for (int k = 0; k < botCount && bCursor < texR - 6f * s; k++)
            {
                float len = (3.5f + 9.5f * GlassUnit(ref seed)) * s;
                float end = Math.Min(texR - 2f * s, bCursor + len);
                int a = (int)(scratchMaxAlpha * 0.62f * (0.36f + 0.64f * GlassUnit(ref seed)));
                if (a > 2 && end > bCursor + 1.5f)
                {
                    segPen.Color = C(a, (k & 1) == 0 ? gritOxideRgb : scratchRgb);
                    g.DrawLine(segPen, bCursor, botY + 0.08f * s, end, botY + 0.08f * s);
                }
                bCursor = end + (14f + 28f * GlassUnit(ref seed)) * s;
            }

            // Tiny oblique iron-scratch nicks strictly inside the ~1.4px bevel band
            if (dense)
            {
                segPen.Width = Math.Max(0.55f, 0.62f * s);
                for (int k = 0; k < 3; k++)
                {
                    float sx = texL + texSpan * (0.12f + 0.76f * GlassUnit(ref seed));
                    float sy = (k & 1) == 0 ? topY - 0.15f * s : botY - 0.25f * s;
                    float dx = (1.6f + 2.4f * GlassUnit(ref seed)) * s;
                    float dy = ((k & 1) == 0 ? 0.85f : -0.85f) * s;
                    int a = (int)(scratchMaxAlpha * (0.45f + 0.45f * GlassUnit(ref seed)));
                    if (a > 2 && sx + dx < texR - 2f * s)
                    {
                        segPen.Color = C(a, scratchRgb);
                        g.DrawLine(segPen, sx, sy, sx + dx, sy + dy);
                    }
                }
            }
        }

        // Tiny oxidized iron grit specks directly along the rim lines (zero interior bleed)
        if (gritMaxAlpha > 2)
        {
            int specks = dense ? 10 : 5;
            for (int k = 0; k < specks; k++)
            {
                float gx = texL + 2f * s + (texSpan - 4f * s) * GlassUnit(ref seed);
                bool onTop = GlassUnit(ref seed) < 0.56f;
                float gy = (onTop ? topY : botY) + (GlassUnit(ref seed) - 0.5f) * 1.15f * s;
                float gw = (0.85f + 0.95f * GlassUnit(ref seed)) * s;
                float gh = Math.Max(0.65f, (0.65f + 0.35f * GlassUnit(ref seed)) * s);
                float roll = GlassUnit(ref seed);
                int col = roll < 0.38f ? gritDarkRgb : (roll < 0.80f ? gritOxideRgb : scratchRgb);
                int a = (int)(gritMaxAlpha * (0.40f + 0.60f * GlassUnit(ref seed)));
                if (a > 2)
                {
                    segPen.Width = gh;
                    segPen.Color = C(a, col);
                    g.DrawLine(segPen, gx, gy, gx + gw, gy);
                }
            }
        }

        segPen.StartCap = prevStart;
        segPen.EndCap = prevEnd;
    }

    [DllImport("user32.dll")]
    static extern bool SystemParametersInfo(uint action, uint param, out int value, uint flags);
    static bool SidebarMotionEnabled()
    {
        int enabled;
        return !SystemParametersInfo(0x1042 /* SPI_GETCLIENTAREAANIMATION */, 0, out enabled, 0) || enabled != 0;
    }


    // A short discharge is anchored to its point of contact. Adjacent frames share
    // the same jagged paths; only the intensity changes until a new strike.
    static void DrawSidebarFork(Graphics g, Rectangle b, float s, double time, int key)
    {
        if(b.Height<16 || b.Width<95*s)return;
        double clock=time+EmberHash2(key,72)*2.9;
        int beat=(int)Math.Floor(clock/.58);
        int seed=unchecked(key ^ (beat*11939));
        float age=(float)(clock-beat*.58)-.17f*EmberHash2(seed,0);
        if(age<0||age>.368f)return;
        float strike=EmberSmooth(0,.026f,age)*(1-EmberSmooth(.05f,.285f,age));
        float echo=EmberSmooth(.108f,.136f,age)*(1-EmberSmooth(.143f,.338f,age));
        float power=Math.Min(1,strike+echo*(.18f+.58f*EmberHash2(seed,91)));
        if(power<.018f)return;

        power*=Math.Min(1,Fx.Side.Bright*Fx.Bolt.Bright);
        float depth=Math.Min(b.Height*.215f,7.65f*s);
        float left=b.Left+11*s,right=b.Right-53*s;
        if(right-left<36)return;
        float span=Math.Min((right-left)*.25f,(17f+19f*EmberHash2(seed,11))*s);
        bool fromTop=EmberHash2(seed,3)<.5f;
        float entry=fromTop?b.Top+1.45f*s:b.Bottom-1.45f*s;
        float dy=depth*(fromTop?1:-1);
        float step=EmberHash2(seed,8)<.5f?-span:span;
        float x=EmberLerp(left+span,right-span,EmberHash2(seed,17));
        // Local points, irregular fork lengths and a short return stroke.
        var p=new PointF[10];
        p[0]=new PointF(x,entry);
        for(int i=1;i<9;i++){
            float u=i/9f;
            float lateral=(EmberHash2(seed,i+30)-.5f)*.172f;
            float d=(float)Math.Sqrt(u)*.8f+(EmberHash2(seed,i+65)-.5f)*.39f;
            p[i]=new PointF(x+step*(u+lateral),entry+dy*Math.Min(.98f,Math.Max(.05f,d)));
        }
        p[9]=new PointF(x+step,entry+dy*(.71f+.25f*EmberHash2(seed,29)));
        using(var main=new GraphicsPath())
        using(var fork=new GraphicsPath()){
            main.AddLines(p);
            for(int j=0;j<2;j++){
                int k=j==0?2:5;
                PointF a=p[k];
                float dx=step*(j==0?-.21f-.32f*EmberHash2(seed,50):.25f+.18f*EmberHash2(seed,12));
                float dest=j==0?.94f:.12f;
                PointF tip=new PointF(a.X+dx,entry+dy*dest);
                fork.StartFigure();
                fork.AddLines(new[]{a,new PointF(a.X+dx*.27f,EmberLerp(a.Y,tip.Y,.66f)),
                     new PointF(a.X+dx*.5f,EmberLerp(a.Y,tip.Y,.48f)),tip});
            }
            Bloom(g,x,entry,span*.66f,2.6f*s,0x960304,(int)(113*power));
            Stroke(g,main,0x790303,(int)(134*power),2.85f*s);
            Stroke(g,main,0xfb1716,(int)(212*power),1.28f*s);
            Stroke(g,fork,0xff3631,(int)(226*power),.76f*s);
            Stroke(g,main,0xffbbb0,(int)(255*power),.54f*s);
        }
    }

    static void DrawGlassSessionEdge(Graphics g, Pen segPen, Rectangle b, float s, float heat, bool current, bool run, long when)
    {
        float outerPad = 0.5f;
        float x0 = b.X + outerPad;
        float y0 = b.Y + outerPad;
        float w0 = b.Width - outerPad * 2f;
        float h0 = b.Height - outerPad * 2f;

        float bevelGap = Math.Max(0.8f, 0.9f * s);
        float x = x0 + bevelGap;
        float y = y0 + bevelGap;
        float w = w0 - bevelGap * 2f;
        float h = h0 - bevelGap * 2f;
        if (w < 10f || h < 8f) return;

        float r0 = Math.Min(Math.Min(8.5f * s, h0 * 0.36f), w0 * 0.25f);
        float r = Math.Max(1.5f, r0 - bevelGap);
        float d0 = r0 * 2f;
        float d = r * 2f;

        // A static selection rim and an independent working state.
        float fade;
        float coreScale;
        int rimBaseRgb;
        int edgeRgb;
        int filamentRgb;
        int specRgb;
        int bounceRgb;
        int scratchRgb;
        int gritDarkRgb;
        int gritOxideRgb;
        int outerBevelAlpha;
        int shadowBevelAlpha;
        int innerBevelTopAlpha;
        int innerBevelBotAlpha;
        int rimLeftAlpha;
        int rimRightAlpha;
        int specLeftAlpha;
        int bounceAlpha;
        int edgeBodyAlpha;
        int edgeCoreAlpha;
        int coupledAlpha;
        int scratchMaxAlpha;
        int gritMaxAlpha;

        if (run)
        {
            fade = 1f;
            coreScale = 1.0f;
            rimBaseRgb = 0xa83c4b;
            edgeRgb = 0x982938;
            filamentRgb = 0xc9626e;
            specRgb = 0xa16970;
            bounceRgb = 0x69343c;
            scratchRgb = 0x9e686b;
            gritDarkRgb = 0x2c1417;
            gritOxideRgb = 0x6b2a2b;
            outerBevelAlpha = 132;
            shadowBevelAlpha = 100;
            innerBevelTopAlpha = 82;
            innerBevelBotAlpha = 60;
            rimLeftAlpha = 180;
            rimRightAlpha = 130;
            specLeftAlpha = 112;
            bounceAlpha = 52;
            edgeBodyAlpha = 210;
            edgeCoreAlpha = 192;
            coupledAlpha = 120;
            scratchMaxAlpha = 52;
            gritMaxAlpha = 86;
        }
        else if (current)
        {
            fade = 1f;
            coreScale = 0.95f;
            rimBaseRgb = 0x462229;
            edgeRgb = 0x7c2330;
            filamentRgb = 0xb05360;
            specRgb = 0x8c5b63;
            bounceRgb = 0x5a2f37;
            scratchRgb = 0x8a5b5e;
            gritDarkRgb = 0x2b1619;
            gritOxideRgb = 0x592629;
            outerBevelAlpha = 124;
            shadowBevelAlpha = 94;
            innerBevelTopAlpha = 74;
            innerBevelBotAlpha = 54;
            rimLeftAlpha = 162;
            rimRightAlpha = 68;
            specLeftAlpha = 98;
            bounceAlpha = 46;
            edgeBodyAlpha = 188;
            edgeCoreAlpha = 166;
            coupledAlpha = 98;
            scratchMaxAlpha = 44;
            gritMaxAlpha = 74;
        }
        else
        {
            fade = heat;
            coreScale = 0.78f;
            rimBaseRgb = 0x874b55;
            edgeRgb = 0x522128;
            filamentRgb = 0x753840;
            specRgb = 0x5c3c42;
            bounceRgb = 0x3b2126;
            scratchRgb = 0x614045;
            gritDarkRgb = 0x211215;
            gritOxideRgb = 0x422022;
            outerBevelAlpha = (int)(84f * fade);
            shadowBevelAlpha = (int)(58f * fade);
            innerBevelTopAlpha = (int)(44f * fade);
            innerBevelBotAlpha = (int)(30f * fade);
            rimLeftAlpha = (int)(142f * fade);
            rimRightAlpha = (int)(86f * fade);
            specLeftAlpha = (int)(54f * fade);
            bounceAlpha = (int)(22f * fade);
            edgeBodyAlpha = (int)(128f * fade);
            edgeCoreAlpha = (int)(90f * fade);
            coupledAlpha = (int)(52f * fade);
            scratchMaxAlpha = (int)(24f * fade);
            gritMaxAlpha = (int)(40f * fade);
        }

        var style=Fx.Side;
        coreScale*=style.Size;
        rimBaseRgb=FxRgb(rimBaseRgb,style);
        edgeRgb=FxRgb(edgeRgb,style);
        filamentRgb=FxRgb(filamentRgb,style);
        specRgb=FxRgb(specRgb,style);
        bounceRgb=FxRgb(bounceRgb,style);
        rimLeftAlpha=(int)(rimLeftAlpha*style.Bright);
        rimRightAlpha=(int)(rimRightAlpha*style.Bright);
        edgeCoreAlpha=(int)(edgeCoreAlpha*style.Bright);
        edgeBodyAlpha=(int)(edgeBodyAlpha*style.Bright);
        // Premultiplied overlay: low tint keeps the underlying text and shortcuts readable.
        int tint = run ? 31 : current ? (int)(16+11*heat) : (int)Math.Round(31f * heat);
        int color=FxRgb(run?0xfa2623:0xea9089,style);
        tint=(int)(tint*style.Bright);
        using (var plate = Rim(x, y, w, h, r))
        using (var wash = new LinearGradientBrush(new PointF(x, y), new PointF(x+w, y),
            C(tint, color), C((int)(tint*.67f), color)))
            g.FillPath(wash, plate);

        // 1) Outer dark bevel
        using (var outerPath = Rim(x0, y0, w0, h0, r0))
        {
            Stroke(g, outerPath, 0x050305, outerBevelAlpha, Math.Max(0.75f, coreScale * 0.92f * s));
        }

        if (shadowBevelAlpha > 2 && w0 > d0 + 1f && h0 > d0 + 1f)
        {
            using (var shadowPath = new GraphicsPath())
            {
                shadowPath.AddArc(x0 + w0 - d0, y0, d0, d0, 325f, 35f);
                shadowPath.AddArc(x0 + w0 - d0, y0 + h0 - d0, d0, d0, 0f, 90f);
                shadowPath.AddLine(x0 + w0 - r0, y0 + h0, x0 + r0, y0 + h0);
                Stroke(g, shadowPath, 0x020103, shadowBevelAlpha, Math.Max(0.68f, coreScale * 0.82f * s));
            }
        }

        // 2) Thin dark-crimson glass rim outline (horizontal fade via Pen brush — never fills interior)
        float coreW = Math.Max(0.7f, coreScale * s);
        using (var glassPath = Rim(x, y, w, h, r))
        using (var rimBrush = new LinearGradientBrush(
            new PointF(x - 1f, y),
            new PointF(x + w + 1f, y),
            C(rimLeftAlpha, rimBaseRgb),
            C(rimRightAlpha, rimBaseRgb)))
        {
            rimBrush.WrapMode = WrapMode.TileFlipX;
            var cb = new ColorBlend(3);
            cb.Colors = new[]
            {
                C(rimLeftAlpha, rimBaseRgb),
                C((rimLeftAlpha + rimRightAlpha) / 2, rimBaseRgb),
                C(rimRightAlpha, rimBaseRgb)
            };
            cb.Positions = new[] { 0f, 0.42f, 1f };
            rimBrush.InterpolationColors = cb;
            using (var rimPen = new Pen(rimBrush, coreW))
            {
                rimPen.LineJoin = LineJoin.Round;
                rimPen.StartCap = LineCap.Round;
                rimPen.EndCap = LineCap.Round;
                g.DrawPath(rimPen, glassPath);
            }
        }

        // 3) Inner dark micro-bevel along straight top/bottom edges (dual-plane glass thickness)
        float straightL = x + r * 0.92f;
        float straightR = x + w - r * 0.92f;
        if (straightR > straightL + 4f)
        {
            float innerOff = Math.Max(0.75f, 0.85f * s);
            segPen.Width = Math.Max(0.62f, 0.70f * s);
            if (innerBevelTopAlpha > 2)
            {
                segPen.Color = C(innerBevelTopAlpha, 0x050305);
                g.DrawLine(segPen, straightL, y + innerOff, straightR, y + innerOff);
            }
            if (innerBevelBotAlpha > 2)
            {
                segPen.Color = C(innerBevelBotAlpha, 0x050305);
                g.DrawLine(segPen, straightL, y + h - innerOff, straightR, y + h - innerOff);
            }
        }

        // 4) Thin dusty-crimson refractive top highlight (upper-left corner -> tapering across top rim)
        if (specLeftAlpha > 2 && w > d + 1f)
        {
            using (var topPath = new GraphicsPath())
            {
                topPath.AddArc(x, y, d, d, 198f, 72f);
                topPath.AddArc(x + w - d, y, d, d, 270f, 62f);
                using (var specBrush = new LinearGradientBrush(
                    new PointF(x - 1f, y),
                    new PointF(x + w + 1f, y),
                    C(specLeftAlpha, specRgb),
                    C((int)(specLeftAlpha * 0.14f), specRgb)))
                {
                    specBrush.WrapMode = WrapMode.TileFlipX;
                    var scb = new ColorBlend(4);
                    scb.Colors = new[]
                    {
                        C((int)(specLeftAlpha * 0.88f), specRgb),
                        C(specLeftAlpha, specRgb),
                        C((int)(specLeftAlpha * 0.42f), specRgb),
                        C((int)(specLeftAlpha * 0.10f), specRgb)
                    };
                    scb.Positions = new[] { 0f, 0.16f, 0.56f, 1f };
                    specBrush.InterpolationColors = scb;
                    using (var specPen = new Pen(specBrush, Math.Max(0.66f, coreScale * 0.80f * s)))
                    {
                        specPen.LineJoin = LineJoin.Round;
                        specPen.StartCap = LineCap.Round;
                        specPen.EndCap = LineCap.Round;
                        g.DrawPath(specPen, topPath);
                    }
                }
            }
        }

        // 5) Faint bottom-right Fresnel return reflection
        if (bounceAlpha > 2 && w > d + 4f)
        {
            float bounceLen = Math.Min((w - d) * 0.46f, 96f * s);
            float bx1 = x + w - r - bounceLen;
            float bx2 = x + w - r;
            if (bx2 > bx1 + 2f)
            {
                using (var bouncePath = new GraphicsPath())
                {
                    bouncePath.AddLine(bx1, y + h, bx2, y + h);
                    bouncePath.AddArc(x + w - d, y + h - d, d, d, 90f, -60f);
                    using (var bBrush = new LinearGradientBrush(
                        new PointF(bx1 - 0.5f, y + h),
                        new PointF(x + w + 0.5f, y + h),
                        C(0, bounceRgb),
                        C(bounceAlpha, bounceRgb)))
                    {
                        bBrush.WrapMode = WrapMode.TileFlipX;
                        using (var bPen = new Pen(bBrush, Math.Max(0.62f, coreScale * 0.72f * s)))
                        {
                            bPen.LineJoin = LineJoin.Round;
                            bPen.StartCap = LineCap.Flat;
                            bPen.EndCap = LineCap.Round;
                            g.DrawPath(bPen, bouncePath);
                        }
                    }
                }
            }
        }

        // 6) Fine rusted-iron edge texture (scratches + oxidized grit, strictly on border, scroll-stable)
        float texL = x + r;
        float texR = x + w - r;
        if (texR > texL + 16f * s)
        {
            DrawGlassRustRimTexture(
                g, segPen, texL, texR, y, y + h, s, when, b.Width, b.Height,
                scratchRgb, gritDarkRgb, gritOxideRgb, scratchMaxAlpha, gritMaxAlpha, current);
        }

        // 7) Small dark-crimson glass edge segment (left edge wrapping gently around corners + tapered bottom-left couple)
        if (edgeBodyAlpha > 2 && h >= d)
        {
            using (var leftEdge = new GraphicsPath())
            {
                leftEdge.AddArc(x, y + h - d, d, d, 132f, 48f);
                leftEdge.AddArc(x, y, d, d, 180f, 48f);
                float leftW = current ? Math.Max(1.3f, 1.55f * s) : Math.Max(1.0f, 1.15f * s);
                float filW = current ? Math.Max(0.62f, 0.72f * s) : Math.Max(0.5f, 0.56f * s);
                Stroke(g, leftEdge, edgeRgb, edgeBodyAlpha, leftW);
                Stroke(g, leftEdge, filamentRgb, edgeCoreAlpha, filW);
            }
        }

        if (coupledAlpha > 2 && w > d + 4f)
        {
            float coupleLen = Math.Min((w - d) * 0.30f, 74f * s);
            float cx2 = x + r + coupleLen;
            using (var couplePath = new GraphicsPath())
            {
                couplePath.AddArc(x, y + h - d, d, d, 128f, -38f);
                couplePath.AddLine(x + r, y + h, cx2, y + h);
                using (var cBrush = new LinearGradientBrush(
                    new PointF(x - 0.5f, y + h),
                    new PointF(cx2 + 0.5f, y + h),
                    C(coupledAlpha, edgeRgb),
                    C(0, edgeRgb)))
                {
                    cBrush.WrapMode = WrapMode.TileFlipX;
                    using (var cPen = new Pen(cBrush, Math.Max(0.8f, coreScale * 1.05f * s)))
                    {
                        cPen.LineJoin = LineJoin.Round;
                        cPen.StartCap = LineCap.Round;
                        cPen.EndCap = LineCap.Flat;
                        g.DrawPath(cPen, couplePath);
                    }
                }
            }
        }

    }

    static uint GlassRowHash(long when, int width, int height, bool folder)
    {
        unchecked
        {
            uint h = (uint)(when ^ (when >> 32));
            h ^= (uint)width * 2654435761u;
            h ^= (uint)height * 2246822519u;
            if (folder) h ^= 0x9e3779b9u;
            h ^= h >> 16;
            h *= 0x7feb352du;
            h ^= h >> 15;
            h *= 0x846ca68bu;
            h ^= h >> 16;
            return h == 0u ? 0x6d2b79f5u : h;
        }
    }

    static float GlassUnit(ref uint state)
    {
        unchecked
        {
            state ^= state << 13;
            state ^= state >> 17;
            state ^= state << 5;
            return (state & 0x00FFFFFFu) / 16777216f;
        }
    }

    // --- 2. Composer-Only Oxide Texture Source (Aspect-Preserving Crop, Never Drawn on ChatPanelRect) ---
    static class ComposerOxideTexture
    {
        static Bitmap source;
        static bool loadAttempted;

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
        public static bool EnsureLoaded()
        {
            if (loadAttempted) return source != null;
            loadAttempted = true;
            string[] candidates = new[]
            {
                Path.Combine(BaseDir, "oxide.png"),
                Path.GetFullPath(Path.Combine(BaseDir, "..", "oxide.png")),
                Path.Combine(Environment.CurrentDirectory, "oxide.png")
            };
            for (int i = 0; i < candidates.Length; i++)
            {
                string path = candidates[i];
                if (!File.Exists(path)) continue;
                try
                {
                    using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var tmp = Image.FromStream(fs))
                    {
                        var bmp = new Bitmap(tmp.Width, tmp.Height, PixelFormat.Format32bppArgb);
                        using (var g = Graphics.FromImage(bmp))
                        {
                            g.DrawImage(tmp, 0, 0, tmp.Width, tmp.Height);
                        }
                        source = bmp;
                        return true;
                    }
                }
                catch
                {
                    source = null;
                }
            }
            return false;
        }

        public static Rectangle ComputeAspectCrop(int srcW, int srcH, int targetW, int targetH)
        {
            if (srcW <= 0 || srcH <= 0 || targetW <= 0 || targetH <= 0) return Rectangle.Empty;
            double srcAspect = (double)srcW / srcH;
            double dstAspect = (double)targetW / targetH;
            int cropW, cropH, cropX, cropY;
            if (srcAspect < dstAspect)
            {
                cropW = srcW;
                cropH = Math.Max(1, Math.Min(srcH, (int)Math.Round(srcW / dstAspect)));
                cropX = 0;
                // Top band of oxide.png holds the richest natural edge-copper patina
                cropY = Math.Min(srcH - cropH, (int)Math.Round(srcH * 0.015));
            }
            else
            {
                cropH = srcH;
                cropW = Math.Max(1, Math.Min(srcW, (int)Math.Round(srcH * dstAspect)));
                cropX = (srcW - cropW) / 2;
                cropY = 0;
            }
            return new Rectangle(cropX, cropY, cropW, cropH);
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
        public static Bitmap CreateAspectCroppedSample(int targetW, int targetH)
        {
            if (!EnsureLoaded() || source == null || targetW < 4 || targetH < 4) return null;
            Rectangle crop = ComputeAspectCrop(source.Width, source.Height, targetW, targetH);
            if (crop.IsEmpty) return null;
            var dst = new Bitmap(targetW, targetH, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(dst))
            {
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.DrawImage(source, new Rectangle(0, 0, targetW, targetH), crop, GraphicsUnit.Pixel);
            }
            return dst;
        }

        [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)]
        public static void Dispose()
        {
            if (source != null) { source.Dispose(); source = null; }
            loadAttempted = false;
        }
    }
}
