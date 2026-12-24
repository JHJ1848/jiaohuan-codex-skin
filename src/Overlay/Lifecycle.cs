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
    static volatile bool animationsPaused;
    long railResumeAt;
    static string AnimationStateFile{get{return Path.Combine(Path.GetDirectoryName(EffectsFile),"animations.txt");}}
    ToolStripMenuItem pauseItem;
    void ToggleAnimations(){
        SetAnimationsPaused(!animationsPaused);
        try{
            Directory.CreateDirectory(Path.GetDirectoryName(AnimationStateFile));
            File.WriteAllText(AnimationStateFile,animationsPaused?"paused":"playing");
        }catch(IOException){NotifyPauseSaveFailure();}
        catch(UnauthorizedAccessException){NotifyPauseSaveFailure();}
    }
    void NotifyPauseSaveFailure(){
        if(tray!=null)tray.ShowBalloonTip(3000,Skin.Name,"动画开关仅本次生效，无法写入本地设置。",ToolTipIcon.Warning);
    }
    void SetAnimationsPaused(bool paused){
        animationsPaused=paused;
        if(pauseItem!=null)pauseItem.Text=paused?"恢复全局动画":"暂停全局动画";
        if(quickMenu!=null)quickMenu.Invalidate();
        switchMidpoint=expectHeaderUntil=0;
        PreparePanes();
        composerFade.Reset();
        foreach(var pane in returningPanes)pane.Fade.Reset();
        lock(paperLock){paperGoal=null;paperReady=null;lastPaperPaint=previousPaperPaint=null;}
        irisPane.HideSafe();sideFirePane.HideSafe();dustPane.HideSafe();
        lastSideVersion=-1;lastSideFire=lastTopDrawSec=lastPaperDispatch=-1;
        pausedConfig=null;frameCount=0;previousSubmission=0;
        if(paused)sidePane.HideSafe();
        else{
            // The native list may have moved while its overlay was paused.
            railResumeAt=Clock.ElapsedMilliseconds;
            RebindRail();
            irisPane.Fade.Arm(railResumeAt);sideFirePane.Fade.Arm(railResumeAt);
        }
        uiWake.Set();sideTrackWake.Set();followWake.Set();scanWake.Set();
    }
    Arc()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = false;
        mainHwnd = Handle;

        WarmInkFire();
        irisPane.Blend=0x01000000 | (Pigment<<16);
        if (Skin.LocalArt) new Thread(PaperWorker){IsBackground=true,Name="InkBase"}.Start();
        if (Skin.LocalArt) ThreadPool.QueueUserWorkItem(delegate {LoadIris();});
        Interlocked.Exchange(ref lastUseMs,Clock.ElapsedMilliseconds);
        BuildTray();
        try{ ApplyFx(LoadFx(EffectsFile)); }
        catch{ tray.ShowBalloonTip(4000,"特效设置","设置文件读取失败，已保留文件并使用默认值。",ToolTipIcon.Warning); }
        quickMenu=new PhraseMenu(this);
        try{if(File.Exists(AnimationStateFile)&&File.ReadAllText(AnimationStateFile)=="paused")SetAnimationsPaused(true);}
        catch(IOException){NotifyPauseSaveFailure();}
        catch(UnauthorizedAccessException){NotifyPauseSaveFailure();}
        InstallHooks();

        Application.ApplicationExit += delegate { CleanupAll(); };

        new Thread(FollowLoop) { IsBackground=true, Name="ArcFollow" }.Start();
        new Thread(PopupLoop) { IsBackground=true, Name="ArcOcclusion" }.Start();
        new Thread(WatchLoop) { IsBackground = true, Name = "ArcWatch" }.Start();
        new Thread(SideTrackLoop) { IsBackground = true, Name = "ArcSideTrack" }.Start();
        new Thread(RenderLoop) { IsBackground = true, Name = "ArcRender" }.Start();
    }

    void BuildTray()
    {
        var menu = new ContextMenuStrip();
        menu.Items.Add("特效设置",null,delegate{ ShowSettings(); });
        pauseItem=new ToolStripMenuItem("暂停全局动画",null,delegate{ToggleAnimations();});
        menu.Items.Add(pauseItem);
        menu.Items.Add(new ToolStripSeparator());

        miPlateToggle = new ToolStripMenuItem("输入框烟玻璃", null, delegate
        {
            composerGlassEnabled = !composerGlassEnabled;
            if (composerGlassEnabled && composerPlatePercent <= 0) composerPlatePercent = 45;
            SyncTrayChecks();
            uiWake.Set();
        });

        miPlate0 = new ToolStripMenuItem("关闭烟玻璃", null, delegate { SetComposerPlateLevel(0); });
        miPlate25 = new ToolStripMenuItem("轻透 · 25%", null, delegate { SetComposerPlateLevel(25); });
        miPlate45 = new ToolStripMenuItem("标准 · 45%", null, delegate { SetComposerPlateLevel(45); });
        miPlate65 = new ToolStripMenuItem("深色 · 65%", null, delegate { SetComposerPlateLevel(65); });

        miOxideToggle = new ToolStripMenuItem("输入框边缘锈迹", null, delegate
        {
            composerOxideEnabled = !composerOxideEnabled;
            SyncTrayChecks();
            uiWake.Set();
        });

        miTopChromeToggle = new ToolStripMenuItem("顶部双线流光", null, delegate
        {
            topChromeEnabled = !topChromeEnabled;
            if (!topChromeEnabled) topPane.HideSafe();
            SyncTrayChecks();
            uiWake.Set();
        });

        menu.Items.Add(miPlateToggle);
        menu.Items.Add(miPlate0);
        menu.Items.Add(miPlate25);
        menu.Items.Add(miPlate45);
        menu.Items.Add(miPlate65);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add(miOxideToggle);
        menu.Items.Add(miTopChromeToggle);
        var eyeButton=eyeItem=new ToolStripMenuItem("会话背景"){Checked=true,CheckOnClick=true};
        eyeButton.Click+=delegate{ irisEnabled=eyeButton.Checked;SyncTrayChecks(); if(!irisEnabled){paperGoal=null;paperReady=null;irisPane.HideSafe();}uiWake.Set(); };
        if (Skin.LocalArt) menu.Items.Add(eyeButton);
        menu.Items.Add(new ToolStripSeparator());
        menu.Items.Add("退出" + Skin.Name, null, delegate { Application.Exit(); });

        tray = new NotifyIcon
        {
            Icon = SystemIcons.Application,
            Visible = true,
            Text = "Codex · " + Skin.Name + " (输入框底板)",
            ContextMenuStrip = menu
        };
        SyncTrayChecks();
    }

    void SetComposerPlateLevel(int pct)
    {
        if (pct <= 0)
        {
            composerGlassEnabled = false;
            composerPlatePercent = 0;
        }
        else
        {
            composerGlassEnabled = true;
            composerPlatePercent = pct;
        }
        SyncTrayChecks();
        uiWake.Set();
    }

    void SyncTrayChecks(bool fromTray=true)
    {
        if (miPlateToggle == null) return;
        miPlateToggle.Checked = composerGlassEnabled && composerPlatePercent > 0;
        miPlate0.Checked = !composerGlassEnabled || composerPlatePercent == 0;
        miPlate25.Checked = composerGlassEnabled && composerPlatePercent == 25;
        miPlate45.Checked = composerGlassEnabled && composerPlatePercent == 45;
        miPlate65.Checked = composerGlassEnabled && composerPlatePercent == 65;
        miOxideToggle.Checked = composerOxideEnabled;
        miTopChromeToggle.Checked = topChromeEnabled;
        if(!fromTray)return;
        var cfg=Fx.Copy();
        cfg.Top.On=topChromeEnabled;
        if(Skin.LocalArt)cfg.Eye.On=irisEnabled;
        cfg.Glass.On=composerGlassEnabled||composerOxideEnabled;
        cfg.Glass.Bright=composerGlassEnabled?composerPlatePercent*.01f:0;
        cfg.Glass.Glow=composerOxideEnabled?(cfg.Glass.Glow>0?cfg.Glass.Glow:1):0;
        Fx=cfg;
    }

    // ===================== Lightweight Foreground-Only Event Hooks (Zero Keyboard Hook, Zero Input Logging) =====================
    void InstallHooks()
    {
        winEventProc = OnWinEvent;
        uint flags = WINEVENT_OUTOFCONTEXT | WINEVENT_SKIPOWNPROCESS;
        winEventFg = SetWinEventHook(EVENT_SYSTEM_FOREGROUND, EVENT_SYSTEM_FOREGROUND, IntPtr.Zero, winEventProc, 0, 0, flags);
        winEventMove = SetWinEventHook(EVENT_SYSTEM_MOVESIZESTART, EVENT_SYSTEM_MINIMIZEEND, IntPtr.Zero, winEventProc, 0, 0, flags);
        winEventLoc = SetWinEventHook(EVENT_OBJECT_LOCATIONCHANGE, EVENT_OBJECT_LOCATIONCHANGE, IntPtr.Zero, winEventProc, 0, 0, flags);

        InstallPassivePointer(mainHwnd);
    }

    // Move visible sibling windows in one compositor transaction. Keep their
    // existing surfaces, alpha and clip regions until the new layout is ready.
    [DllImport("user32.dll")] static extern IntPtr BeginDeferWindowPos(int count);
    [DllImport("user32.dll")] static extern IntPtr DeferWindowPos(IntPtr batch,IntPtr h,IntPtr after,int x,int y,int w,int ht,uint flags);
    [DllImport("user32.dll")] static extern bool EndDeferWindowPos(IntPtr batch);
    sealed class WindowMotion {
        public IntPtr Host;
        public Rectangle Origin,Current;
        public IntPtr[] Handles;
        public Point[] Offsets;
        public int Count;
        public long At;
        public bool FadingOut;
        public int LastAlpha=-1;
        public WindowMotion(IntPtr host,Rectangle origin,Form[] layers){
            Host=host;Origin=Current=origin;
            Handles=new IntPtr[layers.Length];Offsets=new Point[layers.Length];
            foreach(var layer in layers){
                if(layer==null||layer.IsDisposed||!layer.IsHandleCreated||!layer.Visible)continue;
                var box=GetWindowScreenRect(layer.Handle);if(box.IsEmpty)continue;
                Handles[Count]=layer.Handle;
                Offsets[Count++]=new Point(box.Left-origin.Left,box.Top-origin.Top);
            }
        }
        public bool Move(Rectangle target){
            if(target.Size!=Origin.Size||Count==0)return false;
            if(target==Current)return true;
            const uint flags=1|4|16|0x200; // position only, keep activation, sizes and z-order
            IntPtr batch=BeginDeferWindowPos(Count);
            for(int i=0;i<Count && batch!=IntPtr.Zero;i++)
                batch=DeferWindowPos(batch,Handles[i],IntPtr.Zero,target.X+Offsets[i].X,target.Y+Offsets[i].Y,0,0,flags);
            if(batch==IntPtr.Zero||!EndDeferWindowPos(batch)){
                for(int i=0;i<Count;i++)if(!SetWindowPos(Handles[i],IntPtr.Zero,target.X+Offsets[i].X,target.Y+Offsets[i].Y,0,0,flags))return false;
            }
            Current=target;At=Clock.ElapsedMilliseconds;return true;
        }
    }
    WindowMotion motion;
    bool nativeDrag;
    long eyeCarryUntil,dragFinishAt,dragSteps;
    double lastDragDraw;
    // Once per gesture, not once per location event. Keep moving the real layers
    // even after they reach zero so short drags can reverse without a position jump.
    void SetDragFade(bool moving){
        if(animationsPaused||motion==null||motion.FadingOut==moving||waitingForChat)return;
        motion.FadingOut=moving;
        switchMidpoint=0;
        long now=Clock.ElapsedMilliseconds;
        PreparePanes();
        composerFade.To(now,moving?0:255);
        foreach(var pane in returningPanes){
            if(pane.Visible)pane.Fade.To(now,moving?0:255);
            else if(!moving)pane.Fade.Arm(now);
        }
        uiWake.Set();
    }
    void ReleaseMotion(bool sync){
        SetDragFade(false);
        isMoveSizing=false;
        if(sync && motion!=null){
            dragFinishAt=Clock.ElapsedMilliseconds;
            Interlocked.Exchange(ref refreshAfterScroll,1);
            Interlocked.Exchange(ref sideScrollActiveUntilMs,0);
            sideDragActive=false;sideDragging=false;
            scanWake.Set();PulseGeometry(750);uiWake.Set();
        }else {motion=null;dragFinishAt=0;}
    }
    bool MoveLayers(IntPtr host,Rectangle rect){
        if(leavingChat){
            if(host!=lastGoodHost||live==null||rect!=live.WinRect)HideAllOverlays();
            return false;
        }
        if(host==IntPtr.Zero||host!=activeTargetHwnd||rect.Width<200||rect.Height<200||!HostVisible(host)){
            ReleaseMotion(false);return false;
        }
        if(motion==null){
            if(live==null||live.EditorRect.IsEmpty||live.WinRect.Size!=rect.Size||
               live.WinRect==rect||!Visible||live.LayoutEpoch!=Interlocked.Read(ref layoutEpoch))return false;
            motion=new WindowMotion(host,live.WinRect,new Form[]{this,sidePane,sideFirePane,topPane,irisPane,dustPane,quickMenu});
            isMoveSizing=true;dragFinishAt=0;frameCount=0;paperGoal=null;
            followWake.Set();uiWake.Set();
        }
        if(motion.Host!=host||motion.Origin.Size!=rect.Size||Math.Abs(GetWindowDpiScale(host)-live.DpiScale)>.001f){
            ReleaseMotion(false);scanWake.Set();PulseGeometry(650);return false;
        }
        if(motion.Current!=rect){
            if(!motion.Move(rect)){ReleaseMotion(false);return false;}
            if(isMoveSizing)SetDragFade(true);
            dragSteps++;
        }
        return true;
    }
    bool DrawMotion(IntPtr host,Scene fresh,SidebarSnapshot rail){
        var m=motion;
        if(m==null)return false;
        if(host!=m.Host||!MoveLayers(host,GetWindowScreenRect(host))){ReleaseMotion(false);return false;}
        long now=Clock.ElapsedMilliseconds;
        // Some title-bar implementations report only location changes.
        if(isMoveSizing && now-m.At>=(nativeDrag?360:88) && GetAsyncKeyState(1)>=0){
            nativeDrag=false;ReleaseMotion(true);
        }
        if(!isMoveSizing){
            var pin=position;
            bool aligned=fresh!=null && fresh.WinRect==m.Current && !fresh.EditorRect.IsEmpty &&
                pin!=null&&pin.Host==host&&pin.Window==m.Current&&pin.BodyBox==fresh.EditorRect&&
                (!sidePane.Visible||(rail!=null&&rail.Valid&&rail.WinRect==m.Current));
            if(aligned || now-dragFinishAt>850){
                if(irisPane.Visible && !lastEyeBox.IsEmpty){
                    lastEyeBox=GetWindowScreenRect(irisPane.Handle);
                    eyeCarryUntil=now+420;lastPaperDispatch=-1;
                }
                lastSideVersion=-1;lastTopDrawSec=-1;lastSideFire=-1;
                motion=null;stackDirty=true;frameCount=0;return false;
            }
        }
        targetFrameIntervalMs=animationsPaused?33:8;
        if(quickMenu!=null)quickMenu.FadeAway();
        if(animationsPaused)return true;
        double t=Clock.Elapsed.TotalSeconds;
        int alpha=composerFade.Alpha;
        bool redraw=lastComposer==null || (alpha>0&&t-lastDragDraw>=.015);
        if((alpha!=m.LastAlpha||redraw) && Visible && live!=null){
            // Between animation frames, submit only the new constant alpha.
            var surface=lastComposer;
            if(redraw){
                lastDragDraw=t;
                AdvanceFire(live,t);
                RenderComposerInto(composerSurface,live,t);
                surface=composerSurface;
            }
            var pt=new Point(live.EditorRect.X-L+m.Current.X-m.Origin.X,live.EditorRect.Y-T+m.Current.Y-m.Origin.Y);
            var sz=new Size(surface.Width,surface.Height);
            var zero=Point.Empty;int blend=composerFade.Apply(BLEND_PREMUL_255);
            if(UpdateLayeredWindow(Handle,IntPtr.Zero,ref pt,ref sz,surface.Hdc,ref zero,0,ref blend,ULW_ALPHA)){
                lastComposer=surface;m.LastAlpha=alpha;
            }
        }
        return true;
    }


    void OnWinEvent(IntPtr hook, uint evt, IntPtr hwnd, int idObject, int idChild, uint thread, uint time)
    {
        if (evt == EVENT_SYSTEM_FOREGROUND) {
            if (IsTargetCodexWindow(hwnd)) {
                if(hwnd!=activeTargetHwnd){activeTargetHwnd=hwnd;InvalidateLayout(0);}
                targetInForeground=true;PulseGeometry(750);
            } else { targetInForeground=false;if(folderPressed)EndFolder();sideDragging=false;sideDragActive=false; }
            stackDirty=true;scanWake.Set();sideTrackWake.Set();uiWake.Set();
            if (HostVisible(activeTargetHwnd)) ArrangePanes(activeTargetHwnd);
            return;
        }
        IntPtr tgt = activeTargetHwnd;
        if (tgt == IntPtr.Zero || hwnd != tgt) return;

        if (evt == EVENT_SYSTEM_MOVESIZESTART)
        {
            nativeDrag=true;PulseGeometry(1200);
            if(motion!=null)isMoveSizing=true;
            MoveLayers(tgt,GetWindowScreenRect(tgt));
        }
        else if (evt == EVENT_SYSTEM_MOVESIZEEND)
        {
            nativeDrag=false;
            MoveLayers(tgt,GetWindowScreenRect(tgt));
            ReleaseMotion(true);PulseGeometry(600);scanWake.Set();
            uiWake.Set();
        }
        else if (evt == EVENT_SYSTEM_MINIMIZESTART)
        {
            targetInForeground = false; sideDragging=false;sideDragActive = false;
            if (mainHwnd != IntPtr.Zero) PostMessage(mainHwnd, WM_APP_HIDE_ALL, IntPtr.Zero, IntPtr.Zero);
        }
        else if (evt == EVENT_SYSTEM_MINIMIZEEND)
        {
            if (GetForegroundWindow() == tgt) targetInForeground = true;
            InvalidateLayout(MoveSettleMs);
            uiWake.Set();
        }
        else if (evt == EVENT_SYSTEM_SCROLLINGSTART || evt == EVENT_SYSTEM_SCROLLINGEND)
        {
            if (evt == EVENT_SYSTEM_SCROLLINGEND) NotifySidebarClickOrDragEnd(); else NotifySidebarScrollActivity(false);
        }
        else if (evt == EVENT_OBJECT_LOCATIONCHANGE && idObject == 0 && idChild == 0)
        {
            Rectangle nr = GetWindowScreenRect(tgt);
            var snap = cachedLayout;
            if (motion!=null || nr != snap.WinRect)
            {
                if(MoveLayers(tgt,nr))return;
                cachedLayout = new LayoutSnapshot(snap.SidebarZone, nr);
                PulseGeometry(550);scanWake.Set();
            }
        }
    }

    protected override void WndProc(ref Message m)
    {
        if(m.Msg==WM_INPUT_LOCAL){MouseSignal(m.LParam);base.WndProc(ref m);return;}
        if(m.Msg==WM_SIDE_READY){ApplySideNow();return;}
        if(m.Msg==WM_HALO_READY){HaloReady();return;}
        if(m.Msg==WM_ARC_FOLLOW){ QuickPin();if(motion==null){ArrangePanes(activeTargetHwnd);ApplyMasks();}return; }
        if(m.Msg==WM_ARC_MASK){if(motion==null)ApplyMasks();return;}
        if (m.Msg == WM_APP_HIDE_ALL)
        {
            HideAllOverlays();
            return;
        }
        if (m.Msg == WM_APP_WAKE_UI)
        {
            uiWake.Set();
            return;
        }
        base.WndProc(ref m);
    }

    void HideAllOverlays()
    {
        waitingForChat=true;leavingChat=false;lastComposer=null;
        switchMidpoint=expectHeaderUntil=0;mainHeader="";
        nativeDrag=false;ReleaseMotion(false);eyeCarryUntil=0;
        if(quickMenu!=null&&!quickMenu.IsDisposed)quickMenu.Hide();
        paperGoal=null;paperReady=null;lastPaperPaint=previousPaperPaint=null;
        irisPane.HideSafe();
        dustPane.HideSafe();
        sideFirePane.HideSafe();
        sidePane.HideSafe();
        topPane.HideSafe();
        if (Visible) Hide();
        if (timerHighRes)
        {
            timeEndPeriod(1);
            timerHighRes = false;
        }
        frameCount = 0;
    }

    void CleanupAll()
    {
        running = false;
        scanWake.Set();
        sideTrackWake.Set();
        uiWake.Set();


        if (winEventFg != IntPtr.Zero) { UnhookWinEvent(winEventFg); winEventFg = IntPtr.Zero; }
        if (winEventMove != IntPtr.Zero) { UnhookWinEvent(winEventMove); winEventMove = IntPtr.Zero; }
        if (winEventLoc != IntPtr.Zero) { UnhookWinEvent(winEventLoc); winEventLoc = IntPtr.Zero; }

        ClearUiaCache();

        try { paperWake.Set();irisPane.Dispose(); } catch { }
        try { dustPane.Dispose(); } catch { }
        try { if(quickMenu!=null)quickMenu.Dispose(); } catch { }
        try { sideFirePane.Dispose(); } catch { }
        try { sidePane.Dispose(); } catch { }
        try { topPane.Dispose(); } catch { }
        try { quickSurf.Dispose();composerSurface.Dispose(); } catch { }
        try { if(InkAtlas!=null)InkAtlas.Dispose();composerFire.Dispose();accountFire.Dispose();
            if(railTiles!=null)foreach(var item in railTiles)if(item!=null && item.Image!=null)item.Image.Dispose();
        } catch { }
        try { ComposerOxideTexture.Dispose(); } catch { }
        try { if (tray != null) tray.Dispose(); } catch { }

        if (timerHighRes)
        {
            timeEndPeriod(1);
            timerHighRes = false;
        }
    }
}
