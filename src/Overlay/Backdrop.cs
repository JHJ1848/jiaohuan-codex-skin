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
            if(r.IsEmpty || r.Height>MaxPaperWidth || r.Width>6)return -1;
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
        public int allowed;
        public int dominant;
        static bool CloseByte(int a,int b){return a-b<=1 && b-a<=1;}
        static bool Same(int a,int b){
            return a==b || (CloseByte(a&255,b&255)&&CloseByte((a>>8)&255,(b>>8)&255)&&CloseByte((a>>16)&255,(b>>16)&255));
        }
        // Compare with the prior composited tone as well on devices whose DWM
        // readback includes the layer itself. Never retain any client pixels.
        static int PigmentOver(int baseRgb,int p){
            int a=(int)((uint)p>>24);
            int inv=255-a;
            int r=(((baseRgb>>16)&255)*inv+((p>>16)&255)*255+127)/255;
            int g=(((baseRgb>>8)&255)*inv+((p>>8)&255)*255+127)/255;
            int b=((baseRgb&255)*inv+(p&255)*255+127)/255;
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
        EclipseField field;
        int[] corePixels,moonPixels;
        int lastFrame=-1,lastDiameter,lastAlpha,lastPalette;
        double lastAngle;
        void PrepareCore(int[] motif,PaperJob job,double degrees,int alpha){
            var eye=job.Config.Eye;
            int size=job.Diameter;
            int frame=job.Moon?57:job.Index;
            if(job.Moon)degrees=0;
            if(lastFrame==frame&&lastAngle==degrees&&lastDiameter==size&&lastPalette==eye.Palette&&lastAlpha==alpha)return;
            if(corePixels==null||corePixels.Length!=size*size)corePixels=new int[size*size];
            if(job.Moon)motif=moonPixels??(moonPixels=LunarDisc());
            lastFrame=frame;lastAngle=degrees;lastDiameter=size;lastPalette=eye.Palette;lastAlpha=alpha;
            double angle=degrees*(Math.PI/180.0),factor=512d/size;
            int dx=(int)Math.Round(Math.Cos(angle)*factor*65536),dy=(int)Math.Round(Math.Sin(angle)*factor*65536);
            int left=(256<<16)-(dx+dy)*(size-1)/2,top=(256<<16)-(dx-dy)*(size-1)/2;
            for(int y=0,i=0;y<size;y++,left+=dy,top+=dx){
                int u=left,v=top;
                for(int x=0;x<size;x++,i++,u+=dx,v-=dy){
                    int pixel=0;
                    if((uint)u<(512u<<16)&&(uint)v<(512u<<16)){
                        pixel=motif[(v>>16)*512+(u>>16)];
                        if(pixel!=0&&eye.Palette!=0)pixel=(pixel&unchecked((int)0xff000000))|FxRgb(pixel,eye);
                    }
                    corePixels[i]=Fade(pixel,alpha);
                }
            }
        }
        static int Fade(int p,int alpha){
            if(p==0)return 0;
            return (((int)((uint)p>>24)*alpha+127)/255<<24)|(((((p>>16)&255)*alpha+127)/255)<<16)|
                (((((p>>8)&255)*alpha+127)/255)<<8)|(((p&255)*alpha+127)/255);
        }
        // Compose into an exclusively owned buffer while the desktop readback is in progress.
        public void Compose(int[] dest,int span,int[] motif,PaperJob job){
            int alpha=(int)Math.Round(26*job.Config.Eye.Bright);
            bool glow=job.Rays;
            PrepareCore(motif,job,job.Angle,alpha);
            if(glow){
                if(field==null)field=new EclipseField();
                field.Prepare(job,span);
            }
            int size=job.Diameter,start=(span-size)/2;
            if(span==size)Array.Copy(corePixels,dest,size*size);
            else{
                // Every core row is overwritten. Clear only the gaps and margins.
                int pos=start*span+start;
                Array.Clear(dest,0,pos);
                for(int y=0;y<size;y++,pos+=span){
                    Array.Copy(corePixels,y*size,dest,pos,size);
                    int next=y==size-1?dest.Length:pos+span;
                    Array.Clear(dest,pos+size,next-pos-size);
                }
            }
            // Keep the crater texture and tracks stationary. Composite the orbits
            // into the new frame before masking text, not into the cached core.
            if(job.Moon)LunarOrbits.Draw(dest,span,size,job.Orbit);
            if(!glow)return;
            field.Composite(dest);
            field.Embers(job,dest,span);
        }
        static bool OwnPixel(int c,int bg,int[] pixels,int i,int alpha){
            if(pixels==null||pixels[i]==0)return false;
            return Same(c,PigmentOver(bg,alpha==255?pixels[i]:Fade(pixels[i],alpha)));
        }
        // DWM can still show the preceding submitted layer. Check both exact
        // pigment predictions, never a broad colour range or an unmasked frame.
        public void Protect(int[] source,int[] dest,int bg,int[] previous,int previousAlpha=255,
                            int[] older=null,int olderAlpha=255){
            allowed=0;dominant=bg;
            if(bg<0){Array.Clear(dest,0,dest.Length);return;}
            int lanes=dest.Length<256*256?1:HaloLanes;
            if(lanes==1)allowed=ProtectRange(source,dest,bg,previous,previousAlpha,older,olderAlpha,0,dest.Length);
            else System.Threading.Tasks.Parallel.For(0,lanes,HaloOptions,lane=>{
                int n=ProtectRange(source,dest,bg,previous,previousAlpha,older,olderAlpha,
                    dest.Length*lane/lanes,dest.Length*(lane+1)/lanes);
                Interlocked.Add(ref allowed,n);
            });
        }
        static int ProtectRange(int[] source,int[] dest,int bg,int[] previous,int previousAlpha,
                                int[] older,int olderAlpha,int start,int end){
            int kept=0;
            for(int i=start;i<end;i++){
                if(dest[i]==0)continue;
                int c=source[i]&0xffffff;
                if(c==bg||OwnPixel(c,bg,previous,i,previousAlpha)||OwnPixel(c,bg,older,i,olderAlpha))kept++;
                else dest[i]=0;
            }
            return kept;
        }
    }
    sealed class PaperJob {
        public IntPtr Host;public Rectangle Area,Margin;public int Index,Diameter;public double Angle,Phase,Orbit,Light,Shock; public bool Rays,Moon;public FxConfig Config;
    }
    sealed class PaperResult {
        public PaperJob Job;public int[] Pixels;public int Coverage,Base,Alpha=255;
        public int[] Match(PaperJob next,int background){
            return Base==background&&Job.Host==next.Host&&Job.Area==next.Area?Pixels:null;
        }
    }
    readonly object paperLock=new object();
    readonly AutoResetEvent paperWake=new AutoResetEvent(false);
    volatile PaperJob paperGoal;
    volatile PaperResult paperReady;
    // At most two displayed frames, one pending and one being written. No desktop
    // captures are retained here, only the skin's own premultiplied pixels.
    sealed class PaperBuffers {
        readonly int[][] buffers=new int[4][];
        int size;
        public int[] Rent(int count,PaperResult pending,PaperResult shown,PaperResult older){
            if(count!=size){Array.Clear(buffers,0,buffers.Length);size=count;}
            for(int i=0;i<buffers.Length;i++){
                var b=buffers[i];
                if(b==null)return buffers[i]=new int[count];
                if((pending==null||pending.Pixels!=b)&&(shown==null||shown.Pixels!=b)&&(older==null||older.Pixels!=b))return b;
            }
            throw new InvalidOperationException("All paper buffers are in use.");
        }
    }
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
    readonly EclipseClock eclipse=new EclipseClock();
    double nextRayAt;
    long rayPresents,orbitPresents,rayWorkerUs;
    readonly Durations haloIntervals=new Durations();
    double lastHaloAt,haloStart,haloHz;
    int haloSamples,haloPending;
    const int WM_HALO_READY=0x8008;
    void MarkHaloFrame(){
        double now=Clock.Elapsed.TotalMilliseconds;
        if(lastHaloAt<=0||now-lastHaloAt>500){
            haloStart=now;haloSamples=0;haloHz=0;
        }else{
            haloIntervals.Add(now-lastHaloAt);
            haloSamples++;
            if(now-haloStart>=1000){
                haloHz=haloSamples*1000.0/(now-haloStart);
                haloStart=now;haloSamples=0;
            }
        }
        lastHaloAt=now;
    }
    string HaloReport(){
        double hz=Clock.Elapsed.TotalMilliseconds-lastHaloAt<500?haloHz:0;
        return " haloHz="+hz.ToString("F1")+" haloLimit="+Fx.Eclipse.Hz+haloIntervals.Report("haloMs",false);
    }
    // 580px maximum core with room for a 2.2R lunar corona.
    const int MaxPaperWidth=1276;
    static Rectangle EclipseBox(Scene sc,Rectangle core,bool moon){
        int x=core.Left+core.Width/2,y=core.Top+core.Width/2;
        int top=Math.Max(sc.ChatPanelRect.Top,Math.Max(sc.HeaderLineY+28,sc.MenuBarLineY+44));
        var panel=Rectangle.Intersect(sc.ClientRect,sc.ChatPanelRect);
        int left=Math.Max(panel.Left,sc.EditorRect.Left),right=Math.Min(panel.Right,sc.EditorRect.Right);
        int room=Math.Min(Math.Min(x-left,right-x),Math.Min(y-Math.Max(panel.Top,top),Math.Min(panel.Bottom,sc.EditorRect.Top-T-8)-y));
        int requested=(core.Width*(moon?110:95)+99)/100;
        int half=Math.Max(core.Width/2,Math.Min(room,Math.Min(MaxPaperWidth/2,requested)));
        var area=new Rectangle(x-half,y-half,2*half,2*half);
        return sc.ClientRect.Contains(area)&&sc.ChatPanelRect.Contains(area)?area:core;
    }
    void PaperWorker(){
        int[] local=null;
        var mask=new PaperMask();
        var buffers=new PaperBuffers();
        using(var canvas=new CanvasTone())
        using(var swatch=new LayeredSurface()){
            while(running){
                if(!paperWake.WaitOne(200))continue;
                if(!running)break;
                var job=paperGoal;
                if(animationsPaused||job==null || irisFrames==null || job.Host!=activeTargetHwnd)continue;
                int width=job.Area.Width;
                if(width<=0||width>MaxPaperWidth)continue;
                bool ok=false,captured=false,copied=false;
                double started=Clock.Elapsed.TotalMilliseconds;
                try {
                    if(!ClearOfOtherWindows(job.Host,job.Area)){
                        // Keep a previously verified background under a covering window.
                        // Never sample the other app or reuse a different layout.
                        paperFault=1;continue;
                    }
                    int edge=canvas.Read(job);
                    swatch.Ensure(width,width);
                    int count=width*width;
                    if(local==null||local.Length!=count)local=new int[count];
                    int[] outp;
                    PaperResult previous,older;
                    int previousAlpha;
                    lock(paperLock){
                        previous=lastPaperPaint;older=previousPaperPaint;previousAlpha=irisPane.PresentedAlpha;
                        outp=buffers.Rent(count,paperReady,previous,older);
                    }
                    var art=job.Moon?null:irisFrames.Frame(job.Index);
                    // One in-flight frame at most. The compute task never touches the captured pixels.
                    System.Threading.Tasks.Task compose=null;
                    if(job.Rays)compose=System.Threading.Tasks.Task.Run(()=>mask.Compose(outp,width,art,job));
                    try{
                        IntPtr dc=GetDC(IntPtr.Zero);
                        if(dc==IntPtr.Zero)continue;
                        try{
                            captured=true;
                            ok=BitBlt(swatch.Hdc,0,0,width,width,dc,job.Area.X,job.Area.Y,0x00cc0020);
                            GdiFlush();
                        }finally{ReleaseDC(IntPtr.Zero,dc);}
                        if(!ok||!ClearOfOtherWindows(job.Host,job.Area)){paperFault=2;continue;}
                        copied=true;
                        Marshal.Copy(swatch.Bits,local,0,count);
                    }finally{if(compose!=null)compose.Wait();}
                    if(compose==null)mask.Compose(outp,width,art,job);
                    // A completed frame may be skipped before presentation. Only compare
                    // the capture with a submitted surface from the same host and bounds.
                    int bg=job.Margin.IsEmpty?mask.FindBackground(local,width):edge;
                    marginConfirmed=edge>=0;paperBase=bg;
                    mask.Protect(local,outp,bg,previous==null?null:previous.Match(job,bg),previousAlpha,
                        older==null?null:older.Match(job,bg),older==null?255:older.Alpha);
                    if(job.Rays||job.Moon)Interlocked.Exchange(ref rayWorkerUs,(long)((Clock.Elapsed.TotalMilliseconds-started)*1000));
                    paperFault=bg>=0?0:3;
                    lock(paperLock){
                        var goal=paperGoal;
                        if(animationsPaused||goal==null||goal.Host!=job.Host||goal.Area!=job.Area||
                           goal.Diameter!=job.Diameter||goal.Moon!=job.Moon||goal.Rays!=job.Rays)continue;
                        paperReady=new PaperResult{Job=job,Pixels=outp,Base=bg,Coverage=mask.allowed==0?0:Math.Max(1,mask.allowed*100/count)};
                    }
                    // A completed frame need not wait another full composer tick.
                    // Queue only a notification; the UI always uses the newest result.
                    if((job.Rays||job.Moon)&&Interlocked.Exchange(ref haloPending,1)==0&&
                       !PostMessage(mainHwnd,WM_HALO_READY,IntPtr.Zero,IntPtr.Zero))Interlocked.Exchange(ref haloPending,0);
                }catch{paperFault=4;paperReady=null;}
                finally{
                    // Wipe even partial captures, but don't clear two already empty buffers on occlusion.
                    if(copied)Array.Clear(local,0,local.Length);
                    if(captured)swatch.Clear();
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
        bool moon=Fx.Eye.Style==1||(Fx.Eye.Style==0&&sc.Persistent);
        eclipse.Step(t,eye,sc.Persistent?0:sc.Effort,Fx,moon);
        bool lit=eclipse.Light>0&&Fx.Halo.On&&Fx.Halo.Bright>0;
        bool animate=lit||moon;
        var core=box;
        if(lit)box=EclipseBox(sc,core,moon);
        if(paperGoal!=null && (paperGoal.Rays!=lit||paperGoal.Moon!=moon))lastPaperDispatch=-1;
        if(changedHost||box!=lastEyeBox&&(!irisPane.Visible||box.Left+box.Width/2!=lastEyeBox.Left+lastEyeBox.Width/2||box.Top+box.Height/2!=lastEyeBox.Top+lastEyeBox.Height/2)){
            irisPane.HideSafe();lastEyeBox=box;lastPaperDispatch=-1;
        }
        // The layer stays attached. A scroll only raises the mask refresh rate.
        bool scrolling=Clock.ElapsedMilliseconds<Interlocked.Read(ref paperScrollUntil);
        if(animate?(lastPaperDispatch<0||Fx.Eclipse.Hz==120||t>=nextRayAt-.0004):t-lastPaperDispatch>=(scrolling?.032:eye.Moving?.024:eye.busy?.17:.30)){
            if(animate){
                double step=1.0/Fx.Eclipse.Hz;
                nextRayAt=(lastPaperDispatch<0||nextRayAt<t-step?t:nextRayAt)+step;
            }
            paperGoal=new PaperJob{Host=eyeHost,Area=box,Diameter=core.Width,Margin=PaperMargin(sc,core),Index=eye.frame,Angle=eye.Rotation,Config=Fx,Moon=moon,Rays=lit,Orbit=eclipse.Orbit,Phase=eclipse.Phase,Light=eclipse.Light,Shock=eclipse.Shock};
            lastPaperDispatch=t;paperWake.Set();
        }
        var img=paperReady;
        if(img==null || (img.Job.Rays&&!lit) || img.Job.Area!=box || img.Job.Host!=eyeHost || img.Coverage==0) {
            if(!changedHost&&irisPane.Visible&&img!=null&&img.Job.Host==eyeHost&&img.Job.Area==lastEyeBox&&
                img.Job.Area!=box&&img.Job.Diameter==core.Width&&paperFault==0&&t-lastPaperDispatch<.25)return;
            if(!changedHost&&irisPane.Visible&&Clock.ElapsedMilliseconds<eyeCarryUntil&&paperFault!=1&&paperFault!=2)return;
            if(irisPane.Visible)irisPane.HideSafe();
            lastPaperPaint=previousPaperPaint=null;
            return;
        }
        // A changed split layout may have invalidated the old mask mid-fade.
        // Prepare the replacement now, but reveal its first frame on the way in.
        if(switchMidpoint!=0&&!irisPane.Visible)return;
        PresentPaper(img);
    }
    void HaloReady(){
        Interlocked.Exchange(ref haloPending,0);
        var img=paperReady;var goal=paperGoal;
        // Only refresh an already verified, stationary layer. All visibility,
        // resize, drag and menu decisions remain with the normal render path.
        if(!running||animationsPaused||waitingForChat||motion!=null||nativeDrag||!irisEnabled||
           !irisPane.Visible||hostCovered||img==null||img.Coverage==0||goal==null||img==lastPaperPaint||
           goal.Host!=activeTargetHwnd||img.Job.Host!=goal.Host||img.Job.Area!=lastEyeBox||
           goal.Area!=lastEyeBox||img.Job.Rays!=goal.Rays||img.Job.Moon!=goal.Moon||
           img.Job.Diameter!=goal.Diameter||live==null||live.LayoutEpoch!=Interlocked.Read(ref layoutEpoch)||
           !HostVisible(goal.Host))return;
        PresentPaper(img);
    }
    void PresentPaper(PaperResult img){
        if(lastPaperPaint==img&&irisPane.Visible)return;
        lock(paperLock){
            if(img!=paperReady)return;
            Rectangle box=img.Job.Area;
            irisPane.Blend=BLEND_PREMUL_255;lastEyeBox=box;
            if(lastPaperPaint!=null)lastPaperPaint.Alpha=irisPane.PresentedAlpha;
            bool submitted=irisPane.Present(box,delegate(Graphics g,LayeredSurface surf){
                Marshal.Copy(img.Pixels,0,surf.Bits,img.Pixels.Length);
            });
            if(!submitted)return;
            if(img.Job.Rays)rayPresents++;
            if(img.Job.Moon)orbitPresents++;
            if(img.Job.Rays||img.Job.Moon)MarkHaloFrame();
            else lastHaloAt=0;
            img.Alpha=irisPane.PresentedAlpha;
            previousPaperPaint=lastPaperPaint;
            lastPaperPaint=img;maskCoverage=img.Coverage;eyeCarryUntil=0;
        }
    }
    volatile PaperResult lastPaperPaint,previousPaperPaint;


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
