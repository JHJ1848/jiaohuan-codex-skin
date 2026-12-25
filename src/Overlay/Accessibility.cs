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
    // ===================== UIA Scoped Cache & Lightweight Event Subscriptions =====================
    static long lastKeyMs = -5000;
    static long sideEpoch = 1;
    static long layoutEpoch = 1;
    static long sideScrollActiveUntilMs = 0;

    static long sideTrackVersion = 1;
    static int sideRefreshRequested = 0;
    static volatile bool sideDragActive = false;
    static volatile bool isMoveSizing = false;

    sealed class LayoutSnapshot
    {
        public readonly Rectangle SidebarZone;
        public readonly Rectangle WinRect;
        public LayoutSnapshot(Rectangle sidebarZone, Rectangle winRect)
        {
            SidebarZone = sidebarZone;
            WinRect = winRect;
        }
    }

    static IntPtr mainHwnd = IntPtr.Zero;
    static volatile IntPtr activeTargetHwnd = IntPtr.Zero;
    static volatile bool targetInForeground = false;
    static volatile LayoutSnapshot cachedLayout = new LayoutSnapshot(Rectangle.Empty, Rectangle.Empty);

    static readonly object sideUiaLock = new object();
    static readonly SidebarTrackEngine sideEngine = new SidebarTrackEngine();

    static AutomationElement watchedEdit;
    static volatile AutomationElement cachedComposer;
    static AutomationElement cachedSidebarScroll;
    static volatile AutomationElement cachedSidebarContainer;
    static AutomationElement cachedHeaderElement;
    static AutomationElement cachedHeaderParent;
    static volatile IntPtr cachedUiaHwnd = IntPtr.Zero;
    static long cachedMenuBarLayoutEpoch = -1;
    static int cachedMenuBarBottom = 0;
    static int cachedTopFixedBottom = 0;
    static int cachedFooterTop = 0;
    static Rectangle cachedSideClampOuter = Rectangle.Empty;
    static Rectangle cachedSideClientRect = Rectangle.Empty;
    static Rectangle cachedSideEditorRect = Rectangle.Empty;
    static Rectangle cachedSideWinRect = Rectangle.Empty;
    static int cachedSidePanelLeft = 0;
    static int cachedSideMenuBarY = 0;
    static float cachedSideDpiScale = 1f;
    static string cachedSideTitle = "";

    static readonly AutoResetEvent scanWake = new AutoResetEvent(false);
    static readonly AutoResetEvent sideTrackWake = new AutoResetEvent(false);
    static readonly AutoResetEvent uiWake = new AutoResetEvent(false);

    static readonly AutomationEventHandler textChangedHandler = delegate(object sender, AutomationEventArgs e)
    {
        try
        {
            var el = sender as AutomationElement;
            if (el != null && el.Current.HasKeyboardFocus)
            {
                                    Interlocked.Exchange(ref lastKeyMs, Clock.ElapsedMilliseconds);
                    Interlocked.Exchange(ref lastUseMs, Clock.ElapsedMilliseconds);
                PulseGeometry(850);uiWake.Set();
            }
        }
        catch { }
    };

    static readonly AutomationPropertyChangedEventHandler scrollChangedHandler = delegate(object sender, AutomationPropertyChangedEventArgs e)
    {
        if(e.Property==ScrollPattern.VerticalViewSizeProperty)RebindRail();
        NotifySidebarScrollActivity(false);
    };

    static void ExtendSidebarScrollWindow(int holdMs)
    {
        long until = Clock.ElapsedMilliseconds + holdMs;
        long prev;
        do
        {
            prev = Interlocked.Read(ref sideScrollActiveUntilMs);
            if (prev >= until) break;
        } while (Interlocked.CompareExchange(ref sideScrollActiveUntilMs, until, prev) != prev);
    }

    static void NotifySidebarScrollActivity(bool dragging)
    {
        if (dragging) sideDragActive = true;
        ExtendSidebarScrollWindow(SideScrollHoldMs);
        sideTrackWake.Set();
        uiWake.Set();
    }

    static void NotifySidebarClickOrDragEnd()
    {
        bool dragging=sideDragActive;
        sideDragActive = false;
        Interlocked.Exchange(ref sideRefreshRequested, 1);
        // A plain row click must not substitute a rounded thumb for native geometry.
        if(dragging)ExtendSidebarScrollWindow(240);
        sideTrackWake.Set();
        scanWake.Set();
        uiWake.Set();
    }

    static bool IsSidebarScrollTrackingActive()
    {
        return sideDragActive || Clock.ElapsedMilliseconds < Interlocked.Read(ref sideScrollActiveUntilMs);
    }

    static void InvalidateLayout(int settleMs)
    {
        Interlocked.Increment(ref layoutEpoch);
        Interlocked.Increment(ref sideEpoch);
        sideDragActive = false;
        Interlocked.Exchange(ref sideScrollActiveUntilMs, 0);
        Interlocked.Exchange(ref sideRefreshRequested, 1);

        IntPtr mh = mainHwnd;
        if (mh != IntPtr.Zero) PostMessage(mh, WM_APP_HIDE_ALL, IntPtr.Zero, IntPtr.Zero);
        scanWake.Set();
    }

    static void SubscribeEdit(AutomationElement edit)
    {
        if (edit == null) return;
        try
        {
            if (watchedEdit != null && Automation.Compare(edit, watchedEdit)) return;
        }
        catch { watchedEdit = null; }
        UnsubscribeEdit();
        try
        {
            Automation.AddAutomationEventHandler(TextPattern.TextChangedEvent, edit, TreeScope.Element, textChangedHandler);
            watchedEdit = edit;
        }
        catch { watchedEdit = null; }
    }

    static void UnsubscribeEdit()
    {
        if (watchedEdit != null)
        {
            try { Automation.RemoveAutomationEventHandler(TextPattern.TextChangedEvent, watchedEdit, textChangedHandler); }
            catch { }
            watchedEdit = null;
        }
    }

    static void SubscribeSidebarScroll(AutomationElement scrollEl)
    {
        if (scrollEl == null) return;
        try
        {
            if (cachedSidebarScroll != null && Automation.Compare(scrollEl, cachedSidebarScroll)) return;
        }
        catch { cachedSidebarScroll = null; }
        UnsubscribeSidebarScroll();
        try
        {
            Automation.AddAutomationPropertyChangedEventHandler(
                scrollEl, TreeScope.Element, scrollChangedHandler, ScrollPattern.VerticalScrollPercentProperty,ScrollPattern.VerticalViewSizeProperty);
            cachedSidebarScroll = scrollEl;
        }
        catch { cachedSidebarScroll = null; }
    }

    static void UnsubscribeSidebarScroll()
    {
        if (cachedSidebarScroll != null)
        {
            try { Automation.RemoveAutomationPropertyChangedEventHandler(cachedSidebarScroll, scrollChangedHandler); }
            catch { }
            cachedSidebarScroll = null;
        }
    }

    // Keep a separate UIA identity across composer remounts, never its old geometry.
    static AutomationElement primaryTranscript;
    static void ClearUiaCache()
    {
        UnsubscribeEdit();
        UnsubscribeSidebarScroll();
        lock (sideUiaLock)
        {
            cachedSidebarContainer = null;
            cachedTopFixedBottom = 0;
            cachedFooterTop = 0;
            cachedSideClampOuter = Rectangle.Empty;
            sideEngine.Reset();basis=null;
        }
        cachedComposer = null;position=null;threadPane=null;effortButton=null;
        cachedHeaderElement = null;
        cachedHeaderParent = null;
        primaryTranscript=null;
        cachedUiaHwnd = IntPtr.Zero;
        cachedMenuBarLayoutEpoch = -1;
        cachedMenuBarBottom = 0;
    }

    static bool IsTargetCodexWindow(IntPtr hwnd)
    {
        if (hwnd == IntPtr.Zero || IsIconic(hwnd) || !IsWindow(hwnd)) return false;
        uint pid;
        GetWindowThreadProcessId(hwnd, out pid);
        if (pid == 0) return false;
        try
        {
            using (var proc = Process.GetProcessById((int)pid))
            {
                string name = proc.ProcessName;
                return string.Equals(name, "ChatGPT", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(name, "Codex", StringComparison.OrdinalIgnoreCase);
            }
        }
        catch { return false; }
    }

    // Reuse the property lists only. Each probe must see a fresh provider snapshot.
    [ThreadStatic] static CacheRequest boundsQuery, titleQuery, popupQuery, railQuery;
    static CacheRequest BoundsQuery {
        get {
            if(boundsQuery==null){
                var req=new CacheRequest {TreeScope=TreeScope.Element,TreeFilter=Automation.RawViewCondition};
                req.Add(AutomationElement.BoundingRectangleProperty);
                req.Add(AutomationElement.IsOffscreenProperty);
                boundsQuery=req;
            }
            return boundsQuery;
        }
    }
    static CacheRequest TitleQuery {
        get {
            if(titleQuery==null){
                titleQuery=BoundsQuery.Clone();
                titleQuery.Add(AutomationElement.NameProperty);
            }
            return titleQuery;
        }
    }
    static CacheRequest PopupQuery {
        get {
            if(popupQuery==null){
                popupQuery=BoundsQuery.Clone();
                popupQuery.Add(AutomationElement.ControlTypeProperty);
                popupQuery.Add(AutomationElement.ClassNameProperty);
            }
            return popupQuery;
        }
    }
    static ElementProbeResult ProbeUiaElement(object handle)
    {
        var res = new ElementProbeResult();
        var el = handle as AutomationElement;
        if (el == null) return res;
        try
        {
            var snapshot=el.GetUpdatedCache(BoundsQuery).Cached;
            bool off = snapshot.IsOffscreen;
            Rectangle b = Box(snapshot.BoundingRectangle);
            res.Available = true;
            res.IsOffscreen = off;
            res.Bounds = b;
        }
        catch (ElementNotAvailableException) { res.Available = false; }
        catch { res.Available = false; }
        return res;
    }

    // A docked thread also has its own ProseMirror and thread-scroll-container.
    // Accept only a body beneath the primary shell frame. Never infer identity from focus.
    static int ShellKind(string c){
        if(c.Contains("floating-chat-dock-")||c.Contains("thread-tab-controls")||c.Contains("app-shell-panel-background"))return -1;
        if(c.Contains("@container/app-shell-main-content")||c.Contains("--app-shell-main-toolbar-height:"))return 1;
        return 0;
    }
    static bool MainComposer(AutomationElement body,out AutomationElement viewport){
        viewport=null;
        for(int n=0;n<25 && body!=null;n++,body=TreeWalker.RawViewWalker.GetParent(body)){
            string c=body.Current.ClassName??"";
            int kind=ShellKind(c);if(kind<0)return false;
            if(c.Contains("thread-scroll-container"))viewport=body;
            if(kind>0){
                if(viewport==null)viewport=body;
                return true;
            }
        }
        return false;
    }
    static Rectangle LocateComposer(IntPtr hwnd, AutomationElement root, Rectangle winRect)
    {
        // Fast path: reuse cached composer container if still valid
        if (cachedUiaHwnd == hwnd && cachedComposer != null)
        {
            try
            {
                var current=cachedComposer.GetUpdatedCache(BoundsQuery).Cached;
                var r=Box(current.BoundingRectangle);
                var view=ReadBox(threadPane);
                if(view.IsEmpty || !view.Contains(r) || current.IsOffscreen) r=Rectangle.Empty;
                if (!r.IsEmpty && r.Width > 230 && r.Width < 6000 && r.Height > 50 && r.Height < 1600 && winRect.Contains(r))
                {
                    return r;
                }
            }
            catch { cachedComposer = null; }
        }

        cachedComposer=null;threadPane=null;effortButton=null;
        AutomationElement body,pane,input;
        var bounds=FindPrimaryEditor(root,winRect,out body,out pane,out input);
        if(!bounds.IsEmpty){
            SubscribeEdit(input);
            primaryTranscript=threadPane=pane;
            cachedUiaHwnd=hwnd;
            cachedComposer=body;
            PulseGeometry(800);
        }
        return bounds;
    }

    static Rectangle FindPrimaryEditor(AutomationElement root,Rectangle winRect,
        out AutomationElement body,out AutomationElement pane,out AutomationElement input){
        body=pane=input=null;
        var edits = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Edit));
        foreach (AutomationElement edit in edits)
        {
            try
            {
                if (!edit.Current.ClassName.Contains("ProseMirror") || edit.Current.IsOffscreen) continue;
                var e = edit;
                for (int j = 0; j < 5; j++)
                {
                    e = TreeWalker.RawViewWalker.GetParent(e);
                    if (e == null) break;
                    if (!e.Current.ClassName.Contains("ComposerLayoutBody")) continue;
                    AutomationElement viewport;
                    if(!MainComposer(e,out viewport))break;
                    var r = Box(e.Current.BoundingRectangle);
                    if (r.Width > 230 && r.Width < 6000 && r.Height > 50 && r.Height < 1600 && winRect.Contains(r))
                    {
                        var paneRect=ReadBox(viewport);
                        if(!paneRect.Contains(r))break;
                        body=e;pane=viewport;input=edit;
                        return r;
                    }
                }
            }
            catch (ElementNotAvailableException) { }
        }
        return Rectangle.Empty;
    }

    static bool IsCachedSidebarContainerValid(AutomationElement container, Rectangle clientRect, Rectangle editorRect, float dpiScale, out Rectangle containerBox)
    {
        containerBox = Rectangle.Empty;
        if (container == null) return false;
        try
        {
            var snapshot=container.GetUpdatedCache(BoundsQuery).Cached;
            if (snapshot.IsOffscreen) return false;
            var r = Box(snapshot.BoundingRectangle);
            if (r.IsEmpty) return false;
            if (r.Width < (int)(120 * dpiScale) || r.Height < (int)(100 * dpiScale)) return false;
            if (r.Right > editorRect.Left + (int)(24 * dpiScale)) return false;
            if (r.Top < clientRect.Top - (int)(8 * dpiScale) || r.Bottom > clientRect.Bottom + (int)(8 * dpiScale)) return false;
            containerBox = r;
            return true;
        }
        catch
        {
            return false;
        }
    }

    static AutomationElement LocateSidebarScrollContainerFromRows(
        AutomationElement root,
        List<Tuple<AutomationElement, Rectangle>> seedRowPairs,
        Rectangle clientRect,
        Rectangle editorRect,
        int menuBarLineY,
        int topFixedBottom,
        int footerTop,
        float dpiScale)
    {
        if (seedRowPairs == null || seedRowPairs.Count == 0) return null;

        // Pick up to 3 vertically spaced real row buttons (top, middle, bottom)
        seedRowPairs.Sort(delegate(Tuple<AutomationElement, Rectangle> a, Tuple<AutomationElement, Rectangle> b)
        {
            return a.Item2.Top.CompareTo(b.Item2.Top);
        });
        var chosen = new List<Tuple<AutomationElement, Rectangle>>();
        var seedRects = new List<Rectangle>();
        if (seedRowPairs.Count <= 3)
        {
            for (int i = 0; i < seedRowPairs.Count; i++)
            {
                chosen.Add(seedRowPairs[i]);
                seedRects.Add(seedRowPairs[i].Item2);
            }
        }
        else
        {
            int[] picks = new[] { 0, seedRowPairs.Count / 2, seedRowPairs.Count - 1 };
            for (int i = 0; i < picks.Length; i++)
            {
                chosen.Add(seedRowPairs[picks[i]]);
                seedRects.Add(seedRowPairs[picks[i]].Item2);
            }
        }

        var candidates = new List<ScrollAncestorCandidate>();
        var candidateEls = new List<AutomationElement>();

        for (int s = 0; s < chosen.Count; s++)
        {
            AutomationElement cur = chosen[s].Item1;
            Rectangle childRect = chosen[s].Item2;
            for (int depth = 1; depth <= 18; depth++)
            {
                AutomationElement parent = null;
                try { parent = TreeWalker.RawViewWalker.GetParent(cur); }
                catch { break; }
                if (parent == null) break;
                try
                {
                    if (root != null && Automation.Compare(parent, root)) break;
                }
                catch { break; }

                Rectangle pr;
                string cl = "";
                bool hasScroll = false;
                try
                {
                    pr = Box(parent.Current.BoundingRectangle);
                    cl = parent.Current.ClassName ?? "";
                    object spObj = parent.GetCurrentPropertyValue(AutomationElement.IsScrollPatternAvailableProperty, true);
                    if (spObj is bool) hasScroll = (bool)spObj;
                }
                catch { break; }

                bool clipsOverflow = !childRect.IsEmpty && !pr.IsEmpty
                    && (childRect.Top < pr.Top - 2 || childRect.Bottom > pr.Bottom + 2 || childRect.Height > pr.Height + 6);

                if (!pr.IsEmpty && pr.Right > editorRect.Left + (int)(24 * dpiScale))
                {
                    break;
                }

                // Deduplicate ancestors across seed walks
                int existingIdx = -1;
                for (int k = 0; k < candidateEls.Count; k++)
                {
                    try
                    {
                        if (Automation.Compare(candidateEls[k], parent)) { existingIdx = k; break; }
                    }
                    catch { }
                }

                if (existingIdx >= 0)
                {
                    if (clipsOverflow) candidates[existingIdx].ClipsOverflowChild = true;
                    if (depth < candidates[existingIdx].Depth) candidates[existingIdx].Depth = depth;
                }
                else
                {
                    candidateEls.Add(parent);
                    candidates.Add(new ScrollAncestorCandidate
                    {
                        Handle = parent,
                        Bounds = pr,
                        ClassName = cl,
                        HasScrollPattern = hasScroll,
                        ClipsOverflowChild = clipsOverflow,
                        Depth = depth
                    });
                }

                cur = parent;
                if (!pr.IsEmpty) childRect = pr;
            }
        }

        var winner = SelectScrollableAncestorCandidate(
            candidates, seedRects, clientRect, editorRect, menuBarLineY, topFixedBottom, footerTop, dpiScale);
        if (winner == null) return null;

        var winEl = winner.Handle as AutomationElement;
        if (winEl != null && winner.HasScrollPattern)
        {
            SubscribeSidebarScroll(winEl);
        }
        return winEl;
    }

    static readonly object gate = new object();
    static Scene sharedScene = new Scene();
    static SidebarSnapshot sharedSidebar = new SidebarSnapshot();
    static IntPtr sharedTarget = IntPtr.Zero;
    static long sharedStampMs = 0;

    static void PublishSidebarSnapshot(SidebarSnapshot snap)
    {
        if (snap == null) return;
        lock (gate)
        {
            if(snap.LayoutEpoch!=Interlocked.Read(ref layoutEpoch) ||
              (sharedSidebar!=null&&sharedSidebar.LayoutEpoch==snap.LayoutEpoch&&sharedSidebar.Version>snap.Version))return;
            sharedSidebar = snap;
        }
        uiWake.Set();
    }

    // The sidebar exposes a status control on each working row, including background threads.
    static readonly Condition WorkStatus = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.StatusBar);
    static readonly Condition buttonType = new PropertyCondition(AutomationElement.ControlTypeProperty,ControlType.Button);
    static readonly Condition railTypes = new OrCondition(buttonType,WorkStatus);

    // One provider round-trip for bounds, labels, roles and running indicators.
    static AutomationElementCollection ReadRail(AutomationElement parent) {
        if(railQuery==null){
            railQuery=TitleQuery.Clone();
            railQuery.TreeFilter=Automation.ControlViewCondition;
            railQuery.Add(AutomationElement.ControlTypeProperty);
            railQuery.Add(AutomationElement.ClassNameProperty);
        }
        using(railQuery.Activate()){
            return parent.FindAll(TreeScope.Descendants,railTypes);
        }
    }
    // Only the selected model label in the main composer carries the mode.
    // A standalone "Persistent" tooltip is also shown before activation.
    static bool PersistentModel(string label){
        if(String.IsNullOrEmpty(label))return false;
        string text=label.TrimEnd();
        const string token="Persistent";
        int end=text.Length-token.Length;
        return end>1&&Char.IsWhiteSpace(text[end-1])&&text.EndsWith(token,StringComparison.OrdinalIgnoreCase)
            &&(text.IndexOf("GPT-",StringComparison.OrdinalIgnoreCase)>=0||text.IndexOf("Astra",StringComparison.OrdinalIgnoreCase)>=0);
    }
    static bool IsLiveStatus(string label) {
        var name=(label??"").Trim().TrimEnd('.','…').ToLowerInvariant();
        return name=="正在处理"||name=="正在执行"||name=="正在运行"||name=="正在思考"||name=="执行中"||
             name=="进行中"||name=="工作中"||name=="正在工作"||name=="运行中"||name=="working"||
             name=="thinking"||name=="in progress"||name=="running"||name=="processing";
    }
    static bool HasActivity(Rectangle r,List<Point> work){
        foreach(Point pt in work)if(r.Contains(pt))return true;
        return false;
    }
    static long refreshAfterScroll;
    static long lastHeaderSearch;
    const int WM_INPUT_LOCAL = 0x00FF;
    [StructLayout(LayoutKind.Sequential)]struct RawDevice { public ushort Page,Usage;public uint Flags;public IntPtr Target; }
    [StructLayout(LayoutKind.Sequential)]struct MouseData {
        public uint Type,Size;
        public IntPtr Device,Extra;
        public ushort Flags,Padding,Buttons,Delta;
        public uint RawButtons;public int Dx,Dy;public uint More;
    }
    [DllImport("user32.dll")]static extern bool RegisterRawInputDevices(RawDevice[] inputs,uint count,uint size);
    [DllImport("user32.dll")]static extern uint GetRawInputData(IntPtr token,uint cmd,out MouseData data,ref uint bytes,uint headerSize);
    static readonly uint MouseRecordBytes=(uint)Marshal.SizeOf(typeof(MouseData));
    static void InstallPassivePointer(IntPtr window){
        var m=new RawDevice{Page=1,Usage=2,Flags=0x100,Target=window};
        RegisterRawInputDevices(new[]{m},1,(uint)Marshal.SizeOf(typeof(RawDevice)));
    }
    // Folder transitions change the shape of the list. Only a full scan started
    // after the transition may recover rows. Scroll updates retain their scan stamp.
    static long foldReadyAt;
    int foldCut=int.MaxValue;
    bool folderPressed;
    int foldCount;
    static int FolderAt(SidebarSnapshot side,Point pt,float scale){
        if(side==null||!side.Valid||!side.SidebarClip.Contains(pt)||
           pt.X>=side.SidebarClip.Right-Math.Max(10,(int)(12*scale)))return int.MaxValue;
        foreach(var hit in side.Toggles){
            if(pt.Y<hit.Top || pt.Y>=hit.Bottom || pt.X<hit.Left-3)continue;
            if(pt.X<hit.Right || (hit.Width<side.SidebarClip.Width*.62 && pt.X<hit.Left+180*scale))
                return hit.Top;
        }
        return int.MaxValue;
    }
    void BeginFolder(Point pt){
        SidebarSnapshot side;Scene sc;
        lock(gate){side=sharedSidebar;sc=sharedScene;}
        folderPressed=false;
        if(sc==null||side==null||side.LayoutEpoch!=sc.LayoutEpoch||side.WinRect!=sc.WinRect)return;
        int y=FolderAt(side,pt,sc.DpiScale);
        if(y==int.MaxValue)return;
        folderPressed=true;foldCount++;
        foldCut=Math.Min(foldCut,y);
        Interlocked.Exchange(ref foldReadyAt,Clock.ElapsedMilliseconds+1500);
        lastSideVersion=-1;
        // Present here, in the mouse message, without waiting for a UIA scan.
        PaintRows(sc,side,Clock.Elapsed.TotalSeconds,false);
        sideTrackWake.Set();
    }
    void EndFolder(){
        folderPressed=false;sideDragActive=false;
        Interlocked.Exchange(ref foldReadyAt,Clock.ElapsedMilliseconds+275);
        Interlocked.Exchange(ref sideScrollActiveUntilMs,0);
        sideTrackWake.Set();uiWake.Set();
    }
    int VisibleRailBottom(SidebarSnapshot side){
        long notBefore=Interlocked.Read(ref foldReadyAt);
        if(notBefore>0 && side.ScanAt>=notBefore){
            Interlocked.Exchange(ref foldReadyAt,0);
            foldCut=int.MaxValue;
        }
        return foldCut;
    }


    void BeginRowSwitch(Point p){
        if(waitingForChat||!Visible||sideDragActive||folderPressed||live==null||
           Control.ModifierKeys!=Keys.None||GetAncestor(WindowFromPoint(p),2)!=activeTargetHwnd)return;
        SidebarSnapshot side;
        lock(gate)side=sharedSidebar;
        if(side==null||!side.Valid||side.LayoutEpoch!=live.LayoutEpoch||side.WinRect!=live.WinRect||
           !side.SidebarClip.Contains(p)||FolderAt(side,p,live.DpiScale)!=int.MaxValue)return;
        foreach(var row in side.Rows){
            if(row.Folder||row.Current||!row.Box.Contains(p)||row.Key==live.Title||
               p.X>=row.Box.Right-60*live.DpiScale)continue; // pin/archive buttons
            long now=Clock.ElapsedMilliseconds;
            if(!string.IsNullOrEmpty(mainHeader)&&row.Key==mainHeader)return;
            BeginSwitch(now);
            // The slower header scan confirms this click, not another navigation.
            expectHeaderUntil=now+1100;
            return;
        }
    }
    void MouseSignal(IntPtr token){
        // The system can route wheel input to a visible inactive window. A recorder
        // or the settings drawer may have focus. Only respond over our actual rail.
        bool passive=!targetInForeground;
        if(passive&&!TrackableRail(activeTargetHwnd))return;
        uint length=MouseRecordBytes;MouseData m;
        if(GetRawInputData(token,0x10000003,out m,ref length,(uint)(8+IntPtr.Size*2))==0xffffffff || m.Type!=0)return;
        int flags=m.Buttons;
        if((flags&0xc03)==0&&!sideDragging)return;
        Point p=Cursor.Position;
        var sb=cachedLayout.SidebarZone;
        if(passive){
            if((flags&0xc00)!=0&&sb.Contains(p)&&GetAncestor(WindowFromPoint(p),2)==activeTargetHwnd)
                NotifySidebarScrollActivity(false);
            return;
        }
        if((flags&0xc03)!=0)Interlocked.Exchange(ref lastUseMs,Clock.ElapsedMilliseconds);
        if((flags&0xc00)!=0){
            if(sb.Contains(p))NotifySidebarScrollActivity(false);
            else { Interlocked.Exchange(ref paperScrollUntil,Clock.ElapsedMilliseconds+330);uiWake.Set(); }
        }
        if((flags&1)!=0) {
            if(quickMenu!=null&&!quickMenu.Bounds.Contains(p))quickMenu.CloseList();
            sideDragging=sb.Contains(p);sideDownPt=p;
            if(sideDragging)BeginFolder(p);
            if(sideDragging&&p.X>=sb.Right-24)NotifySidebarScrollActivity(true);
            PulseGeometry(650);
        }
        if(sideDragging && (Math.Abs(p.Y-sideDownPt.Y)>3||Math.Abs(p.X-sideDownPt.X)>3) && !sideDragActive)
            NotifySidebarScrollActivity(true);
        if((flags&2)!=0) {
            PulseGeometry(610);
            if(sideDragging){BeginRowSwitch(p);sideDragging=false;if(folderPressed)EndFolder();else NotifySidebarClickOrDragEnd();}
            scanWake.Set();
        }
    }
    static long paperScrollUntil;
    static int RecentPlateCount { get { return Fx.Side.Count; } }
    static float RecentStrength(int rank)
    {
        return rank >= RecentPlateCount ? 0f : 1f - .56f * rank / (RecentPlateCount - 1);
    }

    static void RankSessions(List<TrackedSidebarItem> items)
    {
        items.Sort(delegate(TrackedSidebarItem left, TrackedSidebarItem right) {
            int order = right.When.CompareTo(left.When);
            return order != 0 ? order : left.LiveBox.Top.CompareTo(right.LiveBox.Top);
        });
        for (int i = 0; i < items.Count; i++) items[i].Recency = RecentStrength(i);
        items.RemoveAll(delegate(TrackedSidebarItem row) {
            return row.Recency == 0 && !row.Current && !row.Working;
        });
    }

    static SidebarSnapshot BuildAndStoreSidebarFromButtons(
        AutomationElement root,
        AutomationElementCollection buttons,
        Rectangle winRect,
        Rectangle clientRect,
        Rectangle editorRect,
        int panelLeft,
        int menuBarLineY,
        float scale,
        string activeTitle,
        long startLayoutEpoch,
        bool isScopedContainerScan,
        bool preserveOnEmpty,long scanAt,long scannedVersion,RailBasis scanOrigin)
    {
        var threadRaw = new List<Tuple<AutomationElement, Rectangle, string>>();
        var folderRaw = new List<Tuple<AutomationElement, Rectangle, string>>();
        var toggleBoxes=new List<Rectangle>();
        var navRaw = new List<Rectangle>();
        var nonRowButtons = new List<Rectangle>();

        var workingIndicators=new List<Point>();
        string selectedTitle="";
        if (buttons != null)
        {
            foreach (AutomationElement el in buttons)
            {
                if (Interlocked.Read(ref layoutEpoch) != startLayoutEpoch) return null;
                try
                {
                    if (!isScopedContainerScan && el.Cached.IsOffscreen) continue;
                    var b = Box(el.Cached.BoundingRectangle);
                    if (b.IsEmpty || b.Width < 10 || b.Height < 10) continue;
                    if(el.Cached.ControlType==ControlType.StatusBar){
                        if(IsLiveStatus(el.Cached.Name))workingIndicators.Add(new Point(b.Left+b.Width/2,b.Top+b.Height/2));
                        continue;
                    }
                    if (b.Left >= editorRect.Left - (int)(8 * scale)) continue;
                    if (b.Right < clientRect.Left || b.Left > clientRect.Right) continue;

                    string cl = el.Cached.ClassName ?? "";
                    bool isFolder = cl.Contains("group/folder-row");
                    bool isSectionToggle = cl.Contains("group/section-toggle");
                    bool isSidebarItem = cl.Contains("sidebar-item");
                    bool isThread = isSidebarItem && cl.Contains("sidebar-thread-selected") && !isFolder && !isSectionToggle;

                    if((isFolder||isSectionToggle)&&b.Height>=12&&b.Height<=96*scale)
                        toggleBoxes.Add(b);
                    if (isFolder)
                    {
                        if (IsValidRowGeometry(b, scale, true))
                        {
                            string name = (el.Cached.Name ?? "").Trim();
                            folderRaw.Add(Tuple.Create(el, b, name));
                        }
                        continue;
                    }

                    if (isThread)
                    {
                        if (IsValidRowGeometry(b, scale, false))
                        {
                            string name = (el.Cached.Name ?? "").Trim();
                            if(cl.Contains("--color-text:var(--color-text-emphasis)"))selectedTitle=name;
                            threadRaw.Add(Tuple.Create(el, b, name));
                            navRaw.Add(b);
                        }
                        continue;
                    }

                    if (isSidebarItem || isSectionToggle)
                    {
                        if (IsValidRowGeometry(b, scale, false))
                        {
                            navRaw.Add(b);
                            // Also record non-thread sidebar items (e.g. top fixed nav like New thread / Skills) for top-fixed detection
                            if (!isScopedContainerScan) nonRowButtons.Add(b);
                        }
                        continue;
                    }

                    // Non-row buttons: only consider wide controls outside scoped scroll container (ignore small checkmark/action icons!)
                    if (!isScopedContainerScan && b.Width >= (int)(60 * scale) && b.Height >= (int)(18 * scale))
                    {
                        nonRowButtons.Add(b);
                    }
                }
                catch (ElementNotAvailableException) { }
            }
        }

        // Compute top-fixed bottom & footer top from outer non-row buttons (strictly excluding buttons overlapping rows)
        int topFixedBottom = cachedTopFixedBottom;
        int footerTop = cachedFooterTop;
        if (!isScopedContainerScan)
        {
            int minRowTop = int.MaxValue;
            int maxRowBottom = int.MinValue;
            for (int i = 0; i < threadRaw.Count; i++)
            {
                if (threadRaw[i].Item2.Top < minRowTop) minRowTop = threadRaw[i].Item2.Top;
                if (threadRaw[i].Item2.Bottom > maxRowBottom) maxRowBottom = threadRaw[i].Item2.Bottom;
            }
            for (int i = 0; i < folderRaw.Count; i++)
            {
                if (folderRaw[i].Item2.Top < minRowTop) minRowTop = folderRaw[i].Item2.Top;
                if (folderRaw[i].Item2.Bottom > maxRowBottom) maxRowBottom = folderRaw[i].Item2.Bottom;
            }

            int detectedTopFixed = 0;
            int detectedFooter = 0;
            if (minRowTop < int.MaxValue)
            {
                for (int i = 0; i < nonRowButtons.Count; i++)
                {
                    Rectangle nb = nonRowButtons[i];
                    if (nb.Top >= menuBarLineY - 4 && nb.Bottom <= minRowTop + (int)(4 * scale))
                    {
                        if (nb.Bottom > detectedTopFixed) detectedTopFixed = nb.Bottom;
                    }
                    else if (nb.Top >= maxRowBottom - (int)(4 * scale) && nb.Bottom > clientRect.Bottom - (int)(110 * scale))
                    {
                        int ft = nb.Top - (int)(4 * scale);
                        if (detectedFooter == 0 || ft < detectedFooter) detectedFooter = ft;
                    }
                }
            }
            topFixedBottom = detectedTopFixed;
            footerTop = detectedFooter;
            cachedTopFixedBottom = topFixedBottom;
            cachedFooterTop = footerTop;
        }

        // Locate scrollable ancestor via RawViewWalker from real row buttons if not yet cached
        Rectangle ancestorBox = Rectangle.Empty;
        if (cachedSidebarContainer != null)
        {
            if (!IsCachedSidebarContainerValid(cachedSidebarContainer, clientRect, editorRect, scale, out ancestorBox))
            {
                cachedSidebarContainer = null;
                UnsubscribeSidebarScroll();
            }
        }

        if (cachedSidebarContainer == null && (threadRaw.Count > 0 || folderRaw.Count > 0))
        {
            var seeds = new List<Tuple<AutomationElement, Rectangle>>();
            for (int i = 0; i < threadRaw.Count; i++) seeds.Add(Tuple.Create(threadRaw[i].Item1, threadRaw[i].Item2));
            if (seeds.Count == 0)
            {
                for (int i = 0; i < folderRaw.Count; i++) seeds.Add(Tuple.Create(folderRaw[i].Item1, folderRaw[i].Item2));
            }
            var foundContainer = LocateSidebarScrollContainerFromRows(
                root, seeds, clientRect, editorRect, menuBarLineY, topFixedBottom, footerTop, scale);
            if (foundContainer != null)
            {
                cachedSidebarContainer = foundContainer;
                IsCachedSidebarContainerValid(cachedSidebarContainer, clientRect, editorRect, scale, out ancestorBox);
            }
        }

        if (!ancestorBox.IsEmpty && cachedSidebarContainer != null &&
            IsScrollOverflowClassName(cachedSidebarContainer.Current.ClassName))
        {
            topFixedBottom = ancestorBox.Top;
            footerTop = ancestorBox.Bottom;
        }
        int effectivePanelLeft = panelLeft;
        if (!ancestorBox.IsEmpty && ancestorBox.Right > effectivePanelLeft - (int)(40 * scale) && ancestorBox.Right <= editorRect.Left + (int)(12 * scale))
        {
            effectivePanelLeft = ancestorBox.Right;
        }

        if (!ancestorBox.IsEmpty && ancestorBox.Top>clientRect.Top && ancestorBox.Bottom<clientRect.Bottom)
        {
            topFixedBottom=ancestorBox.Top;
            footerTop=ancestorBox.Bottom;
        }
        Rectangle clip = ComputeSidebarClipBounds(ancestorBox, clientRect, effectivePanelLeft, menuBarLineY, topFixedBottom, footerTop, scale);
        Rectangle zone = Rectangle.FromLTRB(clientRect.Left, clientRect.Top, Math.Max(clientRect.Left + 10, effectivePanelLeft), clientRect.Bottom);

        // Preserve surviving valid rows if a mid-scroll scoped refresh momentarily returned nothing
        if (preserveOnEmpty && isScopedContainerScan && threadRaw.Count == 0 && folderRaw.Count == 0 && sideEngine.HasValidAnchors)
        {
            long keepVer = Interlocked.Increment(ref sideTrackVersion);
            return sideEngine.BuildSnapshot(keepVer, Clock.ElapsedMilliseconds);
        }

        long nowUnix = NowUnix();
        var trackedFolders = new List<TrackedSidebarItem>();
        var trackedThreads = new List<TrackedSidebarItem>();
        var allVisibleThreads = new List<TrackedSidebarItem>();
        var trackedNavs = new List<TrackedNavItem>();

        for (int i = 0; i < folderRaw.Count; i++)
        {
            Rectangle b = folderRaw[i].Item2;
            string label = folderRaw[i].Item3;
            if (!isScopedContainerScan && !IsRowIntersectingClip(b,clip,scale,true)) continue;
            long active;
            if (projects.TryGetValue(label, out active) && nowUnix - active < 86400)
            {
                trackedFolders.Add(new TrackedSidebarItem
                {
                    Handle = folderRaw[i].Item1,
                    Key = label,
                    Folder = true,
                    When = active,
                    LiveBox = b,
                    NominalHeight = b.Height,
                    IsSticky = Math.Abs(b.Top-clip.Top) <= (int)(8 * scale),
                    Alive = true
                });
            }
        }

        for (int i = 0; i < threadRaw.Count; i++)
        {
            AutomationElement el = threadRaw[i].Item1;
            Rectangle b = threadRaw[i].Item2;
            string label = threadRaw[i].Item3;
            if (!isScopedContainerScan && !IsRowIntersectingClip(b,clip,scale,false)) continue;

            long when, done;
            times.TryGetValue(label, out when);
            if (ended.TryGetValue(label, out done)) when = Math.Max(done, when);
            var item = new TrackedSidebarItem
            {
                Handle = el,
                Key = label,
                Current = label.Length>0 && label==(selectedTitle.Length>0?selectedTitle:activeTitle),
                Working = HasActivity(b,workingIndicators),
                When = when,
                LiveBox = b,
                NominalHeight = b.Height
            };
            trackedThreads.Add(item);
            if (b.IntersectsWith(clip)) allVisibleThreads.Add(item);
        }
        // Preserve a few neighbours during scroll to avoid blank slots. Rank visible
        // rows only; a recently active session far offscreen must not consume a plate.
        trackedThreads.Sort(delegate(TrackedSidebarItem x, TrackedSidebarItem y) {
            int c=y.When.CompareTo(x.When);
            return c==0 ? x.LiveBox.Top.CompareTo(y.LiveBox.Top) : c;
        });
        // A fast thumb drag can cross several viewports before the next scan.
        // Keep already-discovered row geometry; BuildSnapshot clips before ranking.
        // Build evenly spaced AnchorPool (up to 10 real visible thread rows, including non-heat rows)
        allVisibleThreads.Sort(delegate(TrackedSidebarItem a, TrackedSidebarItem b)
        {
            return a.LiveBox.Top.CompareTo(b.LiveBox.Top);
        });
        var anchorPool = new List<TrackedSidebarItem>();
        if (allVisibleThreads.Count <= 10)
        {
            anchorPool.AddRange(allVisibleThreads);
        }
        else
        {
            for (int k = 0; k < 10; k++)
            {
                int idx = (int)Math.Round(k * (allVisibleThreads.Count - 1) / 9.0);
                var item = allVisibleThreads[idx];
                if (!anchorPool.Contains(item)) anchorPool.Add(item);
            }
        }

        for (int i = 0; i < navRaw.Count; i++)
        {
            if (IsRowIntersectingClip(navRaw[i], clip, scale, false))
            {
                trackedNavs.Add(new TrackedNavItem { LiveBox = navRaw[i] });
            }
        }

        cachedSideClampOuter = ComputeSidebarClipBounds(Rectangle.Empty, clientRect, effectivePanelLeft, menuBarLineY, topFixedBottom, footerTop, scale);
        cachedSideClientRect = clientRect;
        cachedSideEditorRect = editorRect;
        cachedSideWinRect = winRect;
        cachedSidePanelLeft = effectivePanelLeft;
        cachedSideMenuBarY = menuBarLineY;
        cachedSideDpiScale = scale;
        cachedSideTitle = selectedTitle.Length>0?selectedTitle:(activeTitle??"");

        var measured=PrepareBasis(cachedSidebarContainer,clip,startLayoutEpoch);
        // Avoid combining pre-scroll row coordinates with post-scroll range metrics.
        if(scanOrigin!=null&&measured!=null&&(Math.Abs(scanOrigin.Span-measured.Span)>2||
           Math.Abs(scanOrigin.Offset-measured.Offset)>2)){
            RebindRail();
            return null;
        }
        lock(sideUiaLock){
            if(startLayoutEpoch!=Interlocked.Read(ref layoutEpoch))return null;
            // An asynchronous full scan must not replace a newer scroll position.
            if(scanAt<Interlocked.Read(ref foldReadyAt))return null;
            bool repairing=Interlocked.Read(ref repairRail)!=0;
            if(sideEngine.LayoutEpoch==startLayoutEpoch&&sideEngine.ViewportClip==clip){
                if(scannedVersion!=Interlocked.Read(ref sideTrackVersion))return null;
                if(!repairing&&IsSidebarScrollTrackingActive()&&basis!=null)return null;
            }
            sideEngine.ScanAt=scanAt;sideEngine.Toggles=toggleBoxes.ToArray();sideEngine.ToggleShift=0;
            basis=measured;
            sideEngine.ReplaceFromScan(trackedThreads, trackedFolders, anchorPool, trackedNavs, clip, zone, winRect, startLayoutEpoch, scale);
            Interlocked.Exchange(ref repairRail,0);
            if(!isScopedContainerScan&&cachedSidebarContainer!=null)RebindRail();
            long ver = Interlocked.Increment(ref sideTrackVersion);
            return sideEngine.BuildSnapshot(ver, Clock.ElapsedMilliseconds);
        }
    }

    // A freshly observed Stop control is the primary signal. A prior scan may
    // bridge a remount but must never issue a fresh lease to itself.
    static void ResolveActivity(Scene sc,Scene prev,long now,bool complete,bool steer){
        bool same=prev!=null && prev.Title==sc.Title && prev.LayoutEpoch==sc.LayoutEpoch;
        if(sc.Idle){sc.Busy=false;sc.StopRect=Rectangle.Empty;sc.LastStopMs=0;return;}
        if(sc.Busy || steer){
            sc.Busy=true;sc.LastStopMs=now;return;
        }
        if(complete){sc.Idle=true;sc.LastStopMs=0;return;}
        if(same&&prev.Busy && prev.LastStopMs>0 && now-prev.LastStopMs<720){
            sc.LastStopMs=prev.LastStopMs;sc.Busy=true;
            if(sc.EditorRect.Contains(prev.StopRect))sc.StopRect=prev.StopRect;
        }
    }

    static Rectangle ReadPrimaryTranscript(IntPtr host,Rectangle client){
        var pane=primaryTranscript;
        if(pane==null||host!=cachedUiaHwnd)return Rectangle.Empty;
        try{
            var current=pane.GetUpdatedCache(PopupQuery).Cached;
            if(current.IsOffscreen||!current.ClassName.Contains("thread-scroll-container"))return Rectangle.Empty;
            var bounds=Box(current.BoundingRectangle);
            if(bounds.Width>=160&&bounds.Height>0&&client.Contains(bounds))return bounds;
        }catch(ElementNotAvailableException){primaryTranscript=null;}
        return Rectangle.Empty;
    }

    static Scene Scan(IntPtr hwnd, Scene prevScene, long startSideEpoch, long startLayoutEpoch, bool allowSidebarScan)
    {
        var sc = new Scene();
        sc.SideEpoch = startSideEpoch;
        sc.LayoutEpoch = startLayoutEpoch;
        sc.DpiScale = GetWindowDpiScale(hwnd);

        Rectangle winRect = GetWindowScreenRect(hwnd);
        if (winRect.IsEmpty || winRect.Width < 200 || winRect.Height < 200) return sc;
        sc.WinRect = winRect;
        sc.ClientRect = GetClientScreenRect(hwnd, winRect);

        var root = AutomationElement.FromHandle(hwnd);
        if (root == null) return sc;

        Rectangle editor = LocateComposer(hwnd, root, winRect);
        Rectangle transcript = editor.IsEmpty ? ReadPrimaryTranscript(hwnd,sc.ClientRect) : Rectangle.Empty;
        if (editor.IsEmpty && transcript.IsEmpty) return sc;
        sc.EditorRect = editor;
        sc.PanelOnly = editor.IsEmpty;
        // The rail needs a horizontal boundary, never a synthetic input target.
        Rectangle anchor = sc.PanelOnly ? transcript : editor;

        ReadTimes();

        float scale = sc.DpiScale;
        Rectangle client = sc.ClientRect;

        // Abort early if layout changed mid-scan
        if (Interlocked.Read(ref layoutEpoch) != startLayoutEpoch) return null;

        bool hasSidebarSpace = anchor.Left > client.Left + (int)(150 * scale);

        // Detect top menu bar bottom ONLY once per layoutEpoch (zero repeated tree traversal!)
        int menuBarBottom = cachedMenuBarBottom;
        if (cachedMenuBarLayoutEpoch != startLayoutEpoch)
        {
            menuBarBottom = 0;
            try
            {
                var menuBar = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.MenuBar));
                if (menuBar != null && !menuBar.Current.IsOffscreen)
                {
                    var mb = Box(menuBar.Current.BoundingRectangle);
                    if (!mb.IsEmpty && mb.Top >= client.Top - 4 && mb.Bottom < client.Top + (int)(60 * scale))
                    {
                        menuBarBottom = mb.Bottom;
                    }
                }
            }
            catch { }
            cachedMenuBarBottom = menuBarBottom;
            cachedMenuBarLayoutEpoch = startLayoutEpoch;
        }

        bool composerRead=false,actionPresent=false,steer=false;
        // 1) Scan composer controls (scoped strictly to cachedComposer -> skips entire chat history!)
        if (!sc.PanelOnly && cachedComposer != null)
        {
            try
            {
                var compButtons = ReadRail(cachedComposer);composerRead=true;
                foreach (AutomationElement el in compButtons)
                {
                    try
                    {
                        if (el.Cached.ControlType!=ControlType.Button || el.Cached.IsOffscreen) continue;
                        var b = Box(el.Cached.BoundingRectangle);
                        if (b.IsEmpty || b.Width < 12 || b.Height < 12) continue;
                        if (editor.Contains(b) && b.Bottom > editor.Bottom - (int)(56 * scale))
                        {
                            string name=(el.Cached.Name??"").Trim();
                            string word=name.ToLowerInvariant();
                            bool primary=b.Right>=editor.Right-(int)(34*scale);
                            if(primary)actionPresent=true;
                            if(primary && (word=="stop"||word.StartsWith("stop ")||word.StartsWith("停止")||word=="中止生成")){
                                sc.Busy=true;sc.StopRect=b;
                            }
                            else if(primary && (word=="引导"||word=="steer"||word=="steer turn")){
                                steer=true;sc.StopRect=b;
                            }
                            else if(primary && (word.StartsWith("发送")||word=="send"||word.StartsWith("send ")||word.StartsWith("提交")||word=="submit")){
                                sc.Idle=true;
                            }
                            if (!sc.Persistent&&(word.Contains("gpt-")||word.Contains("astra")||name.Contains("模型")||word.Contains("model")))
                            {
                                sc.ModelRect=b;effortButton=el;
                                sc.Persistent=PersistentModel(name);sc.LevelStamp=Clock.ElapsedMilliseconds;
                                int detectedEffort = PowerLevel(name);
                                if (detectedEffort!=0) {sc.Effort=detectedEffort;sc.LevelStamp=Clock.ElapsedMilliseconds;}
                            }
                        }
                    }
                    catch (ElementNotAvailableException) { }
                }
            }
            catch (ElementNotAvailableException) { cachedComposer = null; }
        }

        // 2) Fast path O(1) header check via cached header element or its narrow parent container
        int sidebarRightEstimate = hasSidebarSpace ? anchor.Left - (int)(10 * scale) : client.Left;
        AutomationElementCollection rootButtons = null;
        if(!sc.PanelOnly){
            transcript=ReadBox(threadPane);
            if(!transcript.Contains(editor)){sc.EditorRect=Rectangle.Empty;return sc;}
        }
        int titleMin=transcript.Left-3;
        int titleMax=transcript.IsEmpty?client.Right:transcript.Right+3;
        int titleBottom=transcript.IsEmpty?client.Top+(int)(125*scale):transcript.Top+3;
        bool headerFound = false;
        if (cachedHeaderElement != null)
        {
            try
            {
                var header=cachedHeaderElement.GetUpdatedCache(TitleQuery).Cached;
                if (!header.IsOffscreen)
                {
                    var hb = Box(header.BoundingRectangle);
                    if (!hb.IsEmpty && hb.Top < client.Top + (int)(135 * scale) && hb.Width > (int)(110 * scale)
                        && hb.Bottom<=titleBottom && hb.Left >= titleMin && hb.Right <= titleMax
                        && hb.Height < (int)(76 * scale))
                    {
                        sc.Title = (header.Name ?? "").Trim();
                        sc.HeaderRect = hb;
                        headerFound = true;
                    }
                }
            }
            catch (ElementNotAvailableException)
            {
                cachedHeaderElement = null;
            }
        }

        if (!headerFound && cachedHeaderParent != null)
        {
            try
            {
                AutomationElementCollection hdrButtons;
                using(TitleQuery.Activate())hdrButtons=cachedHeaderParent.FindAll(TreeScope.Descendants,buttonType);
                foreach (AutomationElement el in hdrButtons)
                {
                    try
                    {
                        if (el.Cached.IsOffscreen) continue;
                        var b = Box(el.Cached.BoundingRectangle);
                        if (b.IsEmpty || b.Width < (int)(110 * scale) || b.Height < 12) continue;
                        if (b.Top < client.Top + (int)(135 * scale)
                            && b.Bottom<=titleBottom && b.Left >= titleMin && b.Right <= titleMax
                            && b.Height < (int)(76 * scale))
                        {
                            if (sc.HeaderRect.IsEmpty || b.Width > sc.HeaderRect.Width)
                            {
                                sc.Title = (el.Cached.Name ?? "").Trim();
                                sc.HeaderRect = b;
                                cachedHeaderElement = el;
                                headerFound = true;
                            }
                        }
                    }
                    catch (ElementNotAvailableException) { }
                }
            }
            catch (ElementNotAvailableException) { cachedHeaderParent = null; }
        }

        bool needColdSidebarButtons = allowSidebarScan && hasSidebarSpace && cachedSidebarContainer == null;
        if (needColdSidebarButtons || (!headerFound && Clock.ElapsedMilliseconds>lastHeaderSearch))
        {
            try
            {
                rootButtons = ReadRail(root); lastHeaderSearch=Clock.ElapsedMilliseconds+8000;
            }
            catch { }
        }

        if (!headerFound && rootButtons != null)
        {
            foreach (AutomationElement el in rootButtons)
            {
                try
                {
                    if (el.Cached.ControlType!=ControlType.Button || el.Cached.IsOffscreen) continue;
                    var b = Box(el.Cached.BoundingRectangle);
                    if (b.IsEmpty || b.Width < 80 || b.Height < 12) continue;
                    if (b.Top < client.Top + (int)(135 * scale) && b.Width > (int)(110 * scale)
                        && b.Bottom<=titleBottom && b.Left >= titleMin && b.Right <= titleMax
                        && b.Height < (int)(76 * scale))
                    {
                        if (sc.HeaderRect.IsEmpty || b.Width > sc.HeaderRect.Width)
                        {
                            sc.Title = (el.Cached.Name ?? "").Trim();
                            sc.HeaderRect = b;
                            cachedHeaderElement = el;
                            try { cachedHeaderParent = TreeWalker.RawViewWalker.GetParent(el); } catch { }
                        }
                    }
                }
                catch (ElementNotAvailableException) { }
            }
        }

        if(!headerFound && hasSidebarSpace && cachedSideWinRect==winRect)
            sc.Title=cachedSideTitle??"";
        bool completeControls=composerRead && !sc.ModelRect.IsEmpty && actionPresent;
        ResolveActivity(sc,prevScene,Clock.ElapsedMilliseconds,completeControls,steer);
        if (prevScene != null && sc.Title.Length > 0 && prevScene.Title == sc.Title && prevScene.Busy && !sc.Busy && sc.Idle)
        {
            ended[sc.Title] = NowUnix();
        }
        ended.TryGetValue(sc.Title, out sc.FinishUnix);
        if(prevScene!=null && !String.IsNullOrEmpty(sc.Title) && sc.Title!=prevScene.Title) {
            allowSidebarScan=true;
            Interlocked.Exchange(ref sideRefreshRequested,1);
            sideTrackWake.Set();
        }
        if (sc.Busy)
        {
            bool sameRun = prevScene!=null && prevScene.Busy && sc.Title==prevScene.Title;
            sc.Started = sameRun ? prevScene.Started : Clock.Elapsed.TotalSeconds;
            if (sc.Effort==0 && sameRun&&!sc.Persistent) sc.Effort = prevScene.Effort;
            if(sameRun&&sc.ModelRect.IsEmpty)sc.Persistent=prevScene.Persistent;
        }

        // Compute chat panel rect & top chrome geometry before sidebar clip refinement
        Rectangle sbBox=Rectangle.Empty;
        {
            if (cachedSidebarContainer != null && IsCachedSidebarContainerValid(cachedSidebarContainer, client, anchor, scale, out sbBox))
            {
                if (sbBox.Right > sidebarRightEstimate - (int)(40 * scale) && sbBox.Right <= anchor.Left + (int)(12 * scale))
                {
                    sidebarRightEstimate = sbBox.Right;
                }
            }
        }

        int panelLeft = hasSidebarSpace ? Math.Max(client.Left, Math.Min(anchor.Left - (int)(10 * scale), sidebarRightEstimate)) : client.Left;
        sc.ChatPanelRect = Rectangle.FromLTRB(panelLeft, client.Top, client.Right, client.Bottom);
        ComputeTopChromeGeometry(sc, menuBarBottom);

        int panelTop = sc.HeaderLineY > 0 ? sc.HeaderLineY + (int)(2 * scale) : (sc.MenuBarLineY > 0 ? sc.MenuBarLineY + (int)(2 * scale) : client.Top);
        if (panelTop < client.Bottom - (int)(60 * scale))
        {
            sc.ChatPanelRect = Rectangle.FromLTRB(panelLeft, panelTop, client.Right, client.Bottom);
        }

        ApplyMainPanel(sc,transcript);
        // Sidebar zone for lightweight mouse wheel hit-testing
        if (hasSidebarSpace)
        {
            sc.SidebarZone = Rectangle.FromLTRB(client.Left, client.Top, Math.Max(client.Left + 10, panelLeft), client.Bottom);
        }

        // 3) Discover and reconcile rows outside the high-rate tracking loop.
        if (allowSidebarScan && hasSidebarSpace)
        {
            SidebarSnapshot sideSnap = null;
            long scanAt=Clock.ElapsedMilliseconds;
            long scannedVersion=Interlocked.Read(ref sideTrackVersion);
            var scope=cachedSidebarContainer;
            var scanOrigin=scope==null?null:PrepareBasis(scope,sbBox,startLayoutEpoch);
            {
                AutomationElementCollection sideButtons = null;
                bool isScoped = false;
                if (cachedSidebarContainer != null)
                {
                    try
                    {
                        sideButtons = ReadRail(scope);
                        isScoped = true;
                    }
                    catch (ElementNotAvailableException)
                    {
                        cachedSidebarContainer = null;
                        UnsubscribeSidebarScroll();
                    }
                }
                if (sideButtons == null)
                {
                    if (rootButtons == null)
                    {
                        try { rootButtons = ReadRail(root); lastHeaderSearch=Clock.ElapsedMilliseconds+8000; }
                        catch { }
                    }
                    sideButtons = rootButtons;
                    isScoped = false;
                }

                if (sideButtons!=null && (!isScoped||scope==cachedSidebarContainer) &&
                    Interlocked.Read(ref layoutEpoch)==startLayoutEpoch)
                {
                    sideSnap = BuildAndStoreSidebarFromButtons(
                        root,
                        sideButtons,
                        winRect,
                        client,
                        anchor,
                        panelLeft,
                        sc.MenuBarLineY,
                        scale,
                        sc.Title,
                        startLayoutEpoch,
                        isScoped,
                        false,scanAt,scannedVersion,scanOrigin);
                }
            }

            Rectangle endWinRect = GetWindowScreenRect(hwnd);
            if (sideSnap != null && sideSnap.Valid
                && endWinRect == winRect
                && Interlocked.Read(ref layoutEpoch) == startLayoutEpoch)
            {
                if(!headerFound && !string.IsNullOrEmpty(cachedSideTitle) && sc.Title!=cachedSideTitle){
                    sc.Title=cachedSideTitle;
                    if(sc.Busy)sc.Started=Clock.Elapsed.TotalSeconds;
                }
                sc.SidebarClip = sideSnap.SidebarClip;
                sc.SidebarZone = sideSnap.SidebarZone;
                sc.SidebarUnion = sideSnap.SidebarUnion;
                sc.Nav = sideSnap.Nav;
                sc.Rows = sideSnap.Rows;
                sc.SidebarValid = true;
                PublishSidebarSnapshot(sideSnap);
            }
        }
        else if (hasSidebarSpace)
        {
            // Keep cachedSideTitle synced for live scroll tracking thread even while scrolling
            lock (sideUiaLock)
            {
                if (!string.IsNullOrEmpty(sc.Title)) cachedSideTitle = sc.Title;
            }
            SidebarSnapshot existingSide;
            lock (gate) { existingSide = sharedSidebar; }
            if (existingSide != null && existingSide.Valid
                && existingSide.LayoutEpoch == startLayoutEpoch
                && existingSide.WinRect == winRect)
            {
                sc.SidebarClip = existingSide.SidebarClip;
                if (!existingSide.SidebarZone.IsEmpty) sc.SidebarZone = existingSide.SidebarZone;
                sc.SidebarUnion = existingSide.SidebarUnion;
                sc.Nav = existingSide.Nav;
                sc.Rows = existingSide.Rows;
                sc.SidebarValid = true;
            }
        }

        return sc;
    }
}
