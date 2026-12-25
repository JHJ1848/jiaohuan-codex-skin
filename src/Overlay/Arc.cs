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

partial class Arc : Form
{
    // ===================== Win32 Native APIs =====================
    const int WS_EX_LAYERED = 0x00080000;
    const int WS_EX_TRANSPARENT = 0x00000020;
    const int WS_EX_TOOLWINDOW = 0x00000080;
    const int WS_EX_NOACTIVATE = 0x08000000;
    const int OVERLAY_EXSTYLE = WS_EX_NOACTIVATE | WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TRANSPARENT;

    const uint ULW_ALPHA = 0x00000002;
    const int BLEND_PREMUL_255 = 0x01FF0000;

    // Keep our click-through windows next to Codex, never permanently on top of other apps.
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h,uint cmd);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h,int index);
    [DllImport("user32.dll")] static extern bool SetWindowPos(IntPtr h,IntPtr after,int x,int y,int w,int ht,uint flags);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h,int a,out int value,int size);
    static bool HostVisible(IntPtr h) {
        if(h==IntPtr.Zero || !IsWindow(h) || IsIconic(h) || !IsWindowVisible(h))return false;
        int cloaked;
        return DwmGetWindowAttribute(h,14,out cloaked,4)!=0 || cloaked==0;
    }
    // Only suspend on positive evidence of complete coverage. Partial overlap or
    // loss of focus must never turn off the effects on the visible part of Codex.
    static volatile bool hostCovered;
    static bool FullyCovered(IntPtr host) {
        Rectangle client=GetClientScreenRect(host,GetWindowScreenRect(host));
        if(client.IsEmpty)return false;
        int remaining=48;
        for(IntPtr w=GetWindow(host,3);w!=IntPtr.Zero&&remaining-->0;w=GetWindow(w,3)){
            if(!HostVisible(w)||(GetWindowLong(w,-20)&(WS_EX_LAYERED|WS_EX_TRANSPARENT))!=0)continue;
            uint pid;GetWindowThreadProcessId(w,out pid);
            if(pid==ownPid)continue;
            Rectangle bounds=GetWindowScreenRect(w);
            if(bounds.Contains(client)&&GetClientScreenRect(w,bounds).Contains(client))return true;
        }
        return false;
    }
    static IntPtr FindVisibleHost(){
        IntPtr h=activeTargetHwnd;
        if(HostVisible(h) && IsTargetCodexWindow(h))return h;
        foreach(var p in Process.GetProcessesByName("ChatGPT")){
            try {
                h=p.MainWindowHandle;
                if(HostVisible(h) && p.MainModule.FileName.IndexOf("OpenAI.Codex_",StringComparison.OrdinalIgnoreCase)>=0)return h;
            } catch{} finally{p.Dispose();}
        }
        return IntPtr.Zero;
    }
    const uint PositionFlags=0x0010|0x0200|0x0400;
    static bool stackDirty=true;
    long stackCheck;
    Form[] panes;
    // One Z-order transaction per activation. Never raise skin windows above a
    // different foreground app or briefly expose the host between individual moves.
    readonly IntPtr[] layerOrder=new IntPtr[8];
    void ArrangePanes(IntPtr host) {
        if(host==IntPtr.Zero||!IsWindow(host))return;
        long ms=Clock.ElapsedMilliseconds;
        if(!stackDirty && ms-stackCheck<85)return;
        stackDirty=false;stackCheck=ms;
        if(panes==null)panes=new Form[]{irisPane,this,topPane,sidePane,sideFirePane,dustPane};
        int count=0;
        foreach(Form pane in panes)if(pane.Visible&&!pane.IsDisposed)layerOrder[count++]=pane.Handle;
        if(quickMenu!=null&&!quickMenu.IsDisposed&&quickMenu.Visible)layerOrder[count++]=quickMenu.Handle;
        if(drawer!=null&&!drawer.IsDisposed&&drawer.Visible&&GetForegroundWindow()==host)
            layerOrder[count++]=drawer.Handle;
        if(count==0)return;
        IntPtr above=GetWindow(host,3);
        bool ordered=true;
        for(int n=0;n<count;n++){
            if(above!=layerOrder[n]){ordered=false;break;}
            above=GetWindow(above,3);
        }
        if(ordered)return;
        // Skip remaining members if part of the group was already in place.
        while(above!=IntPtr.Zero&&Array.IndexOf(layerOrder,above,0,count)>=0)above=GetWindow(above,3);
        if(above!=IntPtr.Zero&&(GetWindowLong(above,-20)&8)!=0)above=IntPtr.Zero;
        // DeferWindowPos rejects SWP_NOSENDCHANGING (87). Limit the batch
        // to NOMOVE, NOSIZE, NOACTIVATE and NOOWNERZORDER.
        const uint orderFlags=1|2|16|0x200;
        IntPtr first=above;
        IntPtr batch=BeginDeferWindowPos(count);
        for(int n=count-1;n>=0&&batch!=IntPtr.Zero;n--){
            var h=layerOrder[n];
            batch=DeferWindowPos(batch,h,above,0,0,0,0,orderFlags);
            above=h;
        }
        if(batch!=IntPtr.Zero&&EndDeferWindowPos(batch))return;
        stackDirty=true;
        if(first!=IntPtr.Zero&&!IsWindow(first))return;
        for(int n=count-1;n>=0;n--){
            if(!SetWindowPos(layerOrder[n],first,0,0,0,0,PositionFlags|1|2))break;
            first=layerOrder[n];
        }
    }
    // Sub-millisecond resolution without spinning or raising the global clock when in the background.
    [DllImport("kernel32.dll",CharSet=CharSet.Unicode)] static extern IntPtr CreateWaitableTimerEx(IntPtr attrs,string name,uint flags,uint access);
    [DllImport("kernel32.dll")] static extern bool SetWaitableTimer(IntPtr handle,ref long due,int period,IntPtr routine,IntPtr arg,bool resume);
    [DllImport("kernel32.dll")] static extern uint WaitForSingleObject(IntPtr h,uint ms);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    sealed class TickWait : IDisposable {
        IntPtr h=CreateWaitableTimerEx(IntPtr.Zero,null,2,0x100002);
        public void Until(double delay) {
            if(delay<=0) {Thread.Yield();return;}
            long due=-(long)Math.Max(1,(delay-.065)*10000);
            if(h!=IntPtr.Zero && SetWaitableTimer(h,ref due,0,IntPtr.Zero,IntPtr.Zero,false)) {
                WaitForSingleObject(h,(uint)(Math.Ceiling(delay)+10));return;
            }
            Thread.Sleep(Math.Max(1,(int)Math.Round(delay)));
        }
        public void Dispose(){ if(h!=IntPtr.Zero)CloseHandle(h); h=IntPtr.Zero; }
    }


    const int WM_ARC_FOLLOW=0x8005;
    static volatile AutomationElement threadPane,effortButton;
    static readonly AutoResetEvent followWake=new AutoResetEvent(false);
    static long inputPulseUntil,positionUs,positionCostUs,positionCount,changeCount,appliedUs;
    static long burstGeometryUntil;
    static void PulseGeometry(int ms) {
        Interlocked.Exchange(ref inputPulseUntil,Clock.ElapsedMilliseconds+ms);
        followWake.Set();
    }
    class Pin {
        public IntPtr Host;public AutomationElement Body;
        public Rectangle BodyBox,Window,ThreadBox;
        public double At,ReadyAt;public long Revision,EffortStamp;
        public int Effort;
        public bool Persistent;
    }
    static volatile Pin position;
    static int followPending;
    Pin drawnPin;
    Scene pinScene,baseScene;
    long lastColdScan;
    static bool BodyOK(Rectangle r, Rectangle win) {
        return r.Width>=212&&r.Width<=7000&&r.Height>=46&&r.Height<=2000&&win.Contains(r);
    }
    static void ApplyMainPanel(Scene scene,Rectangle viewport){
        var panel=Rectangle.Intersect(scene.ClientRect,viewport);
        if(panel.Width<160||(!scene.PanelOnly&&!panel.Contains(scene.EditorRect)))return;
        scene.ChatPanelRect=panel;
        int top=scene.MenuBarLineY;
        int line=panel.Top-top>12?panel.Top-1:scene.HeaderLineY;
        scene.HeaderLineY=line;
        scene.HeaderLineLeft=panel.Left+6;scene.HeaderLineRight=panel.Right-6;
        scene.TopChromeBounds=Rectangle.FromLTRB(panel.Left,Math.Max(scene.ClientRect.Top,top-10),
            panel.Right,Math.Min(panel.Bottom,Math.Max(line,top)+14));
    }
    static void QueueFollow() {
        if (mainHwnd!=IntPtr.Zero && Interlocked.Exchange(ref followPending,1)==0)
            PostMessage(mainHwnd,WM_ARC_FOLLOW,IntPtr.Zero,IntPtr.Zero);
        uiWake.Set();
    }
    static Rectangle ReadBox(AutomationElement el) {
        try {return el==null?Rectangle.Empty:Box(el.Current.BoundingRectangle);} catch {return Rectangle.Empty;}
    }
    // When a full UIA scan stalls, the existing position tracker can still
    // verify the live composer. Never reuse text, activity or a send target.
    void RecoverGeometry(IntPtr host,long now){
        long stamp;
        lock(gate){
            stamp=sharedStampMs;
            if(now-stamp<6000 && !sharedScene.GeometryOnly)return;
        }
        long epoch=Interlocked.Read(ref layoutEpoch);
        var win=GetWindowScreenRect(host);
        AutomationElement body,pane,input;
        var editor=FindPrimaryEditor(AutomationElement.FromHandle(host),win,out body,out pane,out input);
        if(editor.IsEmpty)return;
        var view=ReadBox(pane);
        if(!view.Contains(editor)||win!=GetWindowScreenRect(host)||host!=activeTargetHwnd||epoch!=Interlocked.Read(ref layoutEpoch))return;
        var sc=new Scene{WinRect=win,ClientRect=GetClientScreenRect(host,win),EditorRect=editor,
            DpiScale=GetWindowDpiScale(host),LayoutEpoch=epoch,GeometryOnly=true};
        ComputeTopChromeGeometry(sc,0);
        ApplyMainPanel(sc,view);
        lock(gate){
            if(stamp!=sharedStampMs||host!=activeTargetHwnd)return;
            sharedScene=sc;sharedTarget=host;sharedStampMs=Clock.ElapsedMilliseconds;
        }
        uiWake.Set();scanWake.Set();
    }
    void FollowLoop() {
        double due=0,start=0,effortAt=0,threadAt=0,scanAt=0;
        long nextRecovery=0;
        int n=0;
        Rectangle dragObserved=Rectangle.Empty;
        AutomationElement prevButton=null;
        using(var timer=new TickWait())
        while(running) {
            var h=activeTargetHwnd;
            if(hostCovered&&!targetInForeground){followWake.WaitOne(250);continue;}
            if(isMoveSizing&&h!=IntPtr.Zero){
                Rectangle actual=GetWindowScreenRect(h);
                if(actual!=dragObserved){dragObserved=actual;QueueFollow();}
                due=0;n=0;timer.Until(SideTrackIntervalMs);continue;
            }
            long checkAt=Clock.ElapsedMilliseconds;
            if(targetInForeground&&checkAt>=nextRecovery&&HostVisible(h)){
                nextRecovery=checkAt+1000;
                try{RecoverGeometry(h,checkAt);}catch(Exception){scanWake.Set();}
            }
            var body=cachedComposer;
            if(h==IntPtr.Zero || h!=cachedUiaHwnd || !HostVisible(h) || body==null){
                if(h!=IntPtr.Zero&&HostVisible(h)&&Clock.ElapsedMilliseconds-lastColdScan>80){
                    lastColdScan=Clock.ElapsedMilliseconds;scanWake.Set();
                }
                due=0;n=0;followWake.WaitOne(targetInForeground?16:170);continue;
            }
            double now=Clock.Elapsed.TotalMilliseconds;
            bool hot=now<Interlocked.Read(ref inputPulseUntil);
            double interval=animationsPaused?(hot?16:100):hot?SideTrackIntervalMs:(targetInForeground?24.0:92.0);
                Interlocked.Increment(ref positionCount);
                if(!hot){n=0;}
                else if(n++==0)start=now;
                else if(n>=100){
                    Interlocked.Exchange(ref positionUs,(long)((now-start)*1000/(n-1)));n=0;
                }

            try {
                var box=ReadBox(body);
                var win=GetWindowScreenRect(h);
                var old=position;
                bool same=old!=null && h==old.Host && body==old.Body;
                if(isMoveSizing)continue;
                if(!BodyOK(box,win)){
                    if (body==cachedComposer && win.Width>0) {
                        cachedComposer=null;threadPane=null;effortButton=null;
                        position=new Pin{Host=h,At=now};QueueFollow();scanWake.Set();
                    }
                    continue;
                }
                bool moved=!same || old.BodyBox!=box || old.Window!=win;
                if(moved && body==cachedComposer && h==activeTargetHwnd){
                    bool resize=!same || box.Size!=old.BodyBox.Size;
                    // When only the editor height changes the verified shell is unchanged.
                    // Avoid an extra cross-process round trip on the critical path.
                    bool sameColumn=same && old.Window==win && old.BodyBox.Left==box.Left &&
                        old.BodyBox.Width==box.Width && old.ThreadBox.Contains(box);
                    var first=new Pin{Host=h,Body=body,BodyBox=box,
                        ThreadBox=sameColumn?old.ThreadBox:ReadBox(threadPane),Window=win,Persistent=same&&old.Persistent,Effort=same?old.Effort:0,EffortStamp=same?old.EffortStamp:0,At=now,
                        Revision=Interlocked.Increment(ref changeCount)};
                    if(!first.ThreadBox.Contains(box)){scanWake.Set();continue;}
                    if(body!=cachedComposer||h!=activeTargetHwnd)continue;
                    first.ReadyAt=Clock.Elapsed.TotalMilliseconds;
                    if(resize&&same)Interlocked.Exchange(ref burstGeometryUntil,Clock.ElapsedMilliseconds+160);
                    position=first;old=first;same=true;
                    QueueFollow();
                    if(resize && old!=null)RequestPlate(box.Width,box.Height);
                    PulseGeometry(500);
                    if(now>scanAt){scanWake.Set();scanAt=now+85;}
                    threadAt=0;
                    Interlocked.Exchange(ref positionCostUs,(long)((Clock.Elapsed.TotalMilliseconds-now)*1000));
                    continue;
                }
                if(!same||moved)continue;
                Rectangle pane=same?old.ThreadBox:Rectangle.Empty;
                int effort=same?old.Effort:0;long effortStamp=same?old.EffortStamp:0;
                bool persistent=same&&old.Persistent;
                var button=effortButton;
                if(button!=null&&(now>=effortAt||button!=prevButton)) {
                    effortAt=now+(hot?46:140);prevButton=button;
                    try {
                        string label=button.Current.Name;
                        bool mode=PersistentModel(label);
                        int lvl=PowerLevel(label);
                        if(!String.IsNullOrWhiteSpace(label)&&(lvl!=effort||mode!=persistent)){
                            persistent=mode;effort=lvl;effortStamp=Clock.ElapsedMilliseconds;scanWake.Set();}
                    }catch{effort=0;effortStamp=0;}
                }
                if (now>=threadAt) {
                    threadAt=now+(hot?96:230);
                    pane=ReadBox(threadPane);
                    if(!pane.Contains(box)){scanWake.Set();continue;}
                }
                if (body==cachedComposer && h==activeTargetHwnd && (old.ThreadBox!=pane||effort!=old.Effort||persistent!=old.Persistent)) {
                    position=new Pin{Host=h,Body=body,BodyBox=box,ThreadBox=pane,Window=win,Persistent=persistent,Effort=effort,EffortStamp=effortStamp,At=old.At,ReadyAt=old.ReadyAt,Revision=old.Revision};
                    uiWake.Set();
                }
                Interlocked.Exchange(ref positionCostUs,(long)((Clock.Elapsed.TotalMilliseconds-now)*1000));
            }catch {scanWake.Set();}
            finally {
                due=(due==0||now-due>interval)?now+interval:due+interval;
                if(hot)timer.Until(due-Clock.Elapsed.TotalMilliseconds);
                else {followWake.WaitOne((int)interval);due=0;}
            }
        }
    }
    static Scene AlignScene(Scene input,Pin pin) {
        var r=pin.BodyBox;
        var s=input.Duplicate();
        var old=input.EditorRect;
        s.EditorRect=r;
        if(pin.EffortStamp>0&&pin.EffortStamp>=s.LevelStamp){
            s.Persistent=pin.Persistent;
            if(pin.Effort!=0||pin.Persistent)s.Effort=pin.Effort;
        }
        if(pin.Window!=input.WinRect) {
            s.WinRect=pin.Window;s.ClientRect=GetClientScreenRect(pin.Host,pin.Window);
        }
        if(!s.StopRect.IsEmpty) {
            s.StopRect.Offset(r.Right-old.Right,r.Bottom-old.Bottom);
            if(!r.Contains(s.StopRect))s.StopRect=Rectangle.Empty;
        }
        if(!s.ModelRect.IsEmpty) {
            s.ModelRect.Offset(r.Right-old.Right,r.Bottom-old.Bottom);
            if(!r.Contains(s.ModelRect))s.ModelRect=Rectangle.Empty;
        }
        if(!pin.ThreadBox.IsEmpty)ApplyMainPanel(s,pin.ThreadBox);
        else if(!s.ChatPanelRect.IsEmpty && s.ChatPanelRect.Contains(r))ApplyMainPanel(s,s.ChatPanelRect);
        return s;
    }
    Scene Pinned(Scene s,IntPtr h) {
        var q=position;
        if(q==null||q.Host!=h)return s;
        if(q.BodyBox.IsEmpty||q.Body!=cachedComposer||!q.ThreadBox.Contains(q.BodyBox))return null;
        if(drawnPin!=q || s!=baseScene) {
            pinScene=AlignScene(s,q);baseScene=s;drawnPin=q;
        }
        return pinScene;
    }
    long lastPinRevision,settledCount,peakApply;
    void RecordPin(Pin p) {
        if(p==null || p.Revision<=lastPinRevision)return;
        lastPinRevision=p.Revision;
        long elapsed=(long)((Clock.Elapsed.TotalMilliseconds-p.At)*1000);
        Interlocked.Exchange(ref appliedUs,elapsed);
        if(p.Revision>1){
            pins.Add(elapsed/1000.0);
            if(p.ReadyAt>=p.At){
                pinReads.Add(p.ReadyAt-p.At);
                pinApplies.Add(Math.Max(0,elapsed/1000.0-(p.ReadyAt-p.At)));
            }
            settledCount++;peakApply=Math.Max(peakApply,elapsed);
        }
    }
    void QuickPin() {
        Interlocked.Exchange(ref followPending,0);
        if(waitingForChat){uiWake.Set();return;}
        if(motion!=null){MoveLayers(activeTargetHwnd,GetWindowScreenRect(activeTargetHwnd));return;}
        if(activeTargetHwnd!=IntPtr.Zero&&live!=null&&position!=null&&position.Window!=live.WinRect&&
           MoveLayers(activeTargetHwnd,GetWindowScreenRect(activeTargetHwnd)))return;
        var pin=position;
        if(pin==null||pin.Host!=activeTargetHwnd||!HostVisible(pin.Host))return;
        if(pin.BodyBox.IsEmpty||pin.Body!=cachedComposer) {
            // The renderer owns the bounded remount grace period.
            if(quickMenu!=null)quickMenu.FadeAway();
            uiWake.Set();return;
        }
        Rectangle actual=GetWindowScreenRect(Handle);
        Rectangle wanted=new Rectangle(pin.BodyBox.Left-L,pin.BodyBox.Top-T,pin.BodyBox.Width+2*L,pin.BodyBox.Height+T+20);
        if(!Visible || actual!=wanted) {
            if(!lastEyeBox.IsEmpty && (lastEyeBox.Bottom>pin.BodyBox.Top-T || lastEyeBox.Right>pin.BodyBox.Right || lastEyeBox.Left<pin.BodyBox.Left))irisPane.HideSafe();
            dustPane.HideSafe();
            if(Visible && actual.Size==wanted.Size) {
                if(SetWindowPos(Handle,IntPtr.Zero,wanted.X,wanted.Y,0,0,PositionFlags|1|4))RecordPin(pin);
            } else {
                Scene next=live!=null&&!live.EditorRect.IsEmpty?AlignScene(live,pin):new Scene{EditorRect=pin.BodyBox,Effort=pin.Effort};
                PresentFast(next,Clock.Elapsed.TotalSeconds);
            }
        } else RecordPin(pin);
        uiWake.Set();
    }
    readonly LayeredSurface quickSurf=new LayeredSurface();
    void PresentFast(Scene sc,double t) {
        if(animationsPaused){uiWake.Set();return;}
        Rectangle r=sc.EditorRect;
        int w=r.Width,h=r.Height;
        quickSurf.Ensure(w+2*L,h+T+20);quickSurf.Clear();
        var g=quickSurf.Graphics;g.ResetTransform();g.ResetClip();g.TranslateTransform(L,T);
        g.SmoothingMode=SmoothingMode.AntiAlias;
        using(var edge=Rim(0,0,w-1,h-1,23)) {
            using(var p=new Pen(C(165,0x4b0308),1.3f)) g.DrawPath(p,edge);
            using(var p=new Pen(C(48,0x380306),3f)) g.DrawPath(p,edge);
        }
        AdvanceFire(sc,t);
        if(Fx.Fire.On)InkBand(g,w-Math.Min(680,w*.63f)-20,w-20,0,1,t==fireStamp?firePhase:t,fireLevel);
        g.Flush();
        var pt=new Point(r.Left-L,r.Top-T);var size=new Size(quickSurf.Width,quickSurf.Height);var zero=Point.Empty;
        int blend=composerFade.Apply(BLEND_PREMUL_255);
        if (UpdateLayeredWindow(Handle,IntPtr.Zero,ref pt,ref size,quickSurf.Hdc,ref zero,0,ref blend,ULW_ALPHA)) {
            lastComposer=quickSurf;
            if(!Visible){Show();stackDirty=true;}
            var pin=position;if(pin!=null&&pin.BodyBox==r)RecordPin(pin);
            MarkSubmission(targetInForeground);
        }
    }


    // Native windows stay higher in the z-order. Chromium flyouts occupy the same HWND,
    // so take their accessibility rectangles out of our window regions too.
    [DllImport("gdi32.dll")] static extern IntPtr CreateRectRgn(int l,int t,int r,int b);
    [DllImport("gdi32.dll")] static extern int CombineRgn(IntPtr d,IntPtr a,IntPtr b,int mode);
    [DllImport("user32.dll")] static extern int SetWindowRgn(IntPtr h,IntPtr r,bool redraw);
    static volatile Rectangle[] cutouts=new Rectangle[0];
    static readonly Rectangle[] noCuts=new Rectangle[0];
    Rectangle[] maskedCuts;
    Rectangle[] maskBoxes=new Rectangle[6];
    bool[] masked=new bool[6];
    long maskCheck;
    Rectangle maskMain,maskEditor;
    void ApplyMasks(){
        if(panes==null)return;
        var cuts=cutouts; long now=Clock.ElapsedMilliseconds;
        Rectangle main=live==null?Rectangle.Empty:live.ChatPanelRect;
        Rectangle editor=live==null?Rectangle.Empty:live.EditorRect;
        bool changed=cuts!=maskedCuts||maskMain!=main||maskEditor!=editor;
        maskMain=main;maskEditor=editor;
        if(!changed && (cuts.Length==0 || now-maskCheck<12))return;
        maskCheck=now;maskedCuts=cuts;
        for(int i=0;i<panes.Length;i++) {
            var pane=panes[i];
            if(!pane.IsHandleCreated)continue;
            IntPtr h=pane.Handle;
            Rectangle box=GetWindowScreenRect(h);
            if(!changed && maskBoxes[i]==box)continue;
            maskBoxes[i]=box;
            IntPtr full=IntPtr.Zero;
            if(!main.IsEmpty && (pane==this||pane==irisPane||pane==dustPane) &&
                (box.Left<main.Left||box.Right>main.Right)){
                full=CreateRectRgn(Math.Max(0,main.Left-box.Left),0,Math.Min(box.Width,main.Right-box.Left),box.Height);
            }
            foreach(var c in cuts) {
                if(!box.IntersectsWith(c))continue;
                if(full==IntPtr.Zero)full=CreateRectRgn(0,0,box.Width,box.Height);
                IntPtr gap=CreateRectRgn(c.Left-box.Left,c.Top-box.Top,c.Right-box.Left,c.Bottom-box.Top);
                CombineRgn(full,full,gap,4);DeleteObject(gap);
            }
            if(full!=IntPtr.Zero || masked[i]){
                if(SetWindowRgn(h,full,true)==0 && full!=IntPtr.Zero)DeleteObject(full);
                else masked[i]=full!=IntPtr.Zero;
            }
        }
    }
    // A Chromium menu inside the host HWND has no Win32 z-order of its own.
    // Punch through only a measured UIA popup, never an estimated hover area.
    static Rectangle FlyoutBox(AutomationElement el,Rectangle win){
        try{
            for(int i=0;i<10&&el!=null;i++,el=TreeWalker.RawViewWalker.GetParent(el,PopupQuery)){
                var box=Box(el.Cached.BoundingRectangle);
                if(box.Width<16 || box.Height<12)continue;
                if(box.Width>=win.Width*.96&&box.Height>=win.Height*.8)break;
                var c=(el.Cached.ClassName??"").ToLowerInvariant();
                var k=el.Cached.ControlType;
                if(c.Contains("thread-scroll-container")||c.Contains("composerlayoutbody")||
                   c.Contains("sidebar-item")||c.Contains("app-shell-main-content"))break;
                if(k==ControlType.ToolTip||k==ControlType.Menu||c.Contains("popover")||
                   c.Contains("popper")||c.Contains("floating-ui")||c.Contains("shadow-pop")||
                   c.Contains("dialog-content")||c.Contains("bg-token-dropdown")||c.Contains("tooltip")||
                   c.Contains("hover-card")||c.Contains("hovercard")||
                   (c.Contains("shadow-")&&c.Contains("rounded")&&(c.Contains("fixed")||c.Contains("z-50"))))
                    return box;
            }
        }catch{}
        return Rectangle.Empty;
    }
    static Rectangle PopupAt(IntPtr host,Rectangle win,Point p){
        if(!win.Contains(p)||GetAncestor(WindowFromPoint(p),2)!=host)return Rectangle.Empty;
        AutomationElement el;
        using(PopupQuery.Activate())el=AutomationElement.FromPoint(new System.Windows.Point(p.X,p.Y));
        return FlyoutBox(el,win);
    }
    static void AddCut(List<Rectangle> cuts,Rectangle rect,Rectangle win) {
        rect=Rectangle.Intersect(rect,win);
        if(rect.Width>10&&rect.Height>10&&!cuts.Contains(rect))cuts.Add(rect);
    }
    static bool SameCuts(Rectangle[] a,List<Rectangle>b) {
        if(a.Length!=b.Count)return false;
        for(int n=0;n<a.Length;n++)if(a[n]!=b[n])return false;
        return true;
    }
    void PopupLoop(){
        var query=new OrCondition(
            new PropertyCondition(AutomationElement.NameProperty,"管理用量"),
            new PropertyCondition(AutomationElement.NameProperty,"每周限额"),
            new PropertyCondition(AutomationElement.NameProperty,"Manage usage"),
            new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Menu),
            new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.ToolTip));
        Point last=new Point(-1,-1);double nextSearch=0,hold=0,nextProbe=0;
        Rectangle over=Rectangle.Empty,preview=Rectangle.Empty;
        var cuts=new List<Rectangle>();
        var discovered=new List<Rectangle>();
        while(running){
            try{
                IntPtr h=activeTargetHwnd;
                if (!targetInForeground||h==IntPtr.Zero||!HostVisible(h)){
                    if(cutouts.Length>0){
                        cutouts=noCuts;
                        if(mainHwnd!=IntPtr.Zero)PostMessage(mainHwnd,WM_ARC_MASK,IntPtr.Zero,IntPtr.Zero);
                    }
                    discovered.Clear();over=preview=Rectangle.Empty;last=new Point(-1,-1);
                    Thread.Sleep(100);continue;
                }
                Rectangle win=GetWindowScreenRect(h);
                Point mouse=Cursor.Position;double now=Clock.Elapsed.TotalMilliseconds;
                SidebarSnapshot side;lock(gate){side=sharedSidebar;}
                int right=side!=null&&side.Valid?side.SidebarClip.Right:cachedLayout.SidebarZone.Right;
                int floor=side!=null&&side.Valid?side.SidebarClip.Bottom:win.Bottom-64;
                float scale=GetWindowDpiScale(h);
                bool sidebar=right>win.Left+120&&mouse.X<right&&win.Contains(mouse);
                bool account=sidebar&&mouse.Y>=floor&&mouse.X>right-180*scale;
                bool input=now<Interlocked.Read(ref inputPulseUntil);
                bool scroll=IsSidebarScrollTrackingActive();
                if(mouse!=last){hold=now+115;last=mouse;nextProbe=0;}
                bool alert=account||now<hold||input;
                if(!scroll&&now>=nextSearch && (account || discovered.Count>0 || input || (sidebar&&now>=hold))) {
                    nextSearch=now+(account?180:420);
                    var root=AutomationElement.FromHandle(h);
                    AutomationElementCollection hits;
                    using(PopupQuery.Activate())hits=root.FindAll(TreeScope.Descendants,query);
                    discovered.Clear();
                    foreach(AutomationElement el in hits){
                        if(el.Cached.IsOffscreen)continue;
                        AddCut(discovered,FlyoutBox(el,win),win);
                    }
                }
                if(!scroll&&(account||input||!over.IsEmpty||preview.Contains(mouse))){
                    over=PopupAt(h,win,mouse);
                } else over=Rectangle.Empty;
                // Preview cards open beside the thread, away from the pointer.
                if(!sidebar||account||scroll||now<hold)preview=Rectangle.Empty;
                else if(now>=nextProbe){
                    nextProbe=now+125;
                    preview=PopupAt(h,win,new Point(right+(int)(24*scale),mouse.Y));
                }
                cuts.Clear();cuts.AddRange(discovered);
                AddCut(cuts,over,win);AddCut(cuts,preview,win);
                if(!SameCuts(cutouts,cuts)){
                    cutouts=cuts.Count>0?cuts.ToArray():noCuts;uiWake.Set();
                    if(mainHwnd!=IntPtr.Zero) PostMessage(mainHwnd,WM_ARC_MASK,IntPtr.Zero,IntPtr.Zero);
                }
                Thread.Sleep(alert||cuts.Count>0?35:90);
            }catch{Thread.Sleep(80);}
        }
    }
    const int WM_ARC_MASK=0x8006;


    const int WM_APP_HIDE_ALL = 0x8002;
    const int WM_APP_WAKE_UI = 0x8003;

    const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    const uint EVENT_SYSTEM_MOVESIZEEND = 0x000B;
    const uint EVENT_SYSTEM_SCROLLINGSTART = 0x0012;
    const uint EVENT_SYSTEM_SCROLLINGEND = 0x0013;
    const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    const uint EVENT_SYSTEM_MINIMIZEEND = 0x0017;
    const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    const uint WINEVENT_SKIPOWNPROCESS = 0x0002;

    [StructLayout(LayoutKind.Sequential)]
    struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    struct BITMAPINFOHEADER
    {
        public int biSize;
        public int biWidth;
        public int biHeight;
        public short biPlanes;
        public short biBitCount;
        public int biCompression;
        public int biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public int biClrUsed;
        public int biClrImportant;
    }


    delegate void WinEventDelegate(IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    [DllImport("user32.dll")] static extern bool SetProcessDpiAwarenessContext(IntPtr c);
    [DllImport("user32.dll")] static extern uint GetDpiForWindow(IntPtr hwnd);
    [DllImport("user32.dll")] static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern bool ClientToScreen(IntPtr h, ref Point pt);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, int msg, IntPtr wp, IntPtr lp);
    [DllImport("user32.dll", SetLastError = true)] static extern bool UpdateLayeredWindow(IntPtr h, IntPtr dest, ref Point pt, ref Size sz, IntPtr src, ref Point zero, int key, ref int blend, uint flags);

    [DllImport("user32.dll")]
    static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);
    [DllImport("user32.dll")]
    static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("gdi32.dll")] static extern IntPtr CreateCompatibleDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr SelectObject(IntPtr dc, IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteObject(IntPtr obj);
    [DllImport("gdi32.dll")] static extern bool DeleteDC(IntPtr dc);
    [DllImport("gdi32.dll")] static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFOHEADER pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("winmm.dll")] static extern uint timeBeginPeriod(uint n);
    [DllImport("winmm.dll")] static extern uint timeEndPeriod(uint n);

    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_open_v2(byte[] path, out IntPtr db, int flags, IntPtr vfs);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_prepare16_v2(IntPtr db, [MarshalAs(UnmanagedType.LPWStr)] string sql, int n, out IntPtr s, IntPtr tail);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_step(IntPtr s);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern IntPtr sqlite3_column_text16(IntPtr s, int i);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern long sqlite3_column_int64(IntPtr s, int i);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_finalize(IntPtr s);
    [DllImport("winsqlite3", CallingConvention = CallingConvention.Cdecl)] static extern int sqlite3_close(IntPtr db);
}
