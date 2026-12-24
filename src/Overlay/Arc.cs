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
    void ArrangePanes(IntPtr host) {
        if(host==IntPtr.Zero||!IsWindow(host))return;
        long ms=Clock.ElapsedMilliseconds;
        if(!stackDirty && ms-stackCheck<85)return;
        stackDirty=false;
        stackCheck=ms;
        if(panes==null)panes=new Form[]{irisPane,this,topPane,sidePane,sideFirePane,dustPane};
        IntPtr below=host;
        foreach(Form pane in panes) {
            if(!pane.Visible)continue;
            IntPtr h=pane.Handle, above=GetWindow(below,3);
            if(above!=h) {
                // HWND_TOP leaves a non-topmost window below all topmost windows.
                if(above!=IntPtr.Zero && (GetWindowLong(above,-20)&8)!=0) above=IntPtr.Zero;
                SetWindowPos(h,above,0,0,0,0,PositionFlags|1|2);
            }
            below=h;
        }
        if(quickMenu!=null && quickMenu.Visible){
            var q=quickMenu.Handle;var above=GetWindow(below,3);
            if(above!=q){
                if(above!=IntPtr.Zero&&(GetWindowLong(above,-20)&8)!=0)above=IntPtr.Zero;
                SetWindowPos(q,above,0,0,0,0,PositionFlags|1|2);
            }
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
        public double At;public long Revision,EffortStamp;
        public int Effort;
    }
    static volatile Pin position;
    static int followPending;
    Pin drawnPin;
    Scene pinScene,baseScene;
    long lastColdScan;
    static bool BodyOK(Rectangle r, Rectangle win) {
        return r.Width>=212&&r.Width<=7000&&r.Height>=46&&r.Height<=2000&&win.Contains(r);
    }
    static AutomationElement FindThreadPane(AutomationElement e) {
        try {for(int i=0;i<12&&e!=null;i++,e=TreeWalker.RawViewWalker.GetParent(e)){
            string c=e.Current.ClassName;
            if(c!=null && c.Contains("thread-scroll-container"))return e;
        }}catch{}return null;
    }
    static void QueueFollow() {
        if (mainHwnd!=IntPtr.Zero && Interlocked.Exchange(ref followPending,1)==0)
            PostMessage(mainHwnd,WM_ARC_FOLLOW,IntPtr.Zero,IntPtr.Zero);
        uiWake.Set();
    }
    static Rectangle ReadBox(AutomationElement el) {
        try {return el==null?Rectangle.Empty:Box(el.Current.BoundingRectangle);} catch {return Rectangle.Empty;}
    }
    void FollowLoop() {
        double due=0,start=0,effortAt=0,threadAt=0,scanAt=0;
        int n=0;
        Rectangle dragObserved=Rectangle.Empty;
        AutomationElement prevButton=null;
        using(var timer=new TickWait())
        while(running) {
            var h=activeTargetHwnd;
            if(isMoveSizing&&h!=IntPtr.Zero){
                Rectangle actual=GetWindowScreenRect(h);
                if(actual!=dragObserved){dragObserved=actual;QueueFollow();}
                due=0;n=0;timer.Until(SideTrackIntervalMs);continue;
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
            double interval=hot?SideTrackIntervalMs:(targetInForeground?24.0:92.0);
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
                    var first=new Pin{Host=h,Body=body,BodyBox=box,
                        ThreadBox=same?old.ThreadBox:Rectangle.Empty,Window=win,Effort=same?old.Effort:0,EffortStamp=same?old.EffortStamp:0,At=now,
                        Revision=Interlocked.Increment(ref changeCount)};
                    if(resize)Interlocked.Exchange(ref burstGeometryUntil,Clock.ElapsedMilliseconds+57);
                    position=first;old=first;same=true;
                    QueueFollow();
                    PulseGeometry(500);
                    if(now>scanAt){scanWake.Set();scanAt=now+85;}
                    threadAt=0;
                    Interlocked.Exchange(ref positionCostUs,(long)((Clock.Elapsed.TotalMilliseconds-now)*1000));
                    continue;
                }
                if(!same||moved)continue;
                Rectangle pane=same?old.ThreadBox:Rectangle.Empty;
                int effort=same?old.Effort:0;long effortStamp=same?old.EffortStamp:0;
                var button=effortButton;
                if(button!=null&&(now>=effortAt||button!=prevButton)) {
                    effortAt=now+(hot?46:140);prevButton=button;
                    try {
                        int lvl=PowerLevel(button.Current.Name);
                        if(lvl!=effort){effort=lvl;effortStamp=Clock.ElapsedMilliseconds;scanWake.Set();}
                    }catch{effort=0;effortStamp=0;}
                }
                if (now>=threadAt) {
                    threadAt=now+(hot?96:230);
                    pane=ReadBox(threadPane);
                    if(!pane.IsEmpty&&(pane.Left>box.Left||pane.Right<box.Right))pane=Rectangle.Empty;
                }
                if (body==cachedComposer && h==activeTargetHwnd && (old.ThreadBox!=pane||effort!=old.Effort)) {
                    position=new Pin{Host=h,Body=body,BodyBox=box,ThreadBox=pane,Window=win,Effort=effort,EffortStamp=effortStamp,At=old.At,Revision=old.Revision};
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
        if(pin.Effort!=0 && pin.EffortStamp>=s.LevelStamp)s.Effort=pin.Effort;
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
        if(!pin.ThreadBox.IsEmpty) {
            Rectangle panel=Rectangle.Intersect(s.ClientRect,pin.ThreadBox);
            s.ChatPanelRect=panel;
            if(!panel.IsEmpty&&panel.Top>s.ClientRect.Top+35){
                s.HeaderLineLeft=panel.Left+6;s.HeaderLineRight=panel.Right-6;
                s.HeaderLineY=panel.Top-1;
                s.TopChromeBounds=Rectangle.FromLTRB(s.ClientRect.Left,Math.Max(s.ClientRect.Top,s.MenuBarLineY-6),panel.Right,Math.Min(panel.Bottom,panel.Top+14));
            }
        }
        return s;
    }
    Scene Pinned(Scene s,IntPtr h) {
        var q=position;
        if(q==null||q.Host!=h)return s;
        if(q.BodyBox.IsEmpty||q.Body!=cachedComposer)return null;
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
        if(p.Revision>1){settledCount++;peakApply=Math.Max(peakApply,elapsed);}
    }
    void QuickPin() {
        Interlocked.Exchange(ref followPending,0);
        if(motion!=null){MoveLayers(activeTargetHwnd,GetWindowScreenRect(activeTargetHwnd));return;}
        if(activeTargetHwnd!=IntPtr.Zero&&live!=null&&position!=null&&position.Window!=live.WinRect&&
           MoveLayers(activeTargetHwnd,GetWindowScreenRect(activeTargetHwnd)))return;
        var pin=position;
        if(pin==null||pin.Host!=activeTargetHwnd||!HostVisible(pin.Host))return;
        if(pin.BodyBox.IsEmpty||pin.Body!=cachedComposer) {
            irisPane.HideSafe();
            if(Visible)Hide();dustPane.HideSafe();return;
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
        InkBand(g,w-Math.Min(680,w*.63f)-20,w-20,0,1,t==fireStamp?firePhase:t,fireLevel);
        g.Flush();
        var pt=new Point(r.Left-L,r.Top-T);var size=new Size(quickSurf.Width,quickSurf.Height);var zero=Point.Empty;
        int blend=BLEND_PREMUL_255;
        if (UpdateLayeredWindow(Handle,IntPtr.Zero,ref pt,ref size,quickSurf.Hdc,ref zero,0,ref blend,ULW_ALPHA)) {
            if(!Visible){Show();stackDirty=true;}
            var pin=position;if(pin!=null&&pin.BodyBox==r)RecordPin(pin);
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
    void ApplyMasks(){
        if(panes==null)return;
        var cuts=cutouts; long now=Clock.ElapsedMilliseconds;
        bool changed=cuts!=maskedCuts;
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
    static Rectangle FlyoutBox(AutomationElement el,Rectangle win,bool fromQuota){
        Rectangle fallback=Rectangle.Empty;
        try{
            for(int i=0;i<10&&el!=null;i++,el=TreeWalker.RawViewWalker.GetParent(el)){
                var b=ReadBox(el);
                if(b.IsEmpty || b.Width<86 || b.Height<22)continue;
                if(b.Width>=win.Width*.96&&b.Height>=win.Height*.80)break;
                var c=(el.Current.ClassName??"").ToLowerInvariant();
                var k=el.Current.ControlType;
                if(c.Contains("thread-scroll-container")||c.Contains("composerlayoutbody")||c.Contains("sidebar-item"))break;
                if(c.Contains("popover")||c.Contains("popper")||c.Contains("floating-ui")||c.Contains("shadow-pop")||c.Contains("dialog-content")||
                   c.Contains("bg-token-dropdown")||c.Contains("tooltip")||k==ControlType.Menu||k==ControlType.ToolTip||
                   k==ControlType.List || (c.Contains("shadow-")&&(c.Contains("rounded")||c.Contains("border-token")))){
                    if(b.Width<win.Width*.91&&b.Height<win.Height*.93&&(!fromQuota||b.Height>100))return b;
                }
                if(fromQuota && b.Height>110 && b.Width>=210 && b.Width<760 && b.Height<760)fallback=b;
            }
        }catch{}
        return fallback;
    }
    static void AddCut(List<Rectangle> cuts,Rectangle rect,Rectangle win) {
        if(rect.IsEmpty)return;
        rect.Inflate(5,5); rect=Rectangle.Intersect(rect,win);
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
        Point last=new Point(-1,-1);double nextSearch=0,hold=0,quotaSince=0;
        Rectangle over=Rectangle.Empty;
        var discovered=new List<Rectangle>();
        while(running){
            try{
                IntPtr h=activeTargetHwnd;
                if (!targetInForeground||h==IntPtr.Zero||!HostVisible(h)){
                    cutouts=noCuts;discovered.Clear();over=Rectangle.Empty;last=new Point(-1,-1);quotaSince=0;
                    Thread.Sleep(100);continue;
                }
                Rectangle win=GetWindowScreenRect(h);
                Point mouse=Cursor.Position;double now=Clock.Elapsed.TotalMilliseconds;
                SidebarSnapshot side;lock(gate){side=sharedSidebar;}
                int right=side!=null&&side.Valid?side.SidebarClip.Right:cachedLayout.SidebarZone.Right;
                int floor=side!=null&&side.Valid?side.SidebarClip.Bottom:win.Bottom-64;
                float scale=GetWindowDpiScale(h);
                bool quota=right>win.Left+120 && mouse.Y>=floor && mouse.Y<win.Bottom &&
                    mouse.X>right-112*scale && mouse.X<right-41*scale;
                if(!quota)quotaSince=0;else if(quotaSince==0)quotaSince=now;
                if(IsSidebarScrollTrackingActive()){Thread.Sleep(42);continue;}
                if(mouse!=last){ hold=now+180;last=mouse;}
                bool alert=quota||now<hold||now<Interlocked.Read(ref inputPulseUntil);
                if(now>=nextSearch && (quota || discovered.Count>0 || now<Interlocked.Read(ref inputPulseUntil))) {
                    nextSearch=now+(quota?240:420);
                    var root=AutomationElement.FromHandle(h);
                    var hits=root.FindAll(TreeScope.Descendants,query);
                    discovered.Clear();
                    foreach(AutomationElement el in hits){
                        if(el.Current.IsOffscreen)continue;
                        var kind=el.Current.ControlType;
                        var b=FlyoutBox(el,win,kind!=ControlType.ToolTip&&kind!=ControlType.Menu);
                        AddCut(discovered,b,win);
                    }
                }
                if(win.Contains(mouse) && (quota||now<Interlocked.Read(ref inputPulseUntil)||!over.IsEmpty)){
                    var e=AutomationElement.FromPoint(new System.Windows.Point(mouse.X,mouse.Y));
                    over=FlyoutBox(e,win,false);
                } else over=Rectangle.Empty;
                var cuts=new List<Rectangle>(discovered);
                AddCut(cuts,over,win);
                if(quota && now-quotaSince>85 && discovered.Count==0){
                    // Radix mounts the bubble a frame before its content is in the UIA tree.
                    int ww=(int)(342*scale),hh=(int)(210*scale);
                    AddCut(cuts,new Rectangle(right-(int)(79*scale)-ww/2,floor-hh+9,ww,hh),win);
                }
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
