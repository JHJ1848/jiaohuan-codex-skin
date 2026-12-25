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
    int refreshComposer;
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
                hostCovered=!targetInForeground && FullyCovered(fg);
                if(hostCovered){
                    scanWake.WaitOne(250);
                    continue;
                }

                if (isMoveSizing)
                {
                    scanWake.WaitOne(24);
                    continue;
                }

                if(Interlocked.Exchange(ref refreshComposer,0)!=0){
                    cachedComposer=null;position=null;threadPane=null;effortButton=null;
                    cachedHeaderElement=cachedHeaderParent=null;
                    lastLoggedEditor=Rectangle.Empty;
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
                bool fresh=!scrollActive && Interlocked.Exchange(ref refreshAfterScroll,0)!=0;
                bool repair=Interlocked.Read(ref repairRail)!=0;
                bool needSidebarRescan = repair||prevSide==null || prevSide.LayoutEpoch!=startLayout ||
                    (fresh && !scrollActive) || !scrollActive && (
                    prevSide == null
                    || !prevSide.Valid
                    || prevSide.LayoutEpoch != startLayout
                    || cachedSidebarContainer == null
                    || prevSide.WinRect!=GetWindowScreenRect(fg) || nowMs - lastSideScanMs > (targetInForeground?1050:2600));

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
                        if (snap.Effort==0&&!snap.Persistent) snap.Effort=priorVisible.Effort;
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
                if((repair||fresh)&&snap.SidebarValid)QueueSidePaint();
                uiWake.Set();

                if (!snap.EditorRect.IsEmpty && snap.EditorRect != lastLoggedEditor)
                {
                    try { File.WriteAllText(LogPath, "Composer " + snap.EditorRect); } catch { }
                    lastLoggedEditor = snap.EditorRect;
                }

                // Adaptive idle backoff: swift while busy or waiting for container, energy-saving when idle
                if(snap.PanelOnly)waitMs=targetInForeground?120:450;
                else if(snap.EditorRect.IsEmpty)waitMs=priorVisible!=null&&targetInForeground?32:120;
                else if (cachedSidebarContainer == null && !snap.SidebarZone.IsEmpty) waitMs = 180;
                else if(Clock.ElapsedMilliseconds<Interlocked.Read(ref inputPulseUntil))waitMs=140;
                else if(!targetInForeground)waitMs=snap.Busy?550:820;
                else if(snap.Busy) waitMs=268;
                else waitMs=484;
            }
            catch
            {
                Interlocked.Exchange(ref refreshComposer,1);
                waitMs = 600;
            }

            scanWake.WaitOne(waitMs);
        }
    }

    // ===================== Dedicated Lightweight Sidebar Scroll/Inertia Tracker (independent sampling cadence) =====================
    int sideTickPending;
    long lastTrackMicros, sampleMicros, samples;
    double lastProbeAt, sampleStart;
    // Read the browser's viewport and scroll percentage from one UIA snapshot.
    // The thumb length changes when more history loads, even within a gesture.
    sealed class RailBasis {
        public IntPtr Host;
        public AutomationElement Container;
        public Rectangle Area,Track;
        public double Span;
        public int Offset;
        public long Epoch;
    }
    static volatile RailBasis basis;
    static long barGood,barChanged,barLost,barSampleUs,rangeChanges,backgroundMoves;
    static long pixelSamples,pixelFallbacks;
    static int barLive;
    [ThreadStatic] static CacheRequest railMetrics;
    struct ScrollPosition {
        public Rectangle Track;
        public int Offset;
        public double Span;
        public static bool FromPercent(int height,double view,double percent,out ScrollPosition result){
            result=new ScrollPosition();
            if(height<1||!(view>0&&view<=100)||!(percent>=0&&percent<=100))return false;
            double span=height*(100.0/view-1);
            if(span>Int32.MaxValue/2)return false;
            result.Span=span;
            result.Offset=(int)Math.Round(span*percent*.01);
            return true;
        }
    }
    static bool ReadPosition(AutomationElement container,out ScrollPosition position){
        position=new ScrollPosition();
        if(container==null)return false;
        try{
            if(railMetrics==null){
                var cache=new CacheRequest{TreeScope=TreeScope.Element};
                cache.Add(ScrollPattern.VerticalViewSizeProperty);
                cache.Add(ScrollPattern.VerticalScrollPercentProperty);
                cache.Add(AutomationElement.BoundingRectangleProperty);
                railMetrics=cache;
            }
            var sample=container.GetUpdatedCache(railMetrics);
            var view=sample.GetCachedPropertyValue(ScrollPattern.VerticalViewSizeProperty,true);
            var percent=sample.GetCachedPropertyValue(ScrollPattern.VerticalScrollPercentProperty,true);
            var track=Box(sample.Cached.BoundingRectangle);
            if(!(view is double && percent is double &&
                ScrollPosition.FromPercent(track.Height,(double)view,(double)percent,out position)))return false;
            position.Track=track;return true;
        }catch(ElementNotAvailableException){return false;}
        catch(InvalidOperationException){return false;}
        catch(COMException){return false;}
    }
    static RailBasis PrepareBasis(AutomationElement el,Rectangle clip,long epoch) {
        ScrollPosition pos;
        if(clip.IsEmpty||!ReadPosition(el,out pos))return null;
        return new RailBasis{Host=activeTargetHwnd,Container=el,Area=clip,Track=pos.Track,Span=pos.Span,Epoch=epoch,Offset=pos.Offset};
    }
    static bool TrackableRail(IntPtr host){
        return !animationsPaused&&host!=IntPtr.Zero&&host==activeTargetHwnd&&!isMoveSizing&&
            (targetInForeground||!hostCovered)&&HostVisible(host);
    }
    static int ReadThumb(int[] stripe,int width,int height,double range){
        int start=0,run=0,longest=0,top=-1;
        if(range<=0||height<64)return -1;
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
        double nominal=height*(double)height/(height+range);
        // History expansion changes thumb length. Reacquire the range via UIA before mapping it.
        if(longest<22 || Math.Abs(longest-nominal)>Math.Max(5,nominal*.035))return -1;
        // Rounded thumb ends can gain/lose pixels as the highlight changes.
        // Scale by the measured scroll range, never by that fluctuating length.
        double center=top+.5*longest-.5*height;
        int offset=(int)Math.Round(range*.5+center*height/nominal);
        return Math.Max(0,Math.Min((int)Math.Round(range),offset));
    }
    // Lifetime tied to the tracking thread. No labels, titles or captures are retained.
    sealed class Gutter : IDisposable {
        readonly LayeredSurface swatch=new LayeredSurface();
        int[] strip;
        public void Dispose(){swatch.Dispose();}
        static bool Exposed(IntPtr host,Rectangle r){
            for(int y=r.Top+1;y<r.Bottom;y+=Math.Max(1,r.Height/8))
                if(GetAncestor(WindowFromPoint(new Point(r.Left+2,y)),2)!=host)return false;
            return true;
        }
        public int Sample(RailBasis b){
            if(b==null || b.Host==IntPtr.Zero || b.Host!=activeTargetHwnd || b.Span<=0 ||
               b.Epoch!=Interlocked.Read(ref layoutEpoch))return -1;
            var r=b.Track;
            if(r.Width<90 || Rectangle.Intersect(b.Area,r).Height<r.Height-8)return -1;
            int h=r.Height;
            if(h<=64||h>8192)return -1;
            float dpi=sideEngine.DpiScale;
            int w=5,x=r.Right-(int)Math.Round(5.4*dpi)-2;
            Rectangle sliver=new Rectangle(x,r.Top,w,h);
            if(!ClearOfOtherWindows(b.Host,sliver) || !Exposed(b.Host,sliver))return -1;
            swatch.Ensure(w,h);
            if(strip==null||strip.Length!=w*h)strip=new int[w*h];
            try {
                IntPtr dc=GetDC(IntPtr.Zero);if(dc==IntPtr.Zero)return -1;
                bool ok;
                try{ ok=BitBlt(swatch.Hdc,0,0,w,h,dc,x,r.Top,0x00cc0020);GdiFlush(); }
                finally{ReleaseDC(IntPtr.Zero,dc);}
                if(!ok||activeTargetHwnd!=b.Host||!Exposed(b.Host,sliver))return -1;
                Marshal.Copy(swatch.Bits,strip,0,strip.Length);
                return ReadThumb(strip,w,h,b.Span);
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

        int dy=b.Offset-position;
        if(dy==0)return true;
        b.Offset=position;sideEngine.ToggleShift+=dy;
        foreach(var item in sideEngine.ThreadRows)if(item.Alive)item.LiveBox.Offset(0,dy);
        foreach(var item in sideEngine.FolderRows)if(item.Alive&&!item.IsSticky)item.LiveBox.Offset(0,dy);
        foreach(var item in sideEngine.NavItems)item.LiveBox.Offset(0,dy);
        moved=true;
        Interlocked.Increment(ref barChanged);
        if(!targetInForeground)Interlocked.Increment(ref backgroundMoves);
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
            if(!r.Alive || r.Handle==null || r.LiveBox.IsEmpty || r.IsSticky||
               r.LiveBox.Top<viewport.Top||r.LiveBox.Bottom>viewport.Bottom)continue;
            int q=Math.Abs(r.LiveBox.Top-y);
            if(q<distance){best=r;distance=q;}
        }
        return best;
    }
    long nextRebind; int fastSerial,restingProbe;
    static long repairRail;
    static void RebindRail(){
        if(Interlocked.Exchange(ref repairRail,1)==0)scanWake.Set();
    }
    static bool ConsistentShift(Rectangle first,Rectangle read,Rectangle second,Rectangle check){
        if(first.IsEmpty||second.IsEmpty||read.IsEmpty||check.IsEmpty)return false;
        return Math.Abs(first.Height-read.Height)<=3 && Math.Abs(second.Height-check.Height)<=3 &&
            Math.Abs(first.Width-read.Width)<=5 && Math.Abs(second.Width-check.Width)<=5 &&
            Math.Abs((read.X-first.X)-(check.X-second.X))<=3 &&
            Math.Abs((read.Y-first.Y)-(check.Y-second.Y))<=3;
    }
    static TrackedSidebarItem Witness(List<TrackedSidebarItem> rows,TrackedSidebarItem anchor,Rectangle area){
        TrackedSidebarItem best=null;int distance=-1;
        foreach(var row in rows){
            if(row==anchor||!row.Alive||row.IsSticky||row.Handle==null||
                row.LiveBox.Top<area.Top||row.LiveBox.Bottom>area.Bottom)continue;
            int d=Math.Abs(row.LiveBox.Top-anchor.LiveBox.Top);
            if(d>distance){best=row;distance=d;}
        }
        return best;
    }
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
    bool DirectStep(long epoch,bool hasPosition,out SidebarSnapshot result,out bool moved){
        result=null;moved=false;
        var area=sideEngine.ViewportClip;
        if(sideEngine.LayoutEpoch!=epoch||area.IsEmpty)return false;
        var rows=sideEngine.ThreadRows;
        var anchor=NearestAnchor(rows,area);
        if(anchor==null){
            if(!IsSidebarScrollTrackingActive())return true;
            return rows.Count==0;
        }
        var read=ReadBox(anchor.Handle as AutomationElement);
        if(read.IsEmpty||read.Height<12||read.Height>150||read.Width<50){
            anchor.Alive=false;RebindRail();return false;
        }
        int dx=read.Left-anchor.LiveBox.Left,dy=read.Top-anchor.LiveBox.Top;
        // Fractional DPI can round the row and the scroll pattern in opposite
        // directions. Only filter the idle cross-check, never real scroll deltas.
        if(hasPosition&&dx==0&&Math.Abs(dy)==1)dy=0;
        if(Math.Abs(read.Width-anchor.LiveBox.Width)>5 || Math.Abs(read.Height-anchor.LiveBox.Height)>3 || Math.Abs(dx)>8){
            RebindRail();
            return false;
        }
        long now=Clock.ElapsedMilliseconds;
        if(dx!=0||dy!=0){
            var witness=Witness(rows,anchor,area);
            if(witness!=null){
                var check=ReadBox(witness.Handle as AutomationElement);
                if(!ConsistentShift(anchor.LiveBox,read,witness.LiveBox,check)){
                    RebindRail();return false;
                }
            }else if(Math.Abs(dy)>Math.Max(6,anchor.LiveBox.Height/2)){
                // A recycled or sticky row may move while the rest of the list stays put.
                RebindRail();return false;
            }
            // An idle layout adjustment does not change a measured scroll offset.
            // Applying it to both would reverse the correction on the next sample.
            if(!hasPosition&&basis!=null&&basis.Epoch==epoch)
                basis.Offset=Math.Max(0,Math.Min((int)Math.Round(basis.Span),basis.Offset-dy));
            sideEngine.ToggleShift+=dy;
            ShiftRows(rows,dx,dy,area);
            ShiftRows(sideEngine.FolderRows,dx,dy,area);
            foreach(var nav in sideEngine.NavItems)nav.LiveBox.Offset(dx,dy);
            anchor.LiveBox=read;
            moved=true;
            sideEngine.CumulativeScrollAbs+=Math.Abs(dy);
        }
        if(!moved && ++fastSerial%5==0 && rows.Count>1){
            var other=rows[(restingProbe++ & 0x7fffffff)%rows.Count];
            if(other!=anchor&&other.Alive&&area.IntersectsWith(other.LiveBox)){
                var actual=ReadBox(other.Handle as AutomationElement);
                if((actual.IsEmpty||Math.Abs(actual.Top-other.LiveBox.Top)>4) && now>nextRebind){
                    nextRebind=now+125;RebindRail();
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
    // A native correction is not a new gesture. Once the thumb fades or is
    // occluded, stay on native coordinates until the gesture ends.
    struct ThumbGesture {
        bool tracking,nativeOnly;
        public bool ShouldSample(bool hot){
            if(!hot)tracking=nativeOnly=false;
            return hot&&!nativeOnly;
        }
        public void Record(bool found){
            if(found)tracking=true;
            else if(tracking)nativeOnly=true;
        }
    }
    long sidePaintDelayUs;
    void ApplySideNow() {
        Interlocked.Exchange(ref sideTickPending,0);
        if(motion!=null)return;
        Scene cur;SidebarSnapshot snap;IntPtr target;
        lock(gate){cur=sharedScene;snap=sharedSidebar;target=sharedTarget;}
        if(!running||!TrackableRail(target)||cur==null||snap==null||(cur.EditorRect.IsEmpty&&!cur.PanelOnly)||snap.Version==lastSideVersion)return;
        PaintRows(cur,snap,Clock.Elapsed.TotalSeconds,true);
        long lag=Math.Max(0,Clock.ElapsedMilliseconds-snap.StampMs);
        sidePresents.Add(lag);
        Interlocked.Exchange(ref sidePaintDelayUs,lag*1000);
    }
    void SideTrackLoop(){
        bool active=false;
        double deadline=0;long nextFoldScan=0;
        int previousRate=0;
        var thumb=new ThumbGesture();
        long verifyAt=0;
        using(var gutter=new Gutter())
        using(var timer=new TickWait())
        while(running){
            try{
                long now=Clock.ElapsedMilliseconds;
                if(!TrackableRail(activeTargetHwnd)||cachedSidebarContainer==null){
                    thumb=new ThumbGesture();
                    active=false;deadline=0;lastProbeAt=0;sideTrackWake.WaitOne(120);continue;
                }
                long gateTime=Interlocked.Read(ref foldReadyAt);
                if(gateTime>0 && now<gateTime){
                    thumb=new ThumbGesture();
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
                var config=Fx;
                int rate=config.RailHz;
                if(!hot&&!config.FixedRail){
                    bool warm=config.KeepRailWarm||cachedLayout.SidebarZone.Contains(Cursor.Position);
                    rate=warm?Math.Min(rate,120):15;
                }
                if(previousRate!=rate){previousRate=rate;deadline=0;lastProbeAt=0;}
                double interval=1000.0/rate;
                double tick=Clock.Elapsed.TotalMilliseconds;
                bool moved=false,success=true;SidebarSnapshot snap=null;
                var rail=basis;
                ScrollPosition pos=new ScrollPosition();
                bool valid=rail!=null&&rail.Host==activeTargetHwnd&&rail.Container==cachedSidebarContainer;
                // During motion follow the visible thumb. At rest use native metrics to remove rounding drift.
                int pixel=-1;
                if(thumb.ShouldSample(hot&&!animationsPaused)&&valid){
                    try{pixel=gutter.Sample(rail);}catch(System.Runtime.InteropServices.ExternalException){}
                    thumb.Record(pixel>=0);
                    if(pixel>=0)Interlocked.Increment(ref pixelSamples);
                    else Interlocked.Increment(ref pixelFallbacks);
                }
                bool acquired=valid&&(pixel>=0||ReadPosition(rail.Container,out pos));
                Interlocked.Exchange(ref barSampleUs,(long)((Clock.Elapsed.TotalMilliseconds-tick)*1000));
                if(rail!=null&&!acquired)Interlocked.Increment(ref barLost);
                if(Monitor.TryEnter(sideUiaLock)){
                    try{
                        long epoch=Interlocked.Read(ref layoutEpoch);
                        if(rail!=basis||!TrackableRail(activeTargetHwnd)||Interlocked.Read(ref foldReadyAt)>now)continue;
                        bool used=false;
                        if(pixel>=0)used=SlideTo(rail,pixel,epoch,out snap,out moved);
                        else if(acquired){
                            rail.Track=pos.Track;
                            if(Math.Abs(pos.Span-rail.Span)>2){
                                Interlocked.Increment(ref rangeChanges);
                                RebindRail();
                            }
                            rail.Span=pos.Span;
                            used=SlideTo(rail,pos.Offset,epoch,out snap,out moved);
                        }
                        if(!used||(!hot&&!moved&&now>=verifyAt)){
                            // Cross-check drift on a quiet frame, never double-apply the same delta.
                            verifyAt=now+150;
                            success=DirectStep(epoch,used,out snap,out moved);
                        }
                        Interlocked.Exchange(ref barLive,used&&pixel<0?1:0);
                    }
                    finally{Monitor.Exit(sideUiaLock);}
                    if(snap!=null){PublishSidebarSnapshot(snap);QueueSidePaint();}
                    if(!success && now>=nextRebind){nextRebind=now+(hot?95:740);RebindRail();}
                }
                // Corrections used to reopen the pixel sampler and undo themselves.
                // Only input and native scroll events extend the tracking window.
                if(!hot&&rate<=15){
                    deadline=0;lastProbeAt=0;
                    sideTrackWake.WaitOne(Math.Max(1,(int)Math.Round(interval-(Clock.Elapsed.TotalMilliseconds-tick))));
                    continue;
                }
                if(lastProbeAt==0){sampleStart=tick;samples=0;}
                lastProbeAt=tick;
                if(++samples>=24){Interlocked.Exchange(ref lastTrackMicros,(long)((tick-sampleStart)*1000/(samples-1)));sampleStart=tick;samples=1;}
                Interlocked.Exchange(ref sampleMicros,(long)((Clock.Elapsed.TotalMilliseconds-tick)*1000));
                deadline=deadline<tick-interval?tick+interval:deadline+interval;
                timer.Until(deadline-Clock.Elapsed.TotalMilliseconds);
            }catch{deadline=0;sideTrackWake.WaitOne(24);}
        }
    }
}
