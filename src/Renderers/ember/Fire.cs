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
    // ===================== EmberEffects: Obsidian Black-Core & Dark-Wine Lightning (C# 5, inside Arc) =====================

    // ===================== Ink Fire Atlas & Ember Particles =====================
    const int InkAtlasCols = 10;
    const int InkAtlasRows = 39;
    const int InkAtlasTotalFrames = 390;
    const double InkAtlasFps = 130.0;
    const float InkBaseHeight = 92f;
    const int InkParticleCount = 42;
    const int InkLoadIdle = 0;
    const int InkLoadBusy = 1;
    const int InkLoadReady = 2;
    const int InkLoadFailed = 3;
    const long InkRetryCooldownTicks = 30000000L; // 3s

    struct InkParticle
    {
        public float SpawnU;
        public float SpawnJitter;
        public float BaseY;
        public float Rise;
        public float Drift;
        public float CurlAmp;
        public float CurlFreq;
        public float CurlPhase;
        public float Life;
        public float Phase;
        public float Size;
        public float EnergyMin;
        public float Bright;
        public float BreathSpeed;
        public float BreathPhase;
        public bool HasGlow;
        public int Seed;
    }

    static readonly object InkDrawLock = new object();
    static FlameStream InkAtlas;
    static void ReadExact(Stream file,byte[] bytes,int length){
        for(int pos=0;pos<length;){
            int n=file.Read(bytes,pos,length-pos);
            if(n<=0)throw new EndOfStreamException();
            pos+=n;
        }
    }
    sealed class FlameStream:IDisposable {
        public readonly FileStream FileHandle=new FileStream(Path.Combine(BaseDir,"flame.bin"),FileMode.Open,FileAccess.Read,FileShare.Read,4096,FileOptions.RandomAccess);
        public readonly long[] Offsets=new long[InkAtlasTotalFrames];
        public readonly int[] Sizes=new int[InkAtlasTotalFrames];
        [DllImport("cabinet.dll")] static extern bool CreateDecompressor(uint algorithm,IntPtr allocator,out IntPtr handle);
        [DllImport("cabinet.dll")] static extern bool CloseDecompressor(IntPtr handle);
        [DllImport("cabinet.dll")] static extern bool Decompress(IntPtr handle,byte[] input,UIntPtr length,[Out] ushort[] output,UIntPtr capacity,out UIntPtr size);
        IntPtr decoder;
        byte[] packed;
        public readonly int[] PackedSizes=new int[InkAtlasTotalFrames];
        public void Open(int version){
            if(version==0x464c4d32)return; // Previous installations use raw RLE.
            if(version!=0x464c4d33||!CreateDecompressor(4,IntPtr.Zero,out decoder))throw new InvalidDataException();
            packed=new byte[300000];
        }
        public void Index(BinaryReader reader,int frame,int length){
            int stored=packed==null?length:reader.ReadInt32();
            if(stored<=0||(packed!=null&&stored>packed.Length)||stored>FileHandle.Length-FileHandle.Position)
                throw new InvalidDataException();
            Offsets[frame]=FileHandle.Position;
            Sizes[frame]=length;
            PackedSizes[frame]=stored;
        }
        public const int MaxBytes=960*144*2;
        byte[] raw;
        public readonly ushort[] Tile=new ushort[960*144];
        public void Read(int index){
            if(FileHandle.Position!=Offsets[index])FileHandle.Position=Offsets[index];
            if(packed==null){
                if(raw==null)raw=new byte[MaxBytes];
                ReadExact(FileHandle,raw,Sizes[index]);
                Buffer.BlockCopy(raw,0,Tile,0,Sizes[index]);
                return;
            }
            ReadExact(FileHandle,packed,PackedSizes[index]);
            {
                UIntPtr decoded;
                if(!Decompress(decoder,packed,(UIntPtr)PackedSizes[index],Tile,(UIntPtr)Sizes[index],out decoded)||
                   decoded.ToUInt64()!=(ulong)Sizes[index])throw new InvalidDataException();
            }
        }
        public void Dispose(){
            if(decoder!=IntPtr.Zero){CloseDecompressor(decoder);decoder=IntPtr.Zero;}
            FileHandle.Dispose();
        }
    }
    // Sparse emission sites sampled from each flame when the atlas is unpacked.
    static volatile ushort[][] inkSources;
    static int InkLoadState;
    static long InkRetryAtTicks;


    static readonly PointF[] InkDstPts = new PointF[3];
    static readonly SolidBrush InkParticleBrush = new SolidBrush(Color.Black);
    static readonly Pen InkTailPen = InkCreateTailPen();
    static readonly InkParticle[] InkParticles = InkBuildParticles();

    static Pen InkCreateTailPen()
    {
        Pen pen = new Pen(Color.Black, 0.45f);
        pen.StartCap = LineCap.Round;
        pen.EndCap = LineCap.Round;
        return pen;
    }

    static InkParticle[] InkBuildParticles()
    {
        InkParticle[] arr = new InkParticle[InkParticleCount];
        Random rng = new Random(20261223);
        int glowMaskCount = 0;
        for (int i = 0; i < InkParticleCount; i++)
        {
            InkParticle p = new InkParticle();
            // Golden-ratio stratified spread keeps ash sparse and balanced across width
            double baseU = (i * 0.61803398875 + 0.07) % 1.0;
            p.SpawnU = 0.04f + (float)baseU * 0.92f;
            p.SpawnJitter = 0.04f + (float)rng.NextDouble() * 0.08f;
            p.BaseY = (float)rng.NextDouble();
            p.Rise = (float)rng.NextDouble();
            p.Drift = ((float)rng.NextDouble() - 0.5f) * 18f;
            p.CurlAmp = 1.1f + (float)rng.NextDouble() * 4.3f;
            p.CurlFreq = 4.2f + (float)rng.NextDouble() * 5.2f;
            p.CurlPhase = (float)(rng.NextDouble() * Math.PI * 2.0);
            p.Life = 0.31f + (float)rng.NextDouble() * 0.55f;
            p.Phase = (float)rng.NextDouble();
            // Hair-fine specks in 0.42..0.98 px range
            p.Size = 0.42f + (float)rng.NextDouble() * 0.56f;
            p.Bright = 0.74f + (float)rng.NextDouble() * 0.26f;
            p.BreathSpeed = 0.75f + (float)rng.NextDouble() * 0.75f;
            p.BreathPhase = (float)(rng.NextDouble() * Math.PI * 2.0);
            // Smooth density ramp: ~18 specks at running energy (0.34), full 42 at typing (1.0)
            float rank = (float)i / (float)(InkParticleCount - 1);
            p.EnergyMin = rank * 0.72f;
            // Only ~6 sparse particles carry a subtle afterglow halo
            bool glow = (i == 2 || i == 9 || i == 17 || i == 25 || i == 33 || i == 39);
            if (glow)
            {
                glowMaskCount++;
                p.HasGlow = true;
                if (p.Size < 0.62f) p.Size = 0.62f + (float)rng.NextDouble() * 0.30f;
            }
            p.Seed = 131 + i * 977 + glowMaskCount * 31;
            arr[i] = p;
        }
        return arr;
    }

    static float InkClamp01(float v)
    {
        if (v <= 0f) return 0f;
        if (v >= 1f) return 1f;
        return v;
    }

    static float InkSmoothStep(float edge0, float edge1, float x)
    {
        float d = edge1 - edge0;
        if (d <= 0.00001f) return x >= edge1 ? 1f : 0f;
        float t = InkClamp01((x - edge0) / d);
        return t * t * (3f - 2f * t);
    }

    static float InkHash01(int n)
    {
        unchecked
        {
            uint x = (uint)n;
            x ^= x >> 16;
            x *= 0x7feb352dU;
            x ^= x >> 15;
            x *= 0x846ca68bU;
            x ^= x >> 16;
            return (x & 0x00FFFFFFU) / 16777215f;
        }
    }

    static int InkFrameIndex(double t)
    {
        double f = Math.Floor(t * InkAtlasFps);
        double m = f % InkAtlasTotalFrames;
        int idx = (int)m;
        if (idx < 0) idx += InkAtlasTotalFrames;
        if (idx >= InkAtlasTotalFrames) idx -= InkAtlasTotalFrames;
        return idx;
    }

    static int InkLerpRgb(int c0, int c1, float t)
    {
        float k = InkClamp01(t);
        int r0 = (c0 >> 16) & 255;
        int g0 = (c0 >> 8) & 255;
        int b0 = c0 & 255;
        int r1 = (c1 >> 16) & 255;
        int g1 = (c1 >> 8) & 255;
        int b1 = c1 & 255;
        int r = r0 + (int)((r1 - r0) * k + 0.5f);
        int g = g0 + (int)((g1 - g0) * k + 0.5f);
        int b = b0 + (int)((b1 - b0) * k + 0.5f);
        return (r << 16) | (g << 8) | b;
    }

    static void WarmInkFire()
    {
        InkKickLoad();
    }

    static void InkKickLoad()
    {
        if (Interlocked.CompareExchange(ref InkAtlas, null, null) != null) return;
        int state = Interlocked.CompareExchange(ref InkLoadState, 0, 0);
        if (state == InkLoadBusy || state == InkLoadReady) return;
        if (state == InkLoadFailed && DateTime.UtcNow.Ticks < Interlocked.Read(ref InkRetryAtTicks)) return;
        if (Interlocked.CompareExchange(ref InkLoadState, InkLoadBusy, state) != state) return;
        try
        {
            if (!ThreadPool.QueueUserWorkItem(InkLoadWorker))
            {
                Interlocked.Exchange(ref InkRetryAtTicks, DateTime.UtcNow.Ticks + InkRetryCooldownTicks);
                Interlocked.Exchange(ref InkLoadState, InkLoadFailed);
            }
        }
        catch
        {
            Interlocked.Exchange(ref InkRetryAtTicks, DateTime.UtcNow.Ticks + InkRetryCooldownTicks);
            Interlocked.Exchange(ref InkLoadState, InkLoadFailed);
        }
    }

    // A compact lossless indexed atlas. Each frame is a list of colour indices
    // and transparent skips. Decode only the current frames, without allocating.
    static int[][] inkPalette;
    static int lastShade=-1;
    static int[][] BuildFireShades(int[] palette){
        var tables=new int[21][];
        for(int level=0;level<=20;level++){
            int a=236+level;
            var table=tables[level]=new int[palette.Length];
            for(int j=0;j<table.Length;j++){
                uint c=(uint)palette[j];
                uint rb=(((c&0xff00ff)*(uint)a+0x800080)>>8)&0xff00ff;
                uint ag=((((c>>8)&0xff00ff)*(uint)a+0x800080)>>8)&0xff00ff;
                table[j]=unchecked((int)(rb|(ag<<8)));
            }
        }
        return tables;
    }
    static readonly int[] inkPixels=new int[960*144];
    // Pre-scale into a reusable premultiplied tile, one per flame band.
    // Interpolate B/R and A/G together with fixed-point weights.
    sealed class FireBandBuffer : IDisposable {
        Bitmap image;
        int width,height;
        readonly int[] output = new int[960*144], xs=new int[960];
        readonly uint[] fx=new uint[960];
        GCHandle pixels;
        public void Dispose(){
            if(image!=null)image.Dispose();
            image=null;
            if(pixels.IsAllocated)pixels.Free();
        }
        public Bitmap Resize(int w,int h,FxPart part){
            if(image==null||width!=w||height!=h){
                if(image!=null)image.Dispose();
                width=w;height=h;
                // A fixed LOH buffer is shared with GDI+. The image never outlives the pin.
                if(!pixels.IsAllocated)pixels=GCHandle.Alloc(output,GCHandleType.Pinned);
                image=new Bitmap(w,h,w*4,PixelFormat.Format32bppPArgb,pixels.AddrOfPinnedObject());
                for(int i=0;i<w;i++){
                    int x=Math.Max(0,Math.Min(959*256-1,((2*i+1)*960*128)/w-128));
                    xs[i]=x>>8;fx[i]=(uint)(x&255);
                }
            }
            var src=inkPixels;var dst=output;int k=0;
            const uint mask=0xff00ff,round=0x800080;
            for(int j=0;j<h;j++){
                int y=Math.Max(0,Math.Min(143*256-1,((2*j+1)*144*128)/h-128));
                int offset=(y>>8)*960;
                uint ty=(uint)(y&255),iy=256-ty;
                for(int i=0;i<w;i++){
                    int at=offset+xs[i];
                    uint a=(uint)src[at],b=(uint)src[at+1],c=(uint)src[at+960],d=(uint)src[at+961];
                    if((a|b|c|d)==0){dst[k++]=0;continue;}
                    uint r=fx[i],l=256-r;
                    uint rb0=(((a&mask)*l+(b&mask)*r+round)>>8)&mask;
                    uint rb1=(((c&mask)*l+(d&mask)*r+round)>>8)&mask;
                    uint ag0=((((a>>8)&mask)*l+((b>>8)&mask)*r+round)>>8)&mask;
                    uint ag1=((((c>>8)&mask)*l+((d>>8)&mask)*r+round)>>8)&mask;
                    dst[k++]=unchecked((int)((((rb0*iy+rb1*ty+round)>>8)&mask)|((ag0*iy+ag1*ty+round)&0xff00ff00)));
                }
            }
            // Keep the black core intact. Only tint the bright contour of the original atlas.
            if(part.Palette!=3||part.Glow!=1||part.Bright!=1){
                int tint=FxRgb(0xff9994,part);
                int rr=tint>>16,gg=(tint>>8)&255,bb=tint&255;
                for(int i=0;i<k;i++){
                    int px=dst[i],l=(px>>16)&255;
                    if(l<3)continue;
                    int a=(int)((uint)px>>24);
                    int lum=Math.Min(a,(int)(l*part.Glow*part.Bright));
                    if(lum<l)a=Math.Max(0,a-l+lum);
                    dst[i]=(a<<24)|((lum*rr/255)<<16)|((lum*gg/255)<<8)|lum*bb/255;
                }
            }
            return image;
        }
    }
    static readonly FireBandBuffer composerFire=new FireBandBuffer(),accountFire=new FireBandBuffer();
    static void PaintBand(Graphics g,float x0,float x1,float height,bool isFooter){
        InkDstPts[0]=new PointF(x0,-height);
        InkDstPts[1]=new PointF(x1,0);
        InkDstPts[2]=PointF.Empty;
        g.TransformPoints(CoordinateSpace.Device,CoordinateSpace.World,InkDstPts);
        int left=(int)Math.Round(InkDstPts[0].X),bottom=(int)Math.Round(InkDstPts[1].Y);
        int w=Math.Max(1,Math.Min(960,(int)Math.Round(InkDstPts[1].X)-left));
        int h=Math.Max(1,Math.Min(144,(int)Math.Round(bottom-InkDstPts[0].Y)));
        var layer=(isFooter?accountFire:composerFire).Resize(w,h,isFooter?Fx.Account:Fx.Fire);
        var hold=g.Save();
        try{
            g.ResetTransform();
            g.DrawImageUnscaled(layer,left,bottom-h);
        }finally{g.Restore(hold);}
    }


    static int previousTile=-1;
    static void InkUnpack(FlameStream stream,int index,float alpha) {
        int shade=Math.Min(20,Math.Max(0,(int)(alpha*256+.5f)-236));
        if(previousTile==index&&shade==lastShade)return;
        if(previousTile!=index)stream.Read(index);
        var data=stream.Tile;int length=stream.Sizes[index]/2;
        int j=0;var palette=inkPalette[shade];var d=inkPixels;
        Array.Clear(d,0,d.Length);
        for(int i=0;i<length;i++){
            int v=data[i];if(v>=32768){j+=v-32768;continue;}d[j++]=palette[v];
        }
        previousTile=index;lastShade=shade;
    }
    static void InkLoadWorker(object unused)
    {
        FlameStream frames=null;
        var sources=new ushort[InkAtlasTotalFrames][];
        try{
            frames=new FlameStream();
            using(var pack=new BinaryReader(frames.FileHandle,Encoding.UTF8,true)){
                frames.Open(pack.ReadInt32());
                int count=pack.ReadInt32();
                if(count<1||count>32768)throw new InvalidDataException();
                var colors=new int[count];
                for(int i=0;i<count;i++)colors[i]=pack.ReadInt32();
                if(pack.ReadInt32()!=InkAtlasTotalFrames)throw new InvalidDataException();
                for(int f=0;f<InkAtlasTotalFrames;f++){
                    int size=pack.ReadInt32();
                    if(size<=0||size>FlameStream.MaxBytes||(size&1)!=0)throw new InvalidDataException();
                    frames.Index(pack,f,size);
                    frames.Read(f);var src=frames.Tile;
                    var sites=new List<ushort>(220);
                    int p=0;
                    for(int i=0;i<size/2;i++){
                        int v=src[i];
                        if(v>=32768){p+=v-32768;continue;}
                        if(v>=count)throw new InvalidDataException();
                        if(p>=116*960 && p<117*960){
                            int x=p-116*960;
                            if(x>=2&&x<958&&x%3==2&&((uint)colors[v]>>24)>180&&((colors[v]>>16)&255)<38)sites.Add((ushort)x);
                        }
                        p++;
                    }
                    if(p!=960*144)throw new InvalidDataException();
                    sources[f]=sites.ToArray();
                }
                inkPalette=BuildFireShades(colors);
            }
            inkSources=sources;
            Interlocked.Exchange(ref InkAtlas,frames);
            Interlocked.Exchange(ref InkLoadState,InkLoadReady);
        }catch{
            if(frames!=null)frames.Dispose();
            Interlocked.Exchange(ref InkRetryAtTicks,DateTime.UtcNow.Ticks+InkRetryCooldownTicks);
            Interlocked.Exchange(ref InkLoadState,InkLoadFailed);
        }
    }


    static void InkEvalParticlePos(ref InkParticle p, float u, double t, float baseX, float wave, float e, float hNorm, float sc, out float px, out float py)
    {
        float y0 = -(1.5f + p.BaseY * (5.0f + 5.5f * wave)) * sc;
        float maxRise = (25f + p.Rise * 28f) * sc * (0.45f + 0.55f * hNorm);
        float riseCurve = 1f - (float)Math.Pow(1f - u, 1.35);
        py = y0 - riseCurve * maxRise;

        float drift = p.Drift * u * sc * (0.65f + 0.35f * e);
        float curlSpread = 0.25f + 0.75f * u;
        float curl = (S(u * p.CurlFreq + p.CurlPhase + t * 0.35) * 0.70f
            + S(u * p.CurlFreq * 1.85 + p.CurlPhase * 1.70 - t * 0.22) * 0.30f)
            * p.CurlAmp * sc * curlSpread;
        px = baseX + drift + curl;
    }

    static void InkDrawParticlesLocked(Graphics g, float x0, float w, double t, float e, float fade, float hNorm, float sc)
    {
        float widthMask = InkSmoothStep(24f, 120f, w);
        float globalEnv = fade * widthMask;
        if (globalEnv <= 0.004f) return;

        for (int i = 0; i < InkParticles.Length; i++)
        {
            InkParticle p = InkParticles[i];
            float slotEnv = InkSmoothStep(p.EnergyMin, p.EnergyMin + 0.26f, e);
            if (slotEnv <= 0.004f) continue;

            double raw = t / p.Life + p.Phase;
            double cycD = Math.Floor(raw);
            float u = (float)(raw - cycD);
            int cyc = unchecked((int)(long)cycD);

            // Fade smoothly to 0 at both u=0 and u=1 so wrap-around never jumps
            float lifeEnv = InkSmoothStep(0f, 0.14f, u) * (1f - InkSmoothStep(0.58f, 1f, u));
            float env = globalEnv * slotEnv * lifeEnv;
            if (env <= 0.006f) continue;

            float cycleOffset = (InkHash01(p.Seed + cyc * 7919) - 0.5f) * p.SpawnJitter;
            float spawnU = InkClamp01(p.SpawnU + cycleOffset);
            var table=inkSources;
            if (table==null) continue;
            var sites=table[InkFrameIndex((cycD-p.Phase)*p.Life)];
            if (sites==null || sites.Length==0) continue;
            spawnU=sites[Math.Min(sites.Length-1,(int)(sites.Length*spawnU))]/960f;
            float edgeMask = InkSmoothStep(0f, 0.055f, spawnU) * InkSmoothStep(0f, 0.055f, 1f - spawnU);
            env *= edgeMask;
            if (env <= 0.006f) continue;

            // Match sparse distribution to gentle rolling flame ridges
            float wave = 0.50f
                + 0.28f * S(spawnU * 12.5663706 - t * 1.15)
                + 0.22f * S(spawnU * 18.8495559 + t * 0.72 + 1.3);
            if (wave < 0f) wave = 0f;
            if (wave > 1f) wave = 1f;
            env *= (0.72f + 0.28f * wave);

            if (p.HasGlow)
            {
                // Slow thermal breathing on the rare glowing embers (no high-frequency flicker)
                env *= (0.88f + 0.12f * S(t * p.BreathSpeed + p.BreathPhase));
            }

            float baseX = x0 + spawnU * w;
            float px, py;
            InkEvalParticlePos(ref p, u, t, baseX, wave, e, hNorm, sc, out px, out py);

            // Pearl-grey particles leave the crest and darken into fine ash.
            int rgb = p.HasGlow ? InkLerpRgb(0xf1f1f1,0x444444,u)
                                : InkLerpRgb(0xb6b6b6,0x232323,u);
            float d = p.Size * sc * (1f - 0.28f * u);
            if (d < 0.35f) d = 0.35f;

            if (p.HasGlow)
            {
                float uPrev = u - 0.025f;
                if (uPrev > 0.04f && u < 0.86f)
                {
                    float tx, ty;
                    InkEvalParticlePos(ref p, uPrev, t, baseX, wave, e, hNorm, sc, out tx, out ty);
                    float dx = px - tx;
                    float dy = py - ty;
                    float segLen = (float)Math.Sqrt(dx * dx + dy * dy);
                    float maxSeg = 2.4f * sc;
                    if (segLen > 0.25f)
                    {
                        if (segLen > maxSeg)
                        {
                            float s = maxSeg / segLen;
                            tx = px - dx * s;
                            ty = py - dy * s;
                        }
                        int tailA = (int)(58f * env * p.Bright + 0.5f);
                        if (tailA > 1)
                        {
                            InkTailPen.Width = Math.Max(0.32f, 0.45f * sc);
                            InkTailPen.Color = C(tailA, InkLerpRgb(rgb, 0x424242, 0.45f));
                            g.DrawLine(InkTailPen, tx, ty, px, py);
                        }
                    }
                }

                float haloD = d * 2.85f;
                int haloA = (int)(44f * env * p.Bright + 0.5f);
                if (haloA > 1)
                {
                    InkParticleBrush.Color = C(haloA, 0xd5d5d5);
                    g.FillEllipse(InkParticleBrush, px - haloD * 0.5f, py - haloD * 0.5f, haloD, haloD);
                }
            }

            // Crisp core alpha compensates for sub-pixel anti-aliasing on 0.4..1px dots
            int coreA = (int)((p.HasGlow ? 236f : 212f) * env * p.Bright + 0.5f);
            if (coreA > 1)
            {
                InkParticleBrush.Color = C(coreA, rgb);
                g.FillEllipse(InkParticleBrush, px - d * 0.5f, py - d * 0.5f, d, d);
            }
        }
    }

    static void DrawInkFire(Graphics g, float x0, float x1, double t, float energy, float scale,bool isFooter)
    {
        if (g == null) return;
        float w = x1 - x0;
        if (w < 2f || float.IsNaN(w) || float.IsInfinity(w)) return;
        if (double.IsNaN(t) || double.IsInfinity(t)) return;
        float e = energy;
        if (e <= 0.002f || float.IsNaN(e)) return;
        if (e > 1f) e = 1f;
        float sc = (scale > 0.01f && !float.IsNaN(scale) && !float.IsInfinity(scale)) ? scale : 1f;

        InkKickLoad();

        float fade = InkSmoothStep(0f, 0.20f, e);
        float hNorm = 0.43f + 0.57f * (float)Math.Pow(e, 0.78);
        float dstH=Math.Min(T-3,FireHeight(e)*sc*(isFooter?1:Fx.Fire.Size));
        float atlasAlpha = (.92f+.08f*e);

        var atlas = Interlocked.CompareExchange(ref InkAtlas, null, null);

        InterpolationMode oldInterp = g.InterpolationMode;
        PixelOffsetMode oldPixel = g.PixelOffsetMode;
        CompositingQuality oldComp = g.CompositingQuality;
        SmoothingMode oldSmooth = g.SmoothingMode;

        lock (InkDrawLock)
        {
            if (atlas != null && atlasAlpha > 0.004f)
            {
                {
                    InkUnpack(atlas,InkFrameIndex(t),atlasAlpha);
                    g.CompositingQuality = CompositingQuality.HighSpeed;
                    g.InterpolationMode = InterpolationMode.Bilinear;
                    g.PixelOffsetMode = PixelOffsetMode.Half;
                    PaintBand(g,x0,x1,dstH,isFooter);
                }
            }

            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            InkDrawParticlesLocked(g, x0, w, t, e, fade, hNorm, sc);
        }

        g.InterpolationMode = oldInterp;
        g.PixelOffsetMode = oldPixel;
        g.CompositingQuality = oldComp;
        g.SmoothingMode = oldSmooth;
    }

    [ThreadStatic] static PointF[] EmberForkBuf;
    [ThreadStatic] static PointF[] EmberBranchBuf;
    [ThreadStatic] static float lastFire;
    [ThreadStatic] static double lastFireAt;
    const int EmberRgbWineDark = 0x250203;
    const int EmberRgbWineMid = 0x3e0206;
    const int EmberRgbWineBright = 0x610710;
    const int EmberRgbRubyEdge = 0x850916;
    const int EmberRgbSparkHot = 0xa71b20;

    static void EmberEnsureBuffers()
    {
        if (EmberForkBuf != null) return;
        EmberForkBuf = new PointF[17];
        EmberBranchBuf = new PointF[9];
    }

    static float EmberClamp(float v, float lo, float hi)
    {
        if (v < lo) return lo;
        if (v > hi) return hi;
        return v;
    }

    static float EmberLerp(float a, float b, float t)
    {
        return a + (b - a) * t;
    }

    static float EmberSmooth(float e0, float e1, float x)
    {
        float d = e1 - e0;
        if (Math.Abs(d) < 0.00001f) return x >= e1 ? 1f : 0f;
        float t = EmberClamp((x - e0) / d, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    static float EmberFade(float t)
    {
        return t * t * t * (t * (t * 6f - 15f) + 10f);
    }

    static float EmberHash2(int ix, int iy)
    {
        unchecked
        {
            uint n = (uint)(ix * 374761393 + iy * 668265263);
            n = (n ^ (n >> 13)) * 1274126177u;
            n = n ^ (n >> 16);
            return (n & 0x00FFFFFFu) / 16777215f;
        }
    }

    static float EmberNoise2(float x, float y)
    {
        int ix = (int)Math.Floor(x);
        int iy = (int)Math.Floor(y);
        float fx = x - ix;
        float fy = y - iy;
        float u = EmberFade(fx);
        float v = EmberFade(fy);

        float n00 = EmberHash2(ix, iy);
        float n10 = EmberHash2(ix + 1, iy);
        float n01 = EmberHash2(ix, iy + 1);
        float n11 = EmberHash2(ix + 1, iy + 1);

        float nx0 = n00 + (n10 - n00) * u;
        float nx1 = n01 + (n11 - n01) * u;
        return nx0 + (nx1 - nx0) * v;
    }

    static float EmberFbm(float x, float y)
    {
        float sum = 0.54f * EmberNoise2(x, y);
        sum += 0.30f * EmberNoise2(x * 2.07f + 13.4f, y * 2.03f - 7.1f);
        sum += 0.16f * EmberNoise2(x * 4.13f - 5.9f, y * 4.09f + 19.2f);
        return sum;
    }

    static float EmberTypingHeat(double typing)
    {
        if (double.IsNaN(typing) || double.IsInfinity(typing)) return 0f;
        if (typing < -0.05 || typing > 1.35) return 0f;
        double te = typing < 0.0 ? 0.0 : typing;
        if (te <= 0.06) return (float)(0.80 + 0.20 * (te / 0.06));
        return (float)Math.Exp(-(te - 0.06) * 3.15);
    }

    static void EmberFillSubdivided(PointF[] buf, ref int count, PointF a, PointF b, float amp, int level, int seed, float minY, float maxY, float minX, float maxX)
    {
        if (level <= 0 || count >= buf.Length)
        {
            if (count < buf.Length)
            {
                buf[count++] = new PointF(EmberClamp(b.X, minX, maxX), EmberClamp(b.Y, minY, maxY));
            }
            return;
        }
        float jx = (EmberHash2(seed, level * 17 + count) - 0.5f) * amp * 0.68f;
        float jy = (EmberHash2(seed * 3 + 11, level * 29 + count) - 0.5f) * amp;
        var mid = new PointF(
            EmberClamp((a.X + b.X) * 0.5f + jx, minX, maxX),
            EmberClamp((a.Y + b.Y) * 0.5f + jy, minY, maxY));
        EmberFillSubdivided(buf, ref count, a, mid, amp * 0.58f, level - 1, seed + 19, minY, maxY, minX, maxX);
        EmberFillSubdivided(buf, ref count, mid, b, amp * 0.58f, level - 1, seed + 53, minY, maxY, minX, maxX);
    }

    static void EmberDrawTypingForks(Graphics g, int w, double t, double typing, float scale)
    {
        if (double.IsNaN(typing) || double.IsInfinity(typing)) return;
        if (typing < -0.05 || typing > 0.76) return;
        double te = typing < 0.0 ? 0.0 : typing;
        float typingEnv = (float)Math.Exp(-Math.Max(0.0, te - 0.04) * 4.3);
        if (typingEnv <= 0.05f) return;

        float minX = 18f;
        float maxX = Math.Max(minX + 20f, w - 18f);
        float maxRise = -58f;

        // Slower, gently cross-faded burst cadence to avoid strobing
        double slotDur = .24/Fx.Bolt.Speed;
        int tick = (int)Math.Floor(t / slotDur);
        PointF[] trunk = EmberForkBuf;
        PointF[] branch = EmberBranchBuf;

        using (var glowPen = new Pen(Color.Transparent, 1.9f))
        using (var corePen = new Pen(Color.Transparent, 0.72f))
        {
            glowPen.LineJoin = LineJoin.Round;
            glowPen.StartCap = LineCap.Round;
            glowPen.EndCap = LineCap.Round;
            corePen.LineJoin = LineJoin.Round;
            corePen.StartCap = LineCap.Round;
            corePen.EndCap = LineCap.Round;

            for (int k = tick - 1; k <= tick; k++)
            {
                double elapsed = t - k * slotDur;
                if (elapsed < 0.0 || elapsed > 0.30) continue;
                float slotFade = EmberSmooth(0f, 0.045f, (float)elapsed) * (float)Math.Exp(-elapsed * 8.2);
                float alpha = slotFade * typingEnv;
                if (alpha <= 0.06f) continue;

                int seed = k * 409 + 17;
                // Anchor near existing composer arc band, lightly biased toward right half
                float norm = 0.50f + 0.38f * S(k * 1.777) + 0.06f * S(k * 0.29);
                float anchorX = EmberClamp(44f + (w - 88f) * norm, minX + 12f, maxX - 12f);

                int forkCount = 2 + (Math.Abs(k) % 2);
                for (int f = 0; f < forkCount; f++)
                {
                    int fs = seed + f * 97;
                    float rootX = EmberClamp(anchorX + (EmberHash2(fs, 1) - 0.5f) * 92f * scale, minX, maxX);
                    float spread = (EmberHash2(fs, 2) - 0.5f) * 58f * scale;
                    float rise = (20f + 30f * EmberHash2(fs, 3)) * Math.Min(1.08f, scale);
                    var p0 = new PointF(rootX, -1f);
                    var p1 = new PointF(EmberClamp(rootX + spread, minX, maxX), Math.Max(maxRise, -rise));

                    int n = 0;
                    trunk[n++] = p0;
                    EmberFillSubdivided(trunk, ref n, p0, p1, 13f * scale, 3, fs + 7, maxRise, -1f, minX, maxX);
                    if (n < 2) continue;

                    PointF[] tPts = new PointF[n];
                    Array.Copy(trunk, tPts, n);

                    glowPen.Color = C((int)(78*alpha*Fx.Bolt.Glow*Fx.Bolt.Bright),FxRgb(EmberRgbWineDark,Fx.Bolt));
                    glowPen.Width = 2.1f;
                    g.DrawLines(glowPen, tPts);

                    corePen.Color = C((int)(182*alpha*Fx.Bolt.Bright),FxRgb(EmberRgbRubyEdge,Fx.Bolt));
                    corePen.Width = 0.72f;
                    g.DrawLines(corePen, tPts);

                    // Delicate hairline side twig
                    if (n >= 5)
                    {
                        int splitIdx = 2 + (Math.Abs(fs) % Math.Max(1, n - 4));
                        PointF bp0 = tPts[splitIdx];
                        float bDx = (EmberHash2(fs, 5) - 0.5f) * 34f * scale;
                        float bDy = -(9f + 15f * EmberHash2(fs, 6));
                        var bp1 = new PointF(EmberClamp(bp0.X + bDx, minX, maxX), Math.Max(maxRise, bp0.Y + bDy));
                        int bn = 0;
                        branch[bn++] = bp0;
                        EmberFillSubdivided(branch, ref bn, bp0, bp1, 6.5f * scale, 2, fs + 31, maxRise, -1f, minX, maxX);
                        if (bn >= 2)
                        {
                            PointF[] bPts = new PointF[bn];
                            Array.Copy(branch, bPts, bn);
                            glowPen.Color = C((int)(52*alpha*Fx.Bolt.Bright*Fx.Bolt.Glow), FxRgb(EmberRgbWineDark,Fx.Bolt));
                            glowPen.Width = 1.4f;
                            g.DrawLines(glowPen, bPts);

                            corePen.Color = C((int)(142*alpha*Fx.Bolt.Bright), FxRgb(EmberRgbWineBright,Fx.Bolt));
                            corePen.Width = 0.56f;
                            g.DrawLines(corePen, bPts);
                        }
                    }
                }
            }
        }
    }

    static void EmberDrawModelVeins(Graphics g, Scene sc, double t, float activity, float scale)
    {
        if (sc.ModelRect.IsEmpty || sc.EditorRect.IsEmpty || activity <= 0.03f) return;
        Rectangle b = sc.ModelRect;
        if (b.Width < 20 || b.Height < 12) return;

        float x0 = (b.X - sc.EditorRect.X) + 8f * scale;
        float x1 = (b.Right - sc.EditorRect.X) - 8f * scale;
        float y = (b.Bottom - sc.EditorRect.Y) - 1f;
        float span = x1 - x0;
        if (span < 16f) return;

        float tf = (float)t;
        float pulse = 0.72f + 0.28f * EmberNoise2(3.4f, tf * 1.15f);
        float alpha = EmberClamp(activity * pulse, 0f, 1f);

        float glintNorm = 0.16f + 0.68f * EmberNoise2(7.7f, tf * 0.42f);
        float gx = EmberLerp(x0, x1, glintNorm);
        Bloom(g, gx, y, Math.Min(36f * scale, span * 0.34f), 2.1f, EmberRgbWineDark, (int)(74 * alpha));

        PointF[] buf = EmberBranchBuf;
        using (var pen = new Pen(Color.Transparent, 0.7f))
        {
            pen.LineJoin = LineJoin.Round;
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;

            // Hairline creeping electric vein strictly along bottom edge (y - 1.8 .. y + 1.8)
            for (int v = 0; v < 2; v++)
            {
                float segCenter = EmberLerp(x0, x1, 0.25f + 0.50f * EmberNoise2(v * 5.3f + 2.1f, tf * (0.38f + v * 0.14f)));
                float halfLen = Math.Min(span * 0.32f, (20f + 16f * EmberNoise2(v * 13f, tf * 0.55f)) * scale);
                var p0 = new PointF(EmberClamp(segCenter - halfLen, x0, x1), y);
                var p1 = new PointF(EmberClamp(segCenter + halfLen, x0, x1), y);

                int n = 0;
                buf[n++] = p0;
                int seed = (int)Math.Floor(t * 2.8) * 31 + v * 17;
                EmberFillSubdivided(buf, ref n, p0, p1, 3.0f, 2, seed, y - 1.8f, y + 1.8f, x0, x1);
                if (n < 2) continue;

                PointF[] pts = new PointF[n];
                Array.Copy(buf, pts, n);

                pen.Color = C((int)(66 * alpha), EmberRgbWineDark);
                pen.Width = 1.65f;
                g.DrawLines(pen, pts);

                pen.Color = C((int)((v == 0 ? 156 : 118) * alpha), v == 0 ? EmberRgbRubyEdge : EmberRgbWineBright);
                pen.Width = v == 0 ? 0.68f : 0.52f;
                g.DrawLines(pen, pts);
            }
        }
    }

    static void EmberDrawStopAfterglow(Graphics g, Scene sc, double t, float activity, float scale)
    {
        if (sc.StopRect.IsEmpty || sc.EditorRect.IsEmpty || activity <= 0.03f) return;
        Rectangle b = sc.StopRect;
        if (b.Width < 12 || b.Height < 12) return;

        float cx = (b.X - sc.EditorRect.X) + b.Width * 0.5f;
        float cy = (b.Y - sc.EditorRect.Y) + b.Height * 0.5f;
        float radius = Math.Max(b.Width, b.Height) * 0.5f + 3.8f * scale;
        float diam = radius * 2f;
        float rx = cx - radius;
        float ry = cy - radius;

        float headAngle = (float)((-t * 92.0) % 360.0);
        if (headAngle < 0f) headAngle += 360f;
        float pulse = 0.78f + 0.22f * EmberNoise2(11.2f, (float)(t * 1.1));
        float alpha = EmberClamp(activity * pulse, 0f, 1f);

        using (var pen = new Pen(Color.Transparent, 1.0f))
        {
            pen.StartCap = LineCap.Round;
            pen.EndCap = LineCap.Round;

            // Primary dark-red comet tail strictly OUTSIDE the stop button face
            const int trailSegs = 16;
            const float sweepTotal = 148f;
            float segSweep = sweepTotal / trailSegs;
            for (int i = 0; i < trailSegs; i++)
            {
                float frac = i / (float)trailSegs;
                float q = 1f - frac; // 1 near head, 0 at tail
                float ang = headAngle - (i + 1) * segSweep;

                pen.Color = C((int)(62 * alpha * q * q), EmberRgbWineDark);
                pen.Width = 3.2f * scale;
                g.DrawArc(pen, rx, ry, diam, diam, ang, segSweep + 1.2f);

                pen.Color = C((int)(168 * alpha * (float)Math.Pow(q, 1.35)), q > 0.72f ? EmberRgbRubyEdge : EmberRgbWineBright);
                pen.Width = (0.65f + 0.55f * q) * Math.Min(1.2f, scale);
                g.DrawArc(pen, rx, ry, diam, diam, ang, segSweep + 0.8f);
            }

            // Secondary faint trailing opposite arc for balanced afterglow
            float oppHead = headAngle + 185f;
            for (int i = 0; i < 8; i++)
            {
                float q = 1f - (i / 8f);
                float ang = oppHead - (i + 1) * 8.5f;
                pen.Color = C((int)(96 * alpha * q * q), EmberRgbWineMid);
                pen.Width = 0.72f;
                g.DrawArc(pen, rx, ry, diam, diam, ang, 9.4f);
            }
        }

        // Tiny leading ruby ember dot outside the perimeter
        double rad = headAngle * (Math.PI / 180.0);
        float hx = cx + (float)Math.Cos(rad) * radius;
        float hy = cy + (float)Math.Sin(rad) * radius;
        Bloom(g, hx, hy, 5.2f * scale, 5.2f * scale, EmberRgbWineBright, (int)(92 * alpha));
        Bloom(g, hx, hy, 1.8f * scale, 1.8f * scale, EmberRgbSparkHot, (int)(128 * alpha));
    }

    static int PowerLevel(string modelLabel)
    {
        if (string.IsNullOrEmpty(modelLabel)) return 0;
        string n = NormalizePowerLabel(modelLabel);
        if (n.Length == 0) return 0;
        if (HasPowerToken(n, "max") || n.Contains("最高") || n.Contains("最大")) return 5;
        if (HasPowerToken(n, "xhigh") || HasPowerToken(n, "extrahigh") || HasPowerToken(n, "x high") || HasPowerToken(n, "extra high") || n.Contains("极高") || n.Contains("超高")) return 4;
        if (HasPowerToken(n, "high") || n.Contains("高")) return 3;
        if (HasPowerToken(n, "medium") || HasPowerToken(n, "med") || n.Contains("中等") || n.Contains("中档") || HasStandalonePowerChar(n, '中')) return 2;
        if (HasPowerToken(n, "low") || n.Contains("低")) return 1;
        return 0;
    }

    static string NormalizePowerLabel(string s)
    {
        char[] buf = new char[s.Length];
        int len = 0;
        bool prevSpace = true;
        for (int i = 0; i < s.Length; i++)
        {
            char c = s[i];
            if (c == '-' || c == '_' || char.IsWhiteSpace(c))
            {
                if (!prevSpace)
                {
                    buf[len++] = ' ';
                    prevSpace = true;
                }
                continue;
            }
            if (c >= 'A' && c <= 'Z') c = (char)(c + 32);
            buf[len++] = c;
            prevSpace = false;
        }
        if (len > 0 && buf[len - 1] == ' ') len--;
        return new string(buf, 0, len);
    }

    static bool IsAsciiPowerWord(char c)
    {
        return (c >= 'a' && c <= 'z') || (c >= '0' && c <= '9');
    }

    static bool HasPowerToken(string s, string token)
    {
        int idx = 0;
        while (idx <= s.Length - token.Length)
        {
            idx = s.IndexOf(token, idx, System.StringComparison.Ordinal);
            if (idx < 0) return false;
            bool leftOk = idx == 0 || !IsAsciiPowerWord(s[idx - 1]);
            int end = idx + token.Length;
            bool rightOk = end == s.Length || !IsAsciiPowerWord(s[end]);
            if (leftOk && rightOk) return true;
            idx += 1;
        }
        return false;
    }

    static bool HasStandalonePowerChar(string s, char target)
    {
        for (int i = 0; i < s.Length; i++)
        {
            if (s[i] != target) continue;
            bool leftOk = i == 0 || !char.IsLetterOrDigit(s[i - 1]);
            bool rightOk = i + 1 == s.Length || !char.IsLetterOrDigit(s[i + 1]);
            if (leftOk && rightOk) return true;
        }
        return false;
    }

    const int SoftLutN = 1024;
    const int SoftLutMask = 1023;
    const int SoftPadOut = 20;
    const int SoftPadIn = 5;
    const float SoftCornerR = 24f;
    const double SoftIdleSpeed = 1.0 / 9.0;  // ~9s/rev idle (within 8~10s/rev)
    const double SoftWorkSpeed = 1.0 / 1.5;  // ~1.5s/rev busy peak (within 1.3~1.7s/rev)

    // Exposed for parent acceptance verification: units are rev/s and rev.
    static double RimSpeed = SoftIdleSpeed;
    static double RimPhase;

    sealed class SoftStrip
    {
        public Bitmap Bmp;
        public int W;
        public int H;
        public int[] Buf;
        public int[] Dst;
        public ushort[] Phase;
        public byte[] WC;
        public byte[] WM;
        public byte[] WF;
        public int Count;
    }

    static int lutStyle=-1;
    static float cachedRingSize;
    static bool SoftTimeInit;
    static double SoftLastT;
    static byte[] SoftP1Core;
    static byte[] SoftP1Mid;
    static byte[] SoftP1Fog;
    static byte[] SoftP1Wine;
    static byte[] SoftP2;

    static int SoftW;
    static int SoftH;
    static int SoftCxL;
    static int SoftCxR;
    static int SoftCyT;
    static int SoftCyB;
    static int SoftMidW;
    static int SoftMidH;
    static int SoftTopH;
    static int SoftBotH;
    static int SoftLeftW;
    static int SoftRightW;

    static SoftStrip SoftCorners;
    static SoftStrip SoftHoriz;
    static SoftStrip SoftVert;

    static void DrawRimGlow(Graphics g, int w, int h, double t, float activity)
    {
        DrawRimGlow(g, w, h, t, activity, false, 0.0, 0f);
    }

    static void DrawRimGlow(Graphics g, int w, int h, double t, float activity, bool busy, double busyElapsed, float heat)
    {
        if (g == null || w < 10 || h < 10) return;
        var ring=Fx.Ring;
        if(!ring.On)return;
        SoftEnsureLuts();
        SoftEnsureCache(w, h);

        // Continuous frame-by-frame velocity & phase integration (no jump on start/stop/resize).
        if (!SoftTimeInit)
        {
            SoftTimeInit = true;
            SoftLastT = t;
            RimSpeed = SoftIdleSpeed;
        }
        else
        {
            double dt = t - SoftLastT;
            SoftLastT = t;
            if (dt < 0.0) dt = 0.0;
            else if (dt > 0.25) dt = 0.25;

            double targetSpeed = SoftIdleSpeed;
            if (busy)
            {
                double r0 = SoftClamp01(busyElapsed / 7.0);
                double rSm = r0 * r0 * (3.0 - 2.0 * r0);
                double hNorm = SoftClamp01(heat);
                double targetWork = SoftClamp01(0.75 * rSm + 0.25 * (rSm * 0.6 + hNorm * 0.4));
                targetSpeed = SoftIdleSpeed + (SoftWorkSpeed - SoftIdleSpeed) * targetWork;
            }

            if (dt > 0.0)
            {
                double tau = targetSpeed >= RimSpeed ? .96 : 1.33;
                double step = 1.0 - Math.Exp(-dt / tau);
                RimSpeed += (targetSpeed - RimSpeed) * step;
                if (RimSpeed < SoftIdleSpeed) RimSpeed = SoftIdleSpeed;
                else if (RimSpeed > SoftWorkSpeed) RimSpeed = SoftWorkSpeed;
                RimPhase += RimSpeed * dt*ring.Speed;
            }
        }

        float a = activity;
        if (a < 0f) a = 0f;
        else if (a > 1f) a = 1f;

        // Idle clearly visible (~0.62 at 0.27), busy brighter, typing boosts brightness only (not speed).
        float gain = 0.29f + 0.71f * (float)Math.Pow(a, 0.83);
        float breath = 0.96f + 0.04f * (float)Math.Sin(t * 1.7);
        float k = gain * breath*ring.Bright;
        // Double heartbeat; each lobe rides a continuous angular phase.
        if(ring.Style==3)k*=.52f+.48f*(float)Math.Pow(.5+.5*Math.Sin(RimPhase*Math.PI*6),3);

        double u1 = RimPhase - Math.Floor(RimPhase);
        if (u1 < 0.0) u1 += 1.0;
        // Subtle trailing echo tied smoothly to main phase so primary/tail hierarchy stays coherent.
        double u2 = ring.Style==1?(1.62-u1)%1:(u1+.5)%1;

        int sh1 = (int)(u1 * SoftLutN) & SoftLutMask;
        int sh2 = (int)(u2 * SoftLutN) & SoftLutMask;

        int kCore = SoftClampI(256f * k);
        int kMid=SoftClampI(240f*k*ring.Glow);
        int kFog=SoftClampI(255f*k*ring.Glow);
        int kWine=SoftClampI(235f*k*ring.Glow);
        int kSec=SoftClampI((ring.Style==1?215:ring.Style==3?142:0)*k);
        int baseA=SoftClampI((ring.Style==4?96:11)*ring.Bright);

        SoftPrepareFrame(sh1, sh2, kCore, kMid, kFog, kWine, kSec, baseA);
        SoftRenderStrip(SoftCorners);
        SoftRenderStrip(SoftHoriz);
        SoftRenderStrip(SoftVert);

        int cwL = SoftCxL + SoftPadOut;
        int cwR = SoftCxR + SoftPadOut;
        int chT = SoftCyT + SoftPadOut;
        int chB = SoftCyB + SoftPadOut;

        Bitmap cb = SoftCorners.Bmp;
        g.DrawImage(cb, new Rectangle(-SoftPadOut, -SoftPadOut, cwL, chT), new Rectangle(0, 0, cwL, chT), GraphicsUnit.Pixel);
        g.DrawImage(cb, new Rectangle(w - SoftCxR, -SoftPadOut, cwR, chT), new Rectangle(cwL, 0, cwR, chT), GraphicsUnit.Pixel);
        g.DrawImage(cb, new Rectangle(-SoftPadOut, h - SoftCyB, cwL, chB), new Rectangle(0, chT, cwL, chB), GraphicsUnit.Pixel);
        g.DrawImage(cb, new Rectangle(w - SoftCxR, h - SoftCyB, cwR, chB), new Rectangle(cwL, chT, cwR, chB), GraphicsUnit.Pixel);

        if (SoftHoriz != null)
        {
            Bitmap hb = SoftHoriz.Bmp;
            int topY = -SoftPadOut;
            int botY = SoftMidH > 0 ? (h - SoftPadIn) : (h - SoftCyB);
            g.DrawImage(hb, new Rectangle(SoftCxL, topY, SoftMidW, SoftTopH), new Rectangle(0, 0, SoftMidW, SoftTopH), GraphicsUnit.Pixel);
            g.DrawImage(hb, new Rectangle(SoftCxL, botY, SoftMidW, SoftBotH), new Rectangle(0, SoftTopH, SoftMidW, SoftBotH), GraphicsUnit.Pixel);
        }

        if (SoftVert != null)
        {
            Bitmap vb = SoftVert.Bmp;
            int leftX = -SoftPadOut;
            int rightX = SoftMidW > 0 ? (w - SoftPadIn) : (w - SoftCxR);
            g.DrawImage(vb, new Rectangle(leftX, SoftCyT, SoftLeftW, SoftMidH), new Rectangle(0, 0, SoftLeftW, SoftMidH), GraphicsUnit.Pixel);
            g.DrawImage(vb, new Rectangle(rightX, SoftCyT, SoftRightW, SoftMidH), new Rectangle(SoftLeftW, 0, SoftRightW, SoftMidH), GraphicsUnit.Pixel);
        }
    }

    static void SoftEnsureLuts()
    {
        int style=Fx.Ring.Style;
        if(lutStyle==style)return;
        lutStyle=style;
        SoftP1Core = new byte[SoftLutN];
        SoftP1Mid  = new byte[SoftLutN];
        SoftP1Fog  = new byte[SoftLutN];
        SoftP1Wine = new byte[SoftLutN];
        SoftP2     = new byte[SoftLutN];

        // A narrow comet, B opposing arcs, C a widely diffused wash,
        // D a twin beat with a trailing pulse, E three evenly spaced crescents.
        for(int i=0;i<SoftLutN;i++){
            double u=(double)i/SoftLutN;
            double d=u<.5?u:u-1;
            double width=style==0?(d<0?.057:.012):style==1?.052:style==2?.162:style==3?.095:.060;
            if(style==4)d-=Math.Round(3*d)/3;
            double env=Math.Exp(-d*d/(2*width*width));
            double secondary=style==1?Math.Exp(-d*d/.003):Math.Exp(-d*d/.007);
            SoftP1Core[i]=SoftToByte(Math.Pow(env,style==2?1.4:2.2)*(style==2?.48:1));
            SoftP1Mid[i]=SoftToByte(env*(style==0?.55:1));
            SoftP1Fog[i]=SoftToByte(Math.Pow(env,.7)*(style==0?.4:1));
            SoftP1Wine[i]=SoftToByte(env*env);
            SoftP2[i]=SoftToByte(secondary);
        }
    }

    static void SoftEnsureCache(int w, int h)
    {
        if (SoftCorners != null && SoftW == w && SoftH == h && cachedRingSize==Fx.Ring.Size)return;
        cachedRingSize=Fx.Ring.Size;

        SoftDisposeStrip(ref SoftCorners);
        SoftDisposeStrip(ref SoftHoriz);
        SoftDisposeStrip(ref SoftVert);

        SoftW = w;
        SoftH = h;

        float r = Math.Min(SoftCornerR, Math.Min(w, h) * 0.5f);
        int cut = 29;
        SoftCxL = w >= cut * 2 ? cut : (w / 2);
        SoftCxR = w >= cut * 2 ? cut : (w - SoftCxL);
        SoftCyT = h >= cut * 2 ? cut : (h / 2);
        SoftCyB = h >= cut * 2 ? cut : (h - SoftCyT);

        SoftMidW = w >= cut * 2 ? (w - 2 * cut) : 0;
        SoftMidH = h >= cut * 2 ? (h - 2 * cut) : 0;

        int band = SoftPadIn + SoftPadOut;
        int cwL = SoftCxL + SoftPadOut;
        int cwR = SoftCxR + SoftPadOut;
        int chT = SoftCyT + SoftPadOut;
        int chB = SoftCyB + SoftPadOut;

        SoftTopH   = SoftMidH > 0 ? band : chT;
        SoftBotH   = SoftMidH > 0 ? band : chB;
        SoftLeftW  = SoftMidW > 0 ? band : cwL;
        SoftRightW = SoftMidW > 0 ? band : cwR;

        float lw = Math.Max(0f, w - 2f * r);
        float lh = Math.Max(0f, h - 2f * r);
        float la = 0.5f * (float)Math.PI * r;
        float perim = 2f * lw + 2f * lh + 4f * la;
        if (perim < 1f) perim = 1f;

        // Corner atlas (2x2 non-overlapping tiles).
        SoftCorners = SoftCreateStrip(cwL + cwR, chT + chB);
        List<int> cDst = new List<int>(4096);
        List<ushort> cPh = new List<ushort>(4096);
        List<byte> cC = new List<byte>(4096);
        List<byte> cM = new List<byte>(4096);
        List<byte> cF = new List<byte>(4096);
        SoftSampleRect(SoftCorners.W, 0,   0,   -SoftPadOut, -SoftPadOut, cwL, chT, w, h, r, lw, lh, la, perim, cDst, cPh, cC, cM, cF);
        SoftSampleRect(SoftCorners.W, cwL, 0,   w - SoftCxR, -SoftPadOut, cwR, chT, w, h, r, lw, lh, la, perim, cDst, cPh, cC, cM, cF);
        SoftSampleRect(SoftCorners.W, 0,   chT, -SoftPadOut, h - SoftCyB, cwL, chB, w, h, r, lw, lh, la, perim, cDst, cPh, cC, cM, cF);
        SoftSampleRect(SoftCorners.W, cwL, chT, w - SoftCxR, h - SoftCyB, cwR, chB, w, h, r, lw, lh, la, perim, cDst, cPh, cC, cM, cF);
        SoftPackStrip(SoftCorners, cDst, cPh, cC, cM, cF);

        // Horizontal edge strips (Top stacked above Bottom).
        if (SoftMidW > 0)
        {
            SoftHoriz = SoftCreateStrip(SoftMidW, SoftTopH + SoftBotH);
            int cap = SoftMidW * (SoftTopH + SoftBotH);
            List<int> hDst = new List<int>(cap);
            List<ushort> hPh = new List<ushort>(cap);
            List<byte> hC = new List<byte>(cap);
            List<byte> hM = new List<byte>(cap);
            List<byte> hF = new List<byte>(cap);
            int botDstY = SoftMidH > 0 ? (h - SoftPadIn) : (h - SoftCyB);
            SoftSampleRect(SoftHoriz.W, 0, 0,        SoftCxL, -SoftPadOut, SoftMidW, SoftTopH, w, h, r, lw, lh, la, perim, hDst, hPh, hC, hM, hF);
            SoftSampleRect(SoftHoriz.W, 0, SoftTopH, SoftCxL, botDstY,     SoftMidW, SoftBotH, w, h, r, lw, lh, la, perim, hDst, hPh, hC, hM, hF);
            SoftPackStrip(SoftHoriz, hDst, hPh, hC, hM, hF);
        }

        // Vertical edge strips (Left side-by-side with Right).
        if (SoftMidH > 0)
        {
            SoftVert = SoftCreateStrip(SoftLeftW + SoftRightW, SoftMidH);
            int cap = (SoftLeftW + SoftRightW) * SoftMidH;
            List<int> vDst = new List<int>(cap);
            List<ushort> vPh = new List<ushort>(cap);
            List<byte> vC = new List<byte>(cap);
            List<byte> vM = new List<byte>(cap);
            List<byte> vF = new List<byte>(cap);
            int rightDstX = SoftMidW > 0 ? (w - SoftPadIn) : (w - SoftCxR);
            SoftSampleRect(SoftVert.W, 0,         0, -SoftPadOut, SoftCyT, SoftLeftW,  SoftMidH, w, h, r, lw, lh, la, perim, vDst, vPh, vC, vM, vF);
            SoftSampleRect(SoftVert.W, SoftLeftW, 0, rightDstX,   SoftCyT, SoftRightW, SoftMidH, w, h, r, lw, lh, la, perim, vDst, vPh, vC, vM, vF);
            SoftPackStrip(SoftVert, vDst, vPh, vC, vM, vF);
        }
    }

    static SoftStrip SoftCreateStrip(int w, int h)
    {
        SoftStrip s = new SoftStrip();
        s.W = w;
        s.H = h;
        s.Bmp = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        s.Buf = new int[w * h];
        return s;
    }

    static void SoftPackStrip(SoftStrip s, List<int> dst, List<ushort> ph, List<byte> c, List<byte> m, List<byte> f)
    {
        s.Count = dst.Count;
        s.Dst = dst.ToArray();
        s.Phase = ph.ToArray();
        s.WC = c.ToArray();
        s.WM = m.ToArray();
        s.WF = f.ToArray();
    }

    static void SoftDisposeStrip(ref SoftStrip s)
    {
        if (s != null)
        {
            if (s.Bmp != null) s.Bmp.Dispose();
            s = null;
        }
    }

    static void SoftSampleRect(
        int bw, int srcX, int srcY, int dstX, int dstY, int rw, int rh,
        int w, int h, float r, float lw, float lh, float la, float perim,
        List<int> oDst, List<ushort> oPh, List<byte> oC, List<byte> oM, List<byte> oF)
    {
        float hw = w * 0.5f;
        float hh = h * 0.5f;
        float bx = hw - r;
        float by = hh - r;
        const float halfPi = (float)(Math.PI * 0.5);

        for (int ly = 0; ly < rh; ly++)
        {
            float py = dstY + ly + 0.5f;
            float dy = py - hh;
            float ady = dy < 0f ? -dy : dy;
            float qy = ady - by;
            float oy = qy > 0f ? qy : 0f;
            int rowBase = (srcY + ly) * bw + srcX;

            for (int lx = 0; lx < rw; lx++)
            {
                float px = dstX + lx + 0.5f;
                float dx = px - hw;
                float adx = dx < 0f ? -dx : dx;
                float qx = adx - bx;
                float ox = qx > 0f ? qx : 0f;

                float outD = (float)Math.Sqrt(ox * ox + oy * oy);
                float inD = Math.Min(Math.Max(qx, qy), 0f);
                float sd = outD + inD - r;

                // Strictly limit inside reflection to first 5px and fade outside before 20px padding edge.
                if (sd <= -5.0f || sd >= 19.5f) continue;

                float winIn = SoftSmooth(-5.0f, -2.0f, sd);
                float winInFog = SoftSmooth(-4.8f, 0.2f, sd);
                float winOut = 1.0f - SoftSmooth(13.5f, 19.5f, sd);
                float win = winIn * winOut;

                // Gaussian radial profiles: tight ~1.7px dark-red core, rich ~5.3px mid transition, ~16px deep fog.
                double dist=sd/cachedRingSize;
                double cVal=Math.Exp(-.5*dist*dist)*win;
                double mOff = dist - 0.9;
                double mVal = Math.Exp(-0.5 * (mOff / 2.25) * (mOff / 2.25)) * win;
                double fOff = dist - 4.6;
                double fVal = Math.Exp(-0.5 * (fOff / 6.2) * (fOff / 6.2)) * winInFog * winOut;

                byte bc = SoftToByte(cVal);
                byte bm = SoftToByte(mVal);
                byte bf = SoftToByte(fVal);
                if ((bc | bm | bf) == 0) continue;

                // Exact clockwise arc-length perimeter phase.
                float sPos;
                if (qx > 0f && qy > 0f)
                {
                    float ang = (float)Math.Atan2(qy, qx);
                    if (dy < 0f)
                    {
                        if (dx >= 0f) sPos = lw + (halfPi - ang) * r;
                        else sPos = 2f * lw + 3f * la + 2f * lh + ang * r;
                    }
                    else
                    {
                        if (dx >= 0f) sPos = lw + la + lh + ang * r;
                        else sPos = 2f * lw + 2f * la + lh + (halfPi - ang) * r;
                    }
                }
                else if (qy >= qx)
                {
                    if (dy < 0f) sPos = dx + bx;
                    else sPos = lw + 2f * la + lh + (bx - dx);
                }
                else
                {
                    if (dx >= 0f) sPos = lw + la + (dy + by);
                    else sPos = 2f * lw + 3f * la + lh + (by - dy);
                }

                float u = sPos / perim;
                u = u - (float)Math.Floor(u);
                if (u < 0f) u += 1f;
                int ph = ((int)(u * SoftLutN)) & SoftLutMask;

                oDst.Add(rowBase + lx);
                oPh.Add((ushort)ph);
                oC.Add(bc);
                oM.Add(bm);
                oF.Add(bf);
            }
        }
    }

    // Adjacent strip pixels share the same phase. Preserve each fixed-point rounding step.
    struct SoftLevel { public int Fog, Mid, Wine, Core, Gain; }
    [ThreadStatic] static SoftLevel[] softLevels;
    [ThreadStatic] static int[] softTint;
    static void SoftPrepareFrame(int sh1, int sh2, int kCore, int kMid, int kFog, int kWine, int kSec, int baseA)
    {
        if(softLevels==null)softLevels=new SoftLevel[SoftLutN];
        if(softTint==null)softTint=new int[256];
        byte[] p1c = SoftP1Core;
        byte[] p1m = SoftP1Mid;
        byte[] p1f = SoftP1Fog;
        byte[] p1w = SoftP1Wine;
        byte[] p2 = SoftP2;
        var ring=Fx.Ring;
        int tint=FxRgb(0xff0b19,ring);
        int tr=tint>>16,tg=(tint>>8)&255,tb=tint&255;
        int gain=ring.Style==0?169:ring.Style==1?153:ring.Style==2?150:ring.Style==3?172:147;

        bool bolt=Fx.Bolt.On&&Clock.ElapsedMilliseconds-LastArcMs()<480;
        int topEnd=SoftLutN*SoftW/(2*(SoftW+SoftH));
        for(int r=0;r<softTint.Length;r++)
            softTint[r]=((r*tr/255)<<16)|((r*tg/255)<<8)|r*tb/255;
        bool fire=Fx.Fire.On;
        for (int p=0;p<SoftLutN;p++)
        {
            int i1 = (p - sh1) & SoftLutMask;
            int i2 = (p - sh2) & SoftLutMask;

            int s2 = (p2[i2] * kSec) >> 8;

            int amount=gain;
            if(p<topEnd){
                if(fire && p>topEnd*36/100)amount=amount*42/100;
                if(bolt)amount=amount*26/100;
            }
            softLevels[p]=new SoftLevel{
                Fog=((p1f[i1]*kFog)>>8)+((s2*185)>>8),
                Mid=((p1m[i1]*kMid)>>8)+((s2*125)>>8),
                Wine=((p1w[i1]*kWine)>>8)+((s2*130)>>8),
                Core=baseA+((p1c[i1]*kCore)>>8)+((s2*52)>>8), Gain=amount
            };
        }
    }

    static void SoftRenderStrip(SoftStrip s)
    {
        if (s == null || s.Count == 0) return;
        int n=s.Count;
        int[] dst=s.Dst,buf=s.Buf,tint=softTint;
        ushort[] ph=s.Phase;
        byte[] wc=s.WC,wm=s.WM,wf=s.WF;
        var levels=softLevels;
        for(int i=0;i<n;i++){
            int p=ph[i];
            int f=wf[i]*levels[p].Fog>>8;
            int m=wm[i]*levels[p].Mid>>8;
            int w=wm[i]*levels[p].Wine>>8;
            int c=wc[i]*levels[p].Core>>8;

            // Near-black garnet in shadow. The core is constrained even at full power.
            int a=Math.Min(255,(f*124+m*168+w*108+c*206)>>8);
            int raw=(f*22+m*36+w*18+c*68)>>8;
            int r=raw<=45?raw:45+(raw-45)*65/(raw+21);
            r=Math.Min(a,r);
            int amount=levels[p].Gain;
            r=r*amount>>8;a=a*amount>>8;
            buf[dst[i]]=(a<<24)|tint[r];
        }

        BitmapData bd = s.Bmp.LockBits(new Rectangle(0, 0, s.W, s.H), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        Marshal.Copy(buf, 0, bd.Scan0, buf.Length);
        s.Bmp.UnlockBits(bd);
    }

    static double SoftClamp01(double v)
    {
        if (v <= 0.0) return 0.0;
        if (v >= 1.0) return 1.0;
        return v;
    }

    static float SoftSmooth(float e0, float e1, float x)
    {
        float t = (x - e0) / (e1 - e0);
        if (t <= 0f) return 0f;
        if (t >= 1f) return 1f;
        return t * t * (3f - 2f * t);
    }

    static byte SoftToByte(double v)
    {
        int n = (int)(v * 255.0 + 0.5);
        if (n <= 0) return 0;
        if (n >= 255) return 255;
        return (byte)n;
    }

    static int SoftClampI(float v)
    {
        int n = (int)(v + 0.5f);
        if (n < 0) return 0;
        if (n > 256) return 256;
        return n;
    }


    static double fireStamp=-1, firePhase, accountPhase;
    static float fireLevel,fireSpeed;
    static float LevelAt(int e){return e>=1 && e<=5 ? (e-1)*.25f : .33f;}
    static float PowerFire(bool busy, int level, double seconds)
    {
        if (!busy) return 0f;
        double k = LevelAt(level);
        double age = (double.IsNaN(seconds) || seconds < 0.0) ? 0.0 : seconds;
        double run = 1.0 - Math.Exp(-age / 60.0);
        return (float)(0.32 + 0.56 * k + (0.055 + 0.035 * k) * run);
    }

    static float IdleFire(int e)
    {
        return 0.04f + 0.24f * LevelAt(e);
    }

    static float FireRate(bool busy, int effort, float heat)
    {
        float k = LevelAt(effort);
        float h = heat < 0f ? 0f : (heat > 1f ? 1f : heat);
        return busy ? 0.75f + 1.65f * k + 0.25f * h : 0.24f + 0.56f * k;
    }

    static float FireHeight(float power)
    {
        float p = power < 0f ? 0f : (power > 1f ? 1f : power);
        return Math.Min(Math.Min(T - 3f, 93f), 11f + 82f * p);
    }

    static void AdvanceFire(Scene sc,double t) {
        if(t==fireStamp)return;
        float target=sc.Busy ? WorkingHeat(sc,t) : IdleFire(sc.Effort);
        float speed=FireRate(sc.Busy,sc.Effort,target)*Fx.Fire.Speed;
        double dt=t-fireStamp;
        if (fireStamp<0 || dt<0) {firePhase=t;fireLevel=target;fireSpeed=speed;}
        else {
            dt=Math.Min(.25,dt);
            float old=fireSpeed;
            fireSpeed+=(speed-fireSpeed)*(float)(1-Math.Exp(-dt/.18));
            fireLevel+=(target-fireLevel)*(float)(1-Math.Exp(-dt/(target<fireLevel?.24:.13)));
            firePhase+=dt*.5*(old+fireSpeed);
            accountPhase+=dt*FireRate(sc.Busy,sc.Effort,target)*Fx.Account.Speed;
        }
        fireStamp=t;
    }
    static float WorkingHeat(Scene sc,double t)
    {
        return PowerFire(sc.Busy, sc.Effort, Math.Max(0,t-sc.Started));
    }
    static void InkBand(Graphics g, float left, float right, float baseline, float stretch, double t, float e)
    {
        if (e < .015f || right-left<55) return;
        GraphicsState state = g.Save();
        try
        {
            g.TranslateTransform(left,baseline);
            g.ScaleTransform((right-left)/480f,stretch);

            DrawInkFire(g,0,480,t,e,1f,stretch<.99f);
        }
        finally { g.Restore(state); }
    }

    static void EmberComposer(Graphics g, Scene sc, double t, int w, int h, double typing)
    {
        if (g == null || sc == null || w < 60 || h < 20) return;
        EmberEnsureBuffers();

        float scale = sc.DpiScale > 0.5f ? Math.Min(2.0f, sc.DpiScale) : 1.0f;
        float typingHeat = EmberTypingHeat(typing);
        AdvanceFire(sc,t);
        float energy = EmberClamp(fireLevel+typingHeat*.28f*(1f-fireLevel),0f,1f);
        // Let heat build and cool continuously across keystrokes.
        double dt = t - lastFireAt;
        if (lastFireAt>0 && dt >= 0 && dt < 0.5)
        {
            double tau = energy > lastFire ? 0.060 : 0.19;
            energy = lastFire + (energy-lastFire) * (float)(1.0 - Math.Exp(-dt/tau));
        }
        lastFireAt = t;
        lastFire = energy;

        bool hasTypingForks = (!double.IsNaN(typing) && !double.IsInfinity(typing) && typing >= -0.05 && typing <= 0.76);
        float toolActivity = sc.Busy ? Math.Max(0.58f, typingHeat) : typingHeat;
        if (energy <= 0.015f && !hasTypingForks && toolActivity <= 0.03f) return;

        GraphicsState state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;

            // Right-half flame cluster (strictly above top edge so composer text stays untouched)
            if (energy > 0.015f || hasTypingForks)
            {
                GraphicsState topState = g.Save();
                try
                {
                    // Hard safety clip: strictly inside top headroom (top padding .. +1.5), zero bleed into editor interior
                    g.SetClip(new RectangleF(-16f, -T+1f, w+32f, T+.5f), CombineMode.Intersect);

                    if (Fx.Fire.On && energy > 0.015f)
                    {
                        float x1 = w - Math.Max(20f, 22f * scale);
                        float span = Math.Min(685f, w * .62f);
                        InkBand(g,x1-span,x1,0,1f,firePhase,energy);
                    }

                    // Hairline dark-red lightning forks complementing the existing typing arc
                    if (Fx.Bolt.On && hasTypingForks)
                    {
                        EmberDrawTypingForks(g, w, t, typing, scale*Fx.Bolt.Size);
                    }
                }
                finally
                {
                    g.Restore(topState);
                }
            }

            // Bottom composer tools (strictly outside text / button interiors)
            if (toolActivity > 0.03f)
            {
                EmberDrawModelVeins(g, sc, t, toolActivity, scale);
                if (!sc.StopRect.IsEmpty)
                {
                    Rectangle limits = sc.StopRect;
                    limits.Offset(-sc.EditorRect.X, -sc.EditorRect.Y);
                    limits.Inflate(6,6);
                    g.SetClip(limits, CombineMode.Intersect);
                    EmberDrawStopAfterglow(g, sc, t, toolActivity, Math.Min(1.05f,scale));
                }
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    static void EmberHeader(Graphics g, Scene sc, double t, int left, int right, int y)
    {
        if (g == null || sc == null || !sc.Busy) return;
        int span = right - left;
        if (span < 48) return;
        EmberEnsureBuffers();

        float scale = sc.DpiScale > 0.5f ? Math.Min(2.0f, sc.DpiScale) : 1.0f;
        float tf = (float)t;
        const float maxDrop = 9.5f;

        // Short localized moving segment along the session header bottom edge
        float segW = Math.Min(116f, Math.Max(52f, span * 0.22f));
        float pad = segW * 0.5f + 14f;
        float minCx = left + pad;
        float maxCx = right - pad;
        float cx = maxCx > minCx
            ? EmberLerp(minCx, maxCx, EmberClamp(0.15f + 0.70f * EmberFbm(2.3f, tf * 0.24f), 0f, 1f))
            : (left + right) * 0.5f;
        float segL = Math.Max(left + 4f, cx - segW * 0.5f);
        float segR = Math.Min(right - 4f, cx + segW * 0.5f);
        if (segR - segL < 24f) return;

        float pulse = 0.76f + 0.24f * EmberNoise2(9.1f, tf * 0.95f);

        GraphicsState state = g.Save();
        try
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Hard clip: strictly at or below header bottom edge, NEVER above text or >10px downward
            g.SetClip(new RectangleF(left - 2f, y - 1.5f, span + 4f, 11.5f), CombineMode.Intersect);

            // Subtle dark-wine rim underglow
            Bloom(g, cx, y + 0.8f, (segR - segL) * 0.56f, 3.6f, EmberRgbWineDark, (int)(78 * pulse));
            Bloom(g, cx, y + 0.5f, (segR - segL) * 0.26f, 1.8f, EmberRgbWineMid, (int)(88 * pulse));

            // Delicate horizontal-clinging forked dark-red discharge (<= 9px drop, smooth non-strobing envelope)
            const double hSlot = 0.28;
            int hTick = (int)Math.Floor(t / hSlot);
            PointF[] trunk = EmberForkBuf;
            PointF[] branch = EmberBranchBuf;
            using (var glowPen = new Pen(Color.Transparent, 1.5f))
            using (var corePen = new Pen(Color.Transparent, 0.62f))
            {
                glowPen.LineJoin = LineJoin.Round;
                glowPen.StartCap = LineCap.Round;
                glowPen.EndCap = LineCap.Round;
                corePen.LineJoin = LineJoin.Round;
                corePen.StartCap = LineCap.Round;
                corePen.EndCap = LineCap.Round;

                for (int k = hTick - 1; k <= hTick; k++)
                {
                    double elapsed = t - k * hSlot;
                    if (elapsed < 0.0 || elapsed > 0.30) continue;
                    float fade = EmberSmooth(0f, 0.06f, (float)elapsed) * (float)Math.Exp(-elapsed * 7.6);
                    if (fade <= 0.08f) continue;

                    int seed = k * 271 + 83;
                    float xA = EmberLerp(segL, segR, 0.14f + 0.16f * EmberHash2(seed, 1));
                    float xB = EmberLerp(segL, segR, 0.68f + 0.18f * EmberHash2(seed, 2));
                    var p0 = new PointF(xA, y + 0.4f);
                    var p1 = new PointF(xB, y + 0.6f + 1.8f * EmberHash2(seed, 3));

                    int n = 0;
                    trunk[n++] = p0;
                    EmberFillSubdivided(trunk, ref n, p0, p1, 5.8f, 3, seed + 13, y + 0.1f, y + 8.6f, segL, segR);
                    if (n < 2) continue;

                    PointF[] pts = new PointF[n];
                    Array.Copy(trunk, pts, n);

                    glowPen.Color = C((int)(66 * fade * pulse), EmberRgbWineDark);
                    g.DrawLines(glowPen, pts);

                    corePen.Color = C((int)(165 * fade * pulse), EmberRgbRubyEdge);
                    g.DrawLines(corePen, pts);

                    // One tiny downward micro-branch clamped strictly inside y + 9.0f
                    if (n >= 5)
                    {
                        PointF bp0 = pts[n / 2];
                        var bp1 = new PointF(
                            EmberClamp(bp0.X + (EmberHash2(seed, 9) - 0.5f) * 20f * scale, segL, segR),
                            Math.Min(y + 9.0f, bp0.Y + 3.2f + 2.8f * EmberHash2(seed, 10)));
                        int bn = 0;
                        branch[bn++] = bp0;
                        EmberFillSubdivided(branch, ref bn, bp0, bp1, 3.0f, 2, seed + 41, y + 0.1f, y + 9.0f, segL, segR);
                        if (bn >= 2)
                        {
                            PointF[] bPts = new PointF[bn];
                            Array.Copy(branch, bPts, bn);
                            corePen.Color = C((int)(122 * fade * pulse), EmberRgbWineBright);
                            corePen.Width = 0.52f;
                            g.DrawLines(corePen, bPts);
                            corePen.Width = 0.62f;
                        }
                    }
                }
            }

            // 3 tiny falling embers staying strictly above y + 9.5f
            using (var spPen = new Pen(Color.Transparent, 0.75f))
            {
                spPen.StartCap = LineCap.Round;
                spPen.EndCap = LineCap.Round;
                for (int i = 0; i < 3; i++)
                {
                    float speed = 0.42f + 0.22f * EmberHash2(i * 17, 5);
                    float raw = tf * speed + EmberHash2(i * 13, 29);
                    float life = raw - (float)Math.Floor(raw);
                    int cycle = (int)Math.Floor(raw);
                    float a = EmberSmooth(0f, 0.18f, life) * (1f - life) * pulse;
                    if (a <= 0.06f) continue;

                    float px = EmberLerp(segL + 4f, segR - 4f, EmberHash2(i * 7 + cycle * 3, 61));
                    float py = y + 0.8f + Math.Min(maxDrop - 1.2f, life * 7.8f);
                    spPen.Color = C((int)(155 * a), life < 0.35f ? EmberRgbSparkHot : EmberRgbRubyEdge);
                    g.DrawLine(spPen, px, py, px, Math.Max(y + 0.2f, py - 1.4f));
                }
            }
        }
        finally
        {
            g.Restore(state);
        }
    }

    static void DrawComposerTools(Graphics g, Scene sc, double t)
    {
        Rectangle editor = sc.EditorRect;
        if (!sc.ModelRect.IsEmpty)
        {
            var b = sc.ModelRect;
            float x = b.X - editor.X + b.Width / 2f;
            float y = b.Bottom - editor.Y - 1;
            Bloom(g, x, y, b.Width * 0.44f, 2f, sc.Busy ? 0x69050d : 0x35181b, sc.Busy ? (int)(124 + 64 * S(t * 3)) : 75);
        }
    }

    static void RenderComposerInto(LayeredSurface surf, Scene sc, double t)
    {
        int w = sc.EditorRect.Width;
        int h = sc.EditorRect.Height;
        if(animationsPaused){surf.Clear();return;}
        EnsureMetalStatic(surf, w, h);

        Graphics g = surf.Graphics;
        g.ResetClip();
        g.ResetTransform();
        g.SmoothingMode = SmoothingMode.AntiAlias;
        g.TranslateTransform(L, T);

        DrawComposerTools(g, sc, t);
        double sinceInput = t - LastArcMs()/1000.0;
        float busyHeat=WorkingHeat(sc,t);
        float rimPower = Math.Max(sc.Busy ? 0.58f + busyHeat * 0.42f : .27f, EmberTypingHeat(sinceInput));
        double busyElapsed = sc.Busy ? Math.Max(0.0, t - sc.Started) : 0.0;
        DrawRimGlow(g, w, h, t, rimPower, sc.Busy, busyElapsed, sc.Busy ? busyHeat : 0f);

        double typing = t - LastArcMs() / 1000.0;
        EmberComposer(g, sc, t, w, h, typing);
        if (Fx.Bolt.On && typing >= -0.05 && typing < 0.86)
        {
            if (typing < 0) typing = 0;
            float strength = (float)Math.Exp(-Math.Max(0, typing - 0.075) * 5.4);
            double boltRate=6*Fx.Bolt.Speed;
            int tick=(int)(t*boltRate);
            for (int k = tick - 4; k <= tick; k++)
            {
                float elapsed = (float)(t - k / boltRate);
                if (elapsed < 0 || elapsed > typing + 0.22) continue;
                float cx = ArcPos(k, w);
                float span = Math.Min(93*Fx.Bolt.Size, Math.Min(cx - 14, w - cx - 14));
                if (span < 12) continue;
                float fade = (float)Math.Exp(-elapsed * 7) * strength*Fx.Bolt.Bright;
                Bloom(g, cx, -1, span * 1.6f, 21, FxRgb(0x3c0004,Fx.Bolt), (int)(148 * fade * Fx.Bolt.Glow));
                Bloom(g, cx, -2, span, 6, FxRgb(0x64020b,Fx.Bolt), (int)(219 * fade * Fx.Bolt.Glow));
                Bloom(g, cx, -2, 39, 2.5f, FxRgb(0x960c15,Fx.Bolt), (int)(251 * fade * Fx.Bolt.Glow));

                var r = new Random(k * 771);
                if (elapsed < 0.196f)
                {
                    var pts = new List<PointF> { new PointF(cx - span, -2) };
                    SplitUp(r, pts, pts[0], new PointF(cx, -19 - 12 * U(r)), 27, 5);
                    SplitUp(r, pts, pts[pts.Count - 1], new PointF(cx + span, -2), 25, 5);
                    using (var path = new GraphicsPath())
                    {
                        for (int j = 1; j < pts.Count; j++)
                        {
                            var z = pts[j];
                            z.Y = Math.Min(-1, z.Y + S(elapsed * 47 + j) * elapsed * 12);
                            pts[j] = z;
                        }
                        path.AddLines(pts.ToArray());
                        for (int j = 0; j < 7; j++)
                        {
                            var v = pts[r.Next(6, Math.Min(58, pts.Count - 1))];
                            var fork = new List<PointF> { v };
                            SplitUp(r, fork, v, new PointF(v.X + (U(r) - 0.5f) * 64, Math.Max(-59, v.Y - U(r) * 27)), 14, 4);
                            using (var wire = new GraphicsPath())
                            {
                                wire.AddLines(fork.ToArray());
                                Stroke(g, wire, FxRgb(0x58020a,Fx.Bolt), (int)(87 * fade * Fx.Bolt.Glow), 2.6f);
                                Stroke(g, wire, FxRgb(0xac1c20,Fx.Bolt), (int)(194 * fade), 0.83f);
                            }
                        }
                        Stroke(g, path, FxRgb(0x320104,Fx.Bolt), (int)(22 * fade * Fx.Bolt.Glow), 19);
                        Stroke(g, path, FxRgb(0x500209,Fx.Bolt), (int)(51 * fade * Fx.Bolt.Glow), 10);
                        Stroke(g, path, FxRgb(0x70030d,Fx.Bolt), (int)(166 * fade * Fx.Bolt.Glow), 4);
                        Stroke(g, path, FxRgb(0x930916,Fx.Bolt), (int)(250 * fade), 2.2f);
                        Stroke(g, path, FxRgb(0xc52c33,Fx.Bolt), (int)(255 * Math.Sqrt(fade)), 1.15f);
                    }
                    foreach (float x0 in new[] { cx - span, cx + span })
                    {
                        Bloom(g, x0, -2, 29, 10, FxRgb(0x68030d,Fx.Bolt), (int)(220 * fade * Fx.Bolt.Glow));
                        Bloom(g, x0, -2, 12, 3, FxRgb(0x9a0a12,Fx.Bolt), (int)(245 * fade * Fx.Bolt.Glow));
                    }
                }

                var sr = new Random(k * 993);
                for (int j = 0; j < 37; j++)
                {
                    float vx = (U(sr) - 0.5f) * 352;
                    float vy = 50 + U(sr) * 209;
                    float life = 0.17f + U(sr) * 0.44f;
                    float q = elapsed / life;
                    if (q >= 1) continue;
                    float px = cx + (j % 2 == 0 ? span : -span) + vx * elapsed * (1 - 0.41f * elapsed);
                    float py = -2 - vy * elapsed + 310 * elapsed * elapsed;
                    if (py > 0 || px < 1 || px > w) continue;
                    int alpha = (int)(255 * (1 - q) * Math.Min(1, strength * 3));
                    Bloom(g, px, py, 3.4f, 3.4f, FxRgb(0x500108,Fx.Bolt), alpha / 2);
                    using (var pen = new Pen(C(alpha, q < 0.19f ? 0xb51c23 : q < 0.53f ? 0x850711 : 0x61050c), j % 9 == 0 ? 0.98f : 0.54f))
                    {
                        g.DrawLine(pen, px, py, px - vx * 0.011f, py + (vy - 620 * elapsed) * 0.011f);
                    }
                }
            }
        }
        g.Flush();
    }
}
