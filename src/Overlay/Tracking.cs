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
    // ===================== Event-Driven Background Watch Thread =====================
    void WatchLoop()
    {
        Rectangle lastLoggedEditor = Rectangle.Empty;
        long lastSideScanMs = 0;
        IntPtr priorWindow=IntPtr.Zero;
        Scene priorVisible=null;

        while (running)
        {
            int waitMs = 1800;
            try
            {
                IntPtr front=GetForegroundWindow();
                IntPtr fg=IsTargetCodexWindow(front)?front:FindVisibleHost();
                if(fg==IntPtr.Zero || !HostVisible(fg)){
                    targetInForeground=false;
                    if(priorWindow!=IntPtr.Zero&&!IsWindow(priorWindow)){priorWindow=IntPtr.Zero;priorVisible=null;}
                    if(activeTargetHwnd!=IntPtr.Zero&&!IsWindow(activeTargetHwnd)){ClearUiaCache();activeTargetHwnd=IntPtr.Zero;}
                    lock(gate){sharedTarget=IntPtr.Zero;sharedStampMs=Clock.ElapsedMilliseconds;}
                    scanWake.WaitOne(480);continue;
                }

                if (activeTargetHwnd != fg || (cachedUiaHwnd!=IntPtr.Zero && cachedUiaHwnd!=fg))
                {
                    ClearUiaCache();
                    activeTargetHwnd = fg;
                    cachedLayout = new LayoutSnapshot(Rectangle.Empty, GetWindowScreenRect(fg));
                }
                targetInForeground = (fg==front);

                if (isMoveSizing)
                {
                    scanWake.WaitOne(24);
                    continue;
                }

                long nowMs = Clock.ElapsedMilliseconds;
                long startSide = Interlocked.Read(ref sideEpoch);
                long startLayout = Interlocked.Read(ref layoutEpoch);
                Scene prev;
                SidebarSnapshot prevSide;
                lock (gate)
                {
                    prev = sharedScene;
                    prevSide = sharedSidebar;
                }

                // Never block WatchLoop during sidebar scroll (composer & top chrome must never drop offline!)
                bool scrollActive = IsSidebarScrollTrackingActive();
                bool fresh=Interlocked.Exchange(ref refreshAfterScroll,0)!=0;
                bool needSidebarRescan = prevSide==null || prevSide.LayoutEpoch!=startLayout ||
                    (fresh && !scrollActive) || !scrollActive && (
                    prevSide == null
                    || !prevSide.Valid
                    || prevSide.LayoutEpoch != startLayout
                    || cachedSidebarContainer == null
                    || prevSide.WinRect!=GetWindowScreenRect(fg) || nowMs - lastSideScanMs > 1050);

                Scene snap = Scan(fg, prev, startSide, startLayout, needSidebarRescan);

                if (isMoveSizing || snap == null || activeTargetHwnd!=fg)
                {
                    // Layout changed mid-scan -> discard and re-evaluate soon
                    scanWake.WaitOne(50);
                    continue;
                }

                if (!snap.EditorRect.IsEmpty) {
                    // Preserve elapsed time for the same running thread when focus returns.
                    if (priorWindow==fg && priorVisible!=null && priorVisible.Busy && snap.Busy
                        && snap.Title.Length>0 && priorVisible.Title==snap.Title) {
                        snap.Started=priorVisible.Started;
                        if (snap.Effort==0) snap.Effort=priorVisible.Effort;
                    }
                    priorVisible=snap;
                    priorWindow=fg;
                }
                if (needSidebarRescan && snap.SidebarValid)
                {
                    lastSideScanMs = Clock.ElapsedMilliseconds;
                }

                cachedLayout = new LayoutSnapshot(snap.SidebarZone, snap.WinRect);

                lock (gate)
                {
                    sharedScene = snap;
                    sharedTarget = fg;
                    sharedStampMs = Clock.ElapsedMilliseconds;
                }
                uiWake.Set();

                if (!snap.EditorRect.IsEmpty && snap.EditorRect != lastLoggedEditor)
                {
                    try { File.WriteAllText(LogPath, "Composer " + snap.EditorRect); } catch { }
                    lastLoggedEditor = snap.EditorRect;
                }

                // Adaptive idle backoff: swift while busy or waiting for container, energy-saving when idle
                if (cachedSidebarContainer == null && !snap.SidebarZone.IsEmpty) waitMs = 180;
                else if(snap.EditorRect.IsEmpty)waitMs=62;
                else if(Clock.ElapsedMilliseconds<Interlocked.Read(ref inputPulseUntil))waitMs=140;
                else if(snap.Busy) waitMs=268;
                else waitMs=484;
            }
            catch
            {
                waitMs = 600;
            }

            scanWake.WaitOne(waitMs);
        }
    }

    // ===================== Dedicated Lightweight Sidebar Scroll/Inertia Tracker (260 Hz target while scrolling, parked while idle) =====================
    int sideTickPending;
    long lastTrackMicros, sampleMicros, samples;
    double lastProbeAt, sampleStart;
    // The Chromium compositor scrolls before its accessibility bridge publishes
    // new row rectangles. Use the thumb as an independent displacement signal.
    // The only sampled pixels are a few columns of the native scroll gutter.
    sealed class RailBasis {
        public IntPtr Host;
        public Rectangle Area;
        public double View,Span;
        public int Offset;
        public long Epoch;
    }
    static volatile RailBasis basis;
    static long barGood,barChanged,barLost,barLastAt,barSampleUs;
    static int lastBarY=-1,barLive;
    static int ReadThumb(int[] stripe,int width,int height,double view,out int top){
        int start=0,run=0,longest=0;top=-1;
        if(view<=0||view>=99.99||height<64)return -1;
        int votes=Math.Max(1,(width+1)/2);
        for(int y=0,i=0;y<height;y++){
            int count=0;
            for(int x=0;x<width;x++){
                int c=stripe[i++];
                int b=c&255,g=(c>>8)&255,r=(c>>16)&255;
                if(g>=110 && Math.Abs(r-g)<42 && Math.Abs(b-g)<42) count++;
            }
            if(count>=votes){
                if(run==0)start=y;
                if(++run>longest){longest=run;top=start;}
            }else run=0;
        }
        double nominal=height*view*.01;
        if(longest<Math.Max(22,nominal*.86) || longest>Math.Max(38,nominal*1.035))return -1;
        double range=height*(100.0/view-1.0);
        double center=top+.5*longest-.5*height;
        int offset=(int)Math.Round(range*.5+center*height/longest);
        return Math.Max(0,Math.Min((int)Math.Round(range),offset));
    }
    static RailBasis PrepareBasis(AutomationElement el,Rectangle clip,long epoch) {
        if(el==null || clip.IsEmpty)return null;
        try{
            var p=el.GetCurrentPattern(ScrollPattern.Pattern) as ScrollPattern;
            if(p==null)return null;
            double view=p.Current.VerticalViewSize,percent=p.Current.VerticalScrollPercent;
            if(!(view>0&&view<99.99&&percent>=0&&percent<=100))return null;
            double range=clip.Height*(100.0/view-1.0);
            return new RailBasis{Host=activeTargetHwnd,Area=clip,View=view,Span=range,Epoch=epoch,
                Offset=(int)Math.Round(range*percent/100.0)};
        }catch{return null;}
    }
    // Lifetime tied to the tracking thread. No labels, titles or captures are retained.
    sealed class Gutter : IDisposable {
        readonly LayeredSurface swatch=new LayeredSurface();
        int[] strip;
        public void Dispose(){swatch.Dispose();}
        public int Sample(RailBasis b){
            if(b==null || b.Host==IntPtr.Zero || b.Host!=activeTargetHwnd || !targetInForeground ||
               b.Epoch!=Interlocked.Read(ref layoutEpoch) || GetForegroundWindow()!=b.Host)return -1;
            var r=b.Area;
            int h=r.Height;
            if(h<=64||h>8192||r.Width<90)return -1;
            float dpi=sideEngine.DpiScale;
            int w=5,x=r.Right-(int)Math.Round(5.4*dpi)-2;
            Rectangle sliver=new Rectangle(x,r.Top,w,h);
            if(!ClearOfOtherWindows(b.Host,sliver))return -1;
            swatch.Ensure(w,h);
            if(strip==null||strip.Length!=w*h)strip=new int[w*h];
            try {
                IntPtr dc=GetDC(IntPtr.Zero);if(dc==IntPtr.Zero)return -1;
                bool ok;
                try{ ok=BitBlt(swatch.Hdc,0,0,w,h,dc,x,r.Top,0x00cc0020);GdiFlush(); }
                finally{ReleaseDC(IntPtr.Zero,dc);}
                if(!ok||b.Host!=GetForegroundWindow()||activeTargetHwnd!=b.Host)return -1;
                Marshal.Copy(swatch.Bits,strip,0,strip.Length);
                int y;int at=ReadThumb(strip,w,h,b.View,out y);
                if(at>=0)Interlocked.Exchange(ref lastBarY,y);
                return at;
            } finally {
                Array.Clear(strip,0,strip.Length);swatch.Clear();
            }
        }
    }
    static bool SlideTo(RailBasis b,int position,long epoch,out SidebarSnapshot snap,out bool moved){
        snap=null;moved=false;
        if(b==null||position<0||b!=basis||b.Epoch!=epoch||sideEngine.LayoutEpoch!=epoch||
           b.Area!=sideEngine.ViewportClip)return false;
        Interlocked.Increment(ref barGood);
        long now=Clock.ElapsedMilliseconds;
        Interlocked.Exchange(ref barLastAt,now);
        int dy=b.Offset-position;
        if(dy==0)return true;
        b.Offset=position;sideEngine.ToggleShift+=dy;
        foreach(var item in sideEngine.ThreadRows)if(item.Alive)item.LiveBox.Offset(0,dy);
        foreach(var item in sideEngine.FolderRows)if(item.Alive&&!item.IsSticky)item.LiveBox.Offset(0,dy);
        foreach(var item in sideEngine.NavItems)item.LiveBox.Offset(0,dy);
        moved=true;
        Interlocked.Increment(ref barChanged);
        snap=sideEngine.BuildSnapshot(Interlocked.Increment(ref sideTrackVersion),now);
        snap.Nav.Clear();
        foreach(var row in snap.Rows)if(!row.Folder)snap.Nav.Add(row.Box);
        return true;
    }


    // A single Chromium scroll moves normal passage rows as one unit. Read one
    // representative element, update the entire set as one snapshot, and use a
    // second one periodically to guard against insertions and recycling.
    static TrackedSidebarItem NearestAnchor(List<TrackedSidebarItem> rows,Rectangle viewport){
        TrackedSidebarItem best=null; int distance=int.MaxValue;
        int y=viewport.Top+viewport.Height/2;
        foreach(var r in rows){
            if(!r.Alive || r.Handle==null || r.LiveBox.IsEmpty || r.IsSticky)continue;
            int q=Math.Abs(r.LiveBox.Top-y);
            if(q<distance){best=r;distance=q;}
        }
        return best;
    }
    long nextRebind; int fastSerial,restingProbe;
    static void ShiftRows(List<TrackedSidebarItem> rows, int dx,int dy,Rectangle clip){
        foreach(var row in rows){
            if(!row.Alive)continue;
            if(row.Folder && (row.IsSticky||Math.Abs(row.LiveBox.Top-clip.Top)<Math.Abs(dy)+4)){
                var actual=ReadBox(row.Handle as AutomationElement);
                if(!actual.IsEmpty){row.LiveBox=actual;row.IsSticky=actual.Top>=clip.Top-1&&actual.Top<=clip.Top+2;}
                continue;
            }
            row.LiveBox.Offset(dx,dy);
        }
    }
    bool DirectStep(long epoch,out SidebarSnapshot result,out bool moved){
        result=null;moved=false;
        var area=sideEngine.ViewportClip;
        if(sideEngine.LayoutEpoch!=epoch||area.IsEmpty)return false;
        var rows=sideEngine.ThreadRows;
        var anchor=NearestAnchor(rows,area)??NearestAnchor(sideEngine.FolderRows,area);
        if(anchor==null)return false;
        var read=ReadBox(anchor.Handle as AutomationElement);
        if(read.IsEmpty||read.Height<12||read.Height>150||read.Width<50){
            anchor.Alive=false;return false;
        }
        int dx=read.Left-anchor.LiveBox.Left,dy=read.Top-anchor.LiveBox.Top;
        if(Math.Abs(read.Width-anchor.LiveBox.Width)>5 || Math.Abs(dx)>8){
            if(Clock.ElapsedMilliseconds>nextRebind){
                nextRebind=Clock.ElapsedMilliseconds+50;
                Interlocked.Exchange(ref refreshAfterScroll,1);scanWake.Set();
            }
            return false;
        }
        long now=Clock.ElapsedMilliseconds;
        if(dx!=0||dy!=0){
            if(basis!=null&&basis.Epoch==epoch)
                basis.Offset=Math.Max(0,Math.Min((int)Math.Round(basis.Span),basis.Offset-dy));
            sideEngine.ToggleShift+=dy;
            ShiftRows(rows,dx,dy,area);
            ShiftRows(sideEngine.FolderRows,dx,dy,area);
            anchor.LiveBox=read;
            moved=true;
            sideEngine.CumulativeScrollAbs+=Math.Abs(dy);
        }
        if(!moved && ++fastSerial%5==0 && rows.Count>1){
            var other=rows[(restingProbe++ & 0x7fffffff)%rows.Count];
            if(other!=anchor&&other.Alive&&area.IntersectsWith(other.LiveBox)){
                var actual=ReadBox(other.Handle as AutomationElement);
                if((actual.IsEmpty||Math.Abs(actual.Top-other.LiveBox.Top)>4) && now>nextRebind){
                    nextRebind=now+125;Interlocked.Exchange(ref refreshAfterScroll,1);scanWake.Set();
                }
            }
        }
        if(moved || sharedSidebar==null) {
            result=sideEngine.BuildSnapshot(Interlocked.Increment(ref sideTrackVersion),now);
            result.Nav.Clear();
            foreach(var r in result.Rows)if(!r.Folder)result.Nav.Add(r.Box);
        }
        return true;
    }
    void QueueSidePaint(){
        if(Interlocked.Exchange(ref sideTickPending,1)!=0)return;
        if(!PostMessage(mainHwnd,WM_SIDE_READY,IntPtr.Zero,IntPtr.Zero))Interlocked.Exchange(ref sideTickPending,0);
    }
    const int WM_SIDE_READY=0x8007;
    long sidePaintDelayUs;
    void ApplySideNow() {
        Interlocked.Exchange(ref sideTickPending,0);
        if(motion!=null)return;
        Scene cur;SidebarSnapshot snap;IntPtr target;
        lock(gate){cur=sharedScene;snap=sharedSidebar;target=sharedTarget;}
        if(!running||target==IntPtr.Zero||target!=GetForegroundWindow()||cur==null||snap==null||cur.EditorRect.IsEmpty||snap.Version==lastSideVersion)return;
        PaintRows(cur,snap,Clock.Elapsed.TotalSeconds,true);
        Interlocked.Exchange(ref sidePaintDelayUs,Math.Max(0,Clock.ElapsedMilliseconds-snap.StampMs)*1000);
    }
    void SideTrackLoop(){
        bool active=false;
        double deadline=0;long nextRest=0,nextFoldScan=0;
        using(var gutter=new Gutter())
        using(var timer=new TickWait())
        while(running){
            try{
                long now=Clock.ElapsedMilliseconds;
                if(!targetInForeground || isMoveSizing || activeTargetHwnd==IntPtr.Zero || cachedSidebarContainer==null){
                    active=false;deadline=0;lastProbeAt=0;sideTrackWake.WaitOne(120);continue;
                }
                long gateTime=Interlocked.Read(ref foldReadyAt);
                if(gateTime>0 && now<gateTime){
                    active=false;deadline=0;lastProbeAt=0;
                    sideTrackWake.WaitOne((int)Math.Min(100,gateTime-now));continue;
                }
                if(gateTime>0 && now>=nextFoldScan){
                    nextFoldScan=now+150;Interlocked.Exchange(ref refreshAfterScroll,1);scanWake.Set();
                }
                bool hot=IsSidebarScrollTrackingActive();
                if(Interlocked.Exchange(ref sideRefreshRequested,0)!=0 || (active&&!hot)){
                    Interlocked.Exchange(ref refreshAfterScroll,1);scanWake.Set();
                }
                active=hot;
                if(!hot && now<nextRest){sideTrackWake.WaitOne((int)Math.Min(50,nextRest-now));continue;}
                double tick=Clock.Elapsed.TotalMilliseconds;
                bool moved=false,success=true;SidebarSnapshot snap=null;
                var basisAtStart=basis;
                int pixel=-1;
                if(hot && basisAtStart!=null) {
                    pixel=gutter.Sample(basisAtStart);
                    Interlocked.Exchange(ref barSampleUs,(long)((Clock.Elapsed.TotalMilliseconds-tick)*1000));
                    if(pixel<0)Interlocked.Increment(ref barLost);
                }
                if(Monitor.TryEnter(sideUiaLock)){
                    try{
                        long epoch=Interlocked.Read(ref layoutEpoch);
                        bool used=SlideTo(basisAtStart,pixel,epoch,out snap,out moved);
                        Interlocked.Exchange(ref barLive,used?1:0);
                        if(!used && (!hot || Interlocked.Read(ref barGood)==0 || now-Interlocked.Read(ref barLastAt)>235))
                            success=DirectStep(epoch,out snap,out moved);
                    }
                    finally{Monitor.Exit(sideUiaLock);}
                    if(snap!=null){PublishSidebarSnapshot(snap);QueueSidePaint();}
                    if(!success && now>=nextRebind){nextRebind=now+(hot?95:740);Interlocked.Exchange(ref refreshAfterScroll,1);scanWake.Set();}
                }
                // A resting UIA correction is not a new wheel event. Starting
                // optical tracking from that correction causes a feedback loop.
                if(moved && hot){ExtendSidebarScrollWindow(250);active=true;}
                if(!hot){deadline=0;lastProbeAt=0;nextRest=now+35;continue;}
                if(lastProbeAt==0){sampleStart=tick;samples=0;}
                lastProbeAt=tick;
                if(++samples>=24){Interlocked.Exchange(ref lastTrackMicros,(long)((tick-sampleStart)*1000/(samples-1)));sampleStart=tick;samples=1;}
                Interlocked.Exchange(ref sampleMicros,(long)((Clock.Elapsed.TotalMilliseconds-tick)*1000));
                deadline=deadline<tick-SideTrackIntervalMs?tick+SideTrackIntervalMs:deadline+SideTrackIntervalMs;
                timer.Until(deadline-Clock.Elapsed.TotalMilliseconds);
            }catch{deadline=0;sideTrackWake.WaitOne(24);}
        }
    }
}
