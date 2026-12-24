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
    // Only the transcript column receives this layer. Its source alpha is independent of
    // Codex itself and the other effect panes.
    readonly OverlayPane irisPane=new OverlayPane();
    // Only PaperWorker reads the stream or touches decoded pixels. A stable frame costs no I/O.
    sealed class MotifStream:IDisposable {
        readonly FileStream file;
        readonly long[] offsets=new long[57];
        readonly int[] sizes=new int[57],pixels=new int[512*512];
        readonly byte[] encoded;
        int index=-1;
        public MotifStream(){
            file=File.OpenRead(Path.Combine(BaseDir,"reference.bin"));
            try{
                using(var r=new BinaryReader(file,Encoding.UTF8,true)){
                    if(r.ReadInt32()!=0x31535945||r.ReadInt32()!=512||r.ReadInt32()!=57)throw new InvalidDataException();
                    int cap=0;
                    for(int i=0;i<sizes.Length;i++){
                        int n=r.ReadInt32();
                        if(n<=0||n>4000000||n>file.Length-file.Position)throw new InvalidDataException();
                        offsets[i]=file.Position;sizes[i]=n;cap=Math.Max(cap,n);file.Position+=n;
                    }
                    encoded=new byte[cap];
                }
            }catch{file.Dispose();throw;}
        }
        public int[] Frame(int i){
            if(index==i)return pixels;
            int n=sizes[i];file.Position=offsets[i];
            ReadExact(file,encoded,n);
            using(var bytes=new MemoryStream(encoded,0,n,false))
            using(var img=new Bitmap(bytes)){
                if(img.Width!=512||img.Height!=512)throw new InvalidDataException();
                var bits=img.LockBits(new Rectangle(0,0,512,512),ImageLockMode.ReadOnly,PixelFormat.Format32bppPArgb);
                try{
                    if(bits.Stride!=2048)throw new InvalidDataException();
                    Marshal.Copy(bits.Scan0,pixels,0,pixels.Length);
                }finally{img.UnlockBits(bits);}
            }
            index=i;return pixels;
        }
        public void Dispose(){file.Dispose();}
    }
    static volatile MotifStream irisFrames;
    static void LoadIris(){
        try{irisFrames=new MotifStream();uiWake.Set();}
        catch(Exception ex){Debug.WriteLine(ex.Message);}
    }
    sealed class EyeMotion {
        public double stage,angle,since,previous=-1;
        public bool busy;
        double idleSince=-1;
        public int frame;
        public bool Moving {get{return busy?stage<1:stage>0;}}
        public void Step(double t,bool work,bool confirmedIdle) {
            if(previous<0||t<previous){stage=angle=0;previous=t;busy=false;idleSince=-1;}
            double dt=Math.Min(.13,Math.Max(0,t-previous));previous=t;
            if(work){
                idleSince=-1;
                if(!busy){since=t;busy=true;}
            } else if(busy) {
                if(idleSince<0)idleSince=t;
                if(t-idleSince>=(confirmedIdle?.14:.72)){busy=false;since=t;idleSince=-1;}
            }
            stage=busy?Math.Min(1,stage+dt*Fx.Eye.Speed/1.24):Math.Max(0,stage-dt*Fx.Eye.Speed/.57);
            if(busy&&stage>=1)angle=0;
            else if(!busy&&stage<=0)angle=0;
            frame=(int)Math.Round(56*stage);
        }
        public double Rotation {
            get {
                double v=stage*stage*(3-2*stage);
                return 240*v+(busy?angle:angle*v);
            }
        }
    }
    static Rectangle IrisBox(Scene sc) {
        Rectangle r=sc.EditorRect;
        var transcript=sc.ChatPanelRect;
        if(r.IsEmpty||sc.ClientRect.IsEmpty)return Rectangle.Empty;
        int top=Math.Max(transcript.Top,Math.Max(sc.HeaderLineY+28,sc.MenuBarLineY+44));
        int bottom=r.Top-T-8;
        int left=Math.Max(sc.ClientRect.Left,Math.Max(transcript.Left,r.Left));
        int right=Math.Min(sc.ClientRect.Right,Math.Min(transcript.Right,r.Right));
        if(bottom-top<138||right-left<200)return Rectangle.Empty;
        int size=(int)Math.Min(580,Fx.Eye.Size*Math.Min(520,Math.Min((right-left)*.46,(bottom-top)*.60)));
        size=Math.Max(100,size&~1);
        var output=new Rectangle((left+right-size)/2,(top+bottom-size)/2,size,size);
        return sc.ClientRect.Contains(output)?output:Rectangle.Empty;
    }

    // A faint pigment on the uniform chat background. A different base colour
    // (type, syntax highlighting, thumbnails, panels) gets zero source alpha.
    static int Pigment {get{return (int)Math.Round(26*Fx.Eye.Bright);}}
    [DllImport("user32.dll")]static extern IntPtr GetDC(IntPtr h);
    [DllImport("user32.dll")]static extern int ReleaseDC(IntPtr h,IntPtr dc);
    [DllImport("gdi32.dll")]static extern bool BitBlt(IntPtr dest,int x,int y,int w,int h,IntPtr source,int sx,int sy,uint op);
    [DllImport("gdi32.dll")]static extern bool GdiFlush();
    [DllImport("user32.dll")]static extern IntPtr WindowFromPoint(Point p);
    [DllImport("user32.dll")]static extern IntPtr GetAncestor(IntPtr h,uint flags);
    static readonly uint ownPid=(uint)Process.GetCurrentProcess().Id;
    static bool ClearOfOtherWindows(IntPtr host,Rectangle area) {
        if (host!=activeTargetHwnd || !HostVisible(host) || !GetClientScreenRect(host,GetWindowScreenRect(host)).Contains(area))return false;
        for(int i=0;i<3;i++)for(int j=0;j<3;j++) {
            var probe=new Point(area.Left+1+i*(area.Width-3)/2,area.Top+1+j*(area.Height-3)/2);
            IntPtr top=GetAncestor(WindowFromPoint(probe),2);
            if(top!=host){uint pid;GetWindowThreadProcessId(top,out pid); if(pid!=ownPid)return false;}
        }
        // Only sample an unobstructed client rectangle belonging to our tracked Codex window.
        for(IntPtr wh=GetWindow(host,3);wh!=IntPtr.Zero;wh=GetWindow(wh,3)){
            if(!IsWindowVisible(wh)||IsIconic(wh))continue;
            uint id; GetWindowThreadProcessId(wh,out id);
            if(id==ownPid || !GetWindowScreenRect(wh).IntersectsWith(area))continue;
            if(!HostVisible(wh))continue;
            if((GetWindowLong(wh,-20)&32)!=0)continue;
            return false;
        }
        return true;
    }
    // Messages in Dot can cover most or even all of the motif. Read a narrow
    // piece of the chat gutter rather than inferring the canvas from those cards.
    static Rectangle PaperMargin(Scene sc,Rectangle motif) {
        if(motif.IsEmpty || sc.EditorRect.IsEmpty)return Rectangle.Empty;
        Rectangle clip=Rectangle.Intersect(sc.ClientRect,sc.ChatPanelRect);
        int start=Math.Max(clip.Left,sc.SidebarZone.IsEmpty?clip.Left:sc.SidebarZone.Right);
        int gap=sc.EditorRect.Left-start;
        if(clip.IsEmpty || gap<6 || motif.Height<40)return Rectangle.Empty;
        int w=Math.Min(6,gap-4);
        int x=sc.EditorRect.Left-Math.Min(gap-2,Math.Max(w+2,22));
        var r=new Rectangle(x,motif.Top,w,motif.Height);
        return clip.Contains(r)&&r.Right<=sc.EditorRect.Left-2&&!r.IntersectsWith(motif)?r:Rectangle.Empty;
    }
    sealed class CanvasTone : IDisposable {
        readonly LayeredSurface margin=new LayeredSurface();
        readonly Dictionary<int,int> bins=new Dictionary<int,int>();
        int[] strip;
        IntPtr host;
        Rectangle band;
        long due;
        int tone=-1;
        public void Dispose(){margin.Dispose();}
        // Require agreement along the edge. Bright text, badges, separators
        // and colour accents cannot win simply by being inside the eye.
        public int Measure(int[] pixels,int count) {
            int best=-1,votes=0;
            bins.Clear();
            for(int i=0;i<count;i++){
                int c=pixels[i]&0xffffff;
                if((c&255)>62||((c>>8)&255)>62||(c>>16)>62)continue;
                int n;bins.TryGetValue(c,out n);bins[c]=++n;
                if(n>votes){best=c;votes=n;}
            }
            bins.Clear();
            return votes>=Math.Max(8,count*3/5)?best:-1;
        }
        public int Read(PaperJob job) {
            var r=job.Margin;
            long now=Clock.ElapsedMilliseconds;
            if(r.IsEmpty || r.Height>636 || r.Width>6)return -1;
            if(host!=job.Host || band!=r) {
                host=job.Host;band=r;tone=-1;due=0;
            }
            if(now<due)return tone;
            due=now+450;
            if(!ClearOfOtherWindows(host,r))return tone;
            int n=r.Width*r.Height;
            if(strip==null || strip.Length!=n)strip=new int[n];
            margin.Ensure(r.Width,r.Height);
            try{
                IntPtr dc=GetDC(IntPtr.Zero);
                if(dc==IntPtr.Zero)return tone;
                bool ok;
                try{
                    ok=BitBlt(margin.Hdc,0,0,r.Width,r.Height,dc,r.Left,r.Top,0x00cc0020);
                    GdiFlush();
                }finally{ReleaseDC(IntPtr.Zero,dc);}
                if(!ok||!ClearOfOtherWindows(host,r))return tone;
                Marshal.Copy(margin.Bits,strip,0,n);
                int next=Measure(strip,n);
                if(next>=0){tone=next;due=now+1500;}
                return tone;
            }finally{Array.Clear(strip,0,n);margin.Clear();}
        }
    }


    sealed class PaperMask {
        readonly Dictionary<int,int> hist=new Dictionary<int,int>();
        int[] oldPigment;
        public int allowed;
        public int dominant;
        public void Reset(){oldPigment=null;}
        static bool CloseByte(int a,int b){return a-b<=1 && b-a<=1;}
        static bool Same(int a,int b){
            return a==b || (CloseByte(a&255,b&255)&&CloseByte((a>>8)&255,(b>>8)&255)&&CloseByte((a>>16)&255,(b>>16)&255));
        }
        // Compare with the prior composited tone as well on devices whose DWM
        // readback includes the layer itself. Never retain any client pixels.
        static int PigmentOver(int baseRgb,int p){
            int a=(int)((uint)p>>24);
            int inv=255-(a*Pigment+127)/255;
            int r=(((baseRgb>>16)&255)*inv+((p>>16)&255)*Pigment+127)/255;
            int g=(((baseRgb>>8)&255)*inv+((p>>8)&255)*Pigment+127)/255;
            int b=((baseRgb&255)*inv+(p&255)*Pigment+127)/255;
            return (r<<16)|(g<<8)|b;
        }
        public int FindBackground(int[] source,int span) {
            hist.Clear(); int which=-1,most=0,asked=0;
            int radius=span*48/100;
            for(int y=2;y<span-2;y+=5){
                int dy=y-span/2;
                for(int x=2;x<span-2;x+=5){
                    int dx=x-span/2;
                    if(dx*dx+dy*dy<radius*radius)continue;
                    asked++;
                    int c=source[y*span+x]&0xffffff;
                    if ((c&255)>51 || ((c>>8)&255)>51 || (c>>16)>51)continue;
                    int k;
                    hist.TryGetValue(c,out k);hist[c]=++k;
                    if(k>most){most=k;which=c;}
                }
            }
            hist.Clear();
            return most>=Math.Max(8,asked/6)?which:-1;
        }
        // A shared radial map is evaluated only for a fully open, working eye.
        static byte[] rays;
        static byte[] RayMap(){
            if(rays!=null)return rays;
            var map=new byte[512*512];
            for(int y=0;y<512;y++)for(int x=0;x<512;x++){
                double dx=x-255.5,dy=y-255.5,r=Math.Sqrt(dx*dx+dy*dy)/256;
                double a=Math.Atan2(dy,dx);
                double spokes=.58+.23*Math.Sin(17*a+r*2)+.13*Math.Sin(43*a-r*3)+.06*Math.Sin(81*a);
                map[y*512+x]=(byte)(Math.Min(1,Math.Max(0,1-Math.Abs(r-.63)*2.8))*spokes*255);
            }
            return rays=map;
        }
        public void Paint(int[] source,int[] dest,int span,int[] motif,double degrees,int bg,PaperJob job){
            bool glow=job.Rays;
            var halo=job.Config.Halo;
            var eye=job.Config.Eye;
            var map=glow?RayMap():null;
            int light=glow?(int)((.72+.28*Math.Sin(job.Phase))*halo.Bright*86):0;
            int tint=FxRgb(0xff0710,halo);
            int gain=glow?(int)(65536/halo.Size):0;
            allowed=0;dominant=bg;
            if(bg<0){Array.Clear(dest,0,dest.Length);Reset();return;}
            if(oldPigment==null||oldPigment.Length!=dest.Length)oldPigment=new int[dest.Length];
            double angle=degrees*(Math.PI/180.0);
            double factor=512d/span;
            int dx=(int)Math.Round(Math.Cos(angle)*factor*65536);
            int dy=(int)Math.Round(Math.Sin(angle)*factor*65536);
            int left=(256<<16)-(dx+dy)*(span-1)/2;
            int top=(256<<16)-(dx-dy)*(span-1)/2;
            for(int y=0,index=0;y<span;y++,left+=dy,top+=dx){
                int u=left,v=top;
                for(int x=0;x<span;x++,index++,u+=dx,v-=dy){
                    int c=source[index]&0xffffff;
                    int prev=oldPigment[index]; int pixel=0;
                    if((uint)u<(512u<<16) && (uint)v<(512u<<16) &&
                       (c==bg || (prev!=0 && Same(c,PigmentOver(bg,prev))))){
                        pixel=motif[(v>>16)*512+(u>>16)];
                        if(pixel!=0 && eye.Palette!=0)pixel=(pixel&unchecked((int)0xff000000))|FxRgb(pixel,eye);
                        if(glow){
                            int mx=256+((((u>>16)-256)*gain)>>16),my=256+((((v>>16)-256)*gain)>>16);
                            if((uint)mx<512&&(uint)my<512){
                                int add=map[my*512+mx]*light>>8;
                                if(add>0){
                                    int a=Math.Max(add,(int)((uint)pixel>>24));
                                    int red=Math.Min(a,((pixel>>16)&255)+((tint>>16)*add>>8));
                                    int green=Math.Min(a,((pixel>>8)&255)+(((tint>>8)&255)*add>>8));
                                    int blue=Math.Min(a,(pixel&255)+((tint&255)*add>>8));
                                    pixel=(a<<24)|(red<<16)|(green<<8)|blue;
                                }
                            }
                        }
                        if(pixel!=0)allowed++;
                    }
                    oldPigment[index]=pixel;dest[index]=pixel;
                }
            }
        }
    }
    sealed class PaperJob {
        public IntPtr Host;public Rectangle Area,Margin;public int Index;public double Angle,Phase; public bool Rays;public FxConfig Config;
    }
    sealed class PaperResult {
        public PaperJob Job;public int[] Pixels;public int Coverage;
    }
    readonly object paperLock=new object();
    readonly AutoResetEvent paperWake=new AutoResetEvent(false);
    volatile PaperJob paperGoal;
    volatile PaperResult paperReady;
    int[] sparePaper;
    bool irisEnabled=Skin.LocalArt;
    int maskCoverage;
    int paperFault;
    int paperBase=-1;
    bool marginConfirmed;
    Rectangle lastEyeBox;
    double lastPaperDispatch=-1;
    int lastTrayLevel=-1;bool lastTrayWork;
    void UpdateTrayState(Scene sc){
        if(tray==null || (lastTrayLevel==sc.Effort && lastTrayWork==sc.Busy))return;
        lastTrayWork=sc.Busy;lastTrayLevel=sc.Effort;
        string[] names={"未识别","低","中","高","极高","Max"};
        tray.Text=Skin.Name + " · "+(sc.Busy?"执行中":"空闲")+" · 推理档位 "+names[Math.Max(0,Math.Min(5,sc.Effort))];
    }

    IntPtr eyeHost;
    readonly EyeMotion eye=new EyeMotion();
    void PaperWorker(){
        int[] local=null;
        var mask=new PaperMask();
        Rectangle last=Rectangle.Empty;
        using(var canvas=new CanvasTone())
        using(var swatch=new LayeredSurface()){
            while(running){
                if(!paperWake.WaitOne(200))continue;
                if(!running)break;
                var job=paperGoal;
                if(job==null || irisFrames==null || job.Host!=activeTargetHwnd){mask.Reset();continue;}
                int width=job.Area.Width;
                if(width<=0||width>636)continue;
                bool ok=false;
                try {
                    if(!ClearOfOtherWindows(job.Host,job.Area)){
                        // Keep a previously verified background under a covering window.
                        // Never sample the other app or reuse a different layout.
                        paperFault=1;mask.Reset();continue;
                    }
                    if(last!=job.Area){mask.Reset();last=job.Area;}
                    int edge=canvas.Read(job);
                    swatch.Ensure(width,width);
                    int count=width*width;
                    if(local==null||local.Length!=count)local=new int[count];
                    IntPtr dc=GetDC(IntPtr.Zero);
                    if(dc==IntPtr.Zero)continue;
                    try{
                        ok=BitBlt(swatch.Hdc,0,0,width,width,dc,job.Area.X,job.Area.Y,0x00cc0020);
                        GdiFlush();
                    }finally{ReleaseDC(IntPtr.Zero,dc);}
                    if(!ok||!ClearOfOtherWindows(job.Host,job.Area)){paperFault=2;mask.Reset();continue;}
                    Marshal.Copy(swatch.Bits,local,0,count);
                    // If a real margin exists but is obscured, do not guess
                    // from bubble pixels. Only use the centre fallback in a
                    // genuinely edgeless view.
                    int bg=!job.Margin.IsEmpty?edge:mask.FindBackground(local,width);
                    if(bg!=paperBase)mask.Reset();
                    marginConfirmed=edge>=0;paperBase=bg;
                    int[] outp;
                    lock(paperLock){outp=sparePaper;sparePaper=null;}
                    if(outp==null||outp.Length!=count)outp=new int[count];
                    mask.Paint(local,outp,width,irisFrames.Frame(job.Index),job.Angle,bg,job);
                    paperFault=bg>=0?0:3;
                    lock(paperLock){
                        var old=paperReady;
                        if(old!=null)sparePaper=old.Pixels;
                        paperReady=new PaperResult{Job=job,Pixels=outp,Coverage=mask.allowed*100/count};
                    }
                }catch{paperFault=4;paperReady=null;mask.Reset();}
                finally{
                    if(local!=null)Array.Clear(local,0,local.Length);
                    swatch.Clear();
                }
            }
        }
        if(irisFrames!=null)irisFrames.Dispose();
    }
    void UpdateEye(Scene sc,double t) {
        if(!irisEnabled||irisFrames==null){paperGoal=null;irisPane.HideSafe();return;}
        Rectangle box=IrisBox(sc);
        if(box.IsEmpty){paperGoal=null;irisPane.HideSafe();return;}
        bool changedHost=eyeHost!=activeTargetHwnd;
        eyeHost=activeTargetHwnd;
        eye.Step(t,sc.Busy,sc.Idle&&!sc.Busy);
        bool lit=sc.Busy&&eye.frame==56&&Fx.Halo.On&&Fx.Halo.Bright>0;
        if(paperGoal!=null && paperGoal.Rays!=lit)lastPaperDispatch=-1;
        if(changedHost||box!=lastEyeBox){
            irisPane.HideSafe();lastEyeBox=box;lastPaperDispatch=-1;
        }
        // The layer stays attached. A scroll only raises the mask refresh rate.
        bool scrolling=Clock.ElapsedMilliseconds<Interlocked.Read(ref paperScrollUntil);
        if(t-lastPaperDispatch>=(scrolling?.032:eye.Moving?.024:lit?.08:eye.busy?.17:.30)){
            paperGoal=new PaperJob{Host=eyeHost,Area=box,Margin=PaperMargin(sc,box),Index=eye.frame,Angle=eye.Rotation,Config=Fx,Rays=lit,Phase=lit?t*Fx.Halo.Speed*1.55:0};
            lastPaperDispatch=t;paperWake.Set();
        }
        var img=paperReady;
        if(img==null || (img.Job.Rays&&!lit) || img.Job.Area!=box || img.Job.Host!=eyeHost || img.Coverage==0) {
            if(!changedHost&&irisPane.Visible&&Clock.ElapsedMilliseconds<eyeCarryUntil&&paperFault!=1&&paperFault!=2)return;
            if(irisPane.Visible)irisPane.HideSafe();
            lastPaperPaint=null;
            return;
        }
        if(lastPaperPaint==img&&irisPane.Visible)return;
        lock(paperLock){
            if(img!=paperReady)return;
            irisPane.Blend=0x01000000|(Pigment<<16);
            irisPane.Present(box,delegate(Graphics g,LayeredSurface surf){
                Marshal.Copy(img.Pixels,0,surf.Bits,img.Pixels.Length);
            });
            lastPaperPaint=img;maskCoverage=img.Coverage;eyeCarryUntil=0;
        }
    }
    PaperResult lastPaperPaint;


    readonly OverlayPane dustPane=new OverlayPane();
    int dustTick=-1;
    Rectangle lastDustEditor,lastDustBounds;
    static float DustProgress(double idleSeconds)
    {
        return (float)Math.Min(1,Math.Max(0,(idleSeconds-60)/540));
    }
    void UpdateDust(Scene sc, double t)
    {
        Rectangle edit=sc.EditorRect;
        double seconds=t-Interlocked.Read(ref lastUseMs)/1000.0;
        int tick=(int)Math.Ceiling(DustProgress(seconds)*90);
        if (tick<=0)
        {
            if (dustPane.Visible) dustPane.HideSafe();
            dustTick=0;
            return;
        }
        int y=Math.Max(sc.ClientRect.Top,Math.Max(sc.HeaderLineY+4,sc.ChatPanelRect.Top));
        Rectangle bounds=Rectangle.FromLTRB(edit.Left,y,edit.Right,edit.Bottom);
        if (bounds.Width<64||bounds.Height<64||!sc.ClientRect.Contains(bounds))
        {
            dustPane.HideSafe();return;
        }
        if (dustPane.Visible&&lastDustEditor==edit&&lastDustBounds==bounds&&dustTick==tick)return;
        lastDustEditor=edit;
        lastDustBounds=bounds;
        dustTick=tick;
        dustPane.Present(bounds, delegate(Graphics g,LayeredSurface surf)
        {
            surf.Clear();
            float amount=tick/90f;
            int transcriptH=edit.Top-y-8;
            if (transcriptH>64) DrawIdleDust(g,bounds.Width,transcriptH,amount*.67f,false);
            g.TranslateTransform(0,edit.Top-y);
            DrawIdleDust(g,edit.Width,edit.Height,amount,true);
        });
    }
    readonly OverlayPane sidePane = new OverlayPane();
    readonly OverlayPane sideFirePane = new OverlayPane();
    double lastSideFire=-1;
    static void DrawSideFire(Graphics g, Rectangle band, double t)
    {
        g.SetClip(band);
        float width=Math.Min(412,band.Width*.82f);
        float power=fireStamp>=0?fireLevel:IdleFire(2);
        float a=Math.Min(.98f,.06f+power*.56f);
        double phase=fireStamp>=0?accountPhase:t;
        InkBand(g,band.Right-width-13,band.Right-13,band.Bottom,.906f*Fx.Account.Size,phase*.88+.52,a);
        g.ResetClip();
    }
}
