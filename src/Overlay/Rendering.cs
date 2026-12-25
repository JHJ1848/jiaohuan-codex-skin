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
    // ===================== High-FPS Adaptive Render Loop =====================
    void RenderLoop()
    {
        double nextMs = 0;
        var budget=new FrameBudget();
        Action render=TickFrame;
        using(var frameTimer=new TickWait())
        while (running && !IsDisposed)
        {
            double started=Clock.Elapsed.TotalMilliseconds;
            try
            {
                Invoke(render);
            }
            catch (ObjectDisposedException) { return; }
            catch (InvalidOperationException) { return; }

            // Include the cost of UI dispatch. Keep some headroom for input, and never queue a backlog.
            double interval=targetFrameIntervalMs;
            if(targetFrameIntervalMs==8){
                interval=budget.Next(Clock.Elapsed.TotalMilliseconds-started);
                animationHz=budget.Hz;
            }else if(interval==33 || interval==17){
                interval=1000.0/(interval==33?30:60);
            }
            if (interval >= 100)
            {
                nextMs = 0;
                uiWake.WaitOne((int)interval);
                continue;
            }

            double now = Clock.Elapsed.TotalMilliseconds;
            nextMs = nextMs <= 0 ? started + interval : Math.Max(now, nextMs + interval);
            if (nextMs>now)frameTimer.Until(nextMs-now);
        }
    }

    bool fpsWasForeground;
    readonly ReturnFade composerFade=new ReturnFade();
    OverlayPane[] returningPanes;
    bool waitingForChat,leavingChat;
    int returnCount,exitCount;
    long switchMidpoint,expectHeaderUntil;
    int switchCount;
    string mainHeader="";
    // Run only on the UI thread. Layout, input and sidebar tracking continue
    // throughout both halves. Never replay a captured frame of the previous chat.
    void BeginSwitch(long now){
        if(animationsPaused||switchMidpoint!=0||motion!=null)return; // overlapping gestures share a fade
        PreparePanes();
        switchMidpoint=now+ReturnFade.Duration;
        switchCount++;
        composerFade.To(now,0);
        irisPane.Fade.To(now,0);
        dustPane.Fade.To(now,0);
        topPane.Fade.To(now,0);
        uiWake.Set();
    }
    void ObserveHeader(Scene sc,long now){
        if(sc.Title==mainHeader||string.IsNullOrWhiteSpace(sc.Title))return;
        // Some builds expose only the selected sidebar row. Never treat a
        // missing header, a recycled row or a cached label alone as navigation.
        if(sc.HeaderRect.IsEmpty){
            if(!sc.SidebarValid)return;
            bool selected=false;
            foreach(var row in sc.Rows){
                if(row.Current&&!row.Folder&&row.Key==sc.Title){selected=true;break;}
            }
            if(!selected)return;
        }
        if(mainHeader.Length!=0 && now>expectHeaderUntil)BeginSwitch(now);
        mainHeader=sc.Title;
        expectHeaderUntil=0;
    }
    void RevealSwitch(long now){
        long start=switchMidpoint;
        switchMidpoint=0;
        composerFade.To(start,255);
        composerFade.Advance(now);
        foreach(var pane in returningPanes){
            if(pane==sideFirePane||pane==sidePane)continue;
            if(!pane.Visible){pane.Fade.Arm(start);continue;}
            pane.Fade.To(start,255);
            pane.Fade.Advance(now);
        }
        lastPaperDispatch=-1;
    }
    LayeredSurface lastComposer;
    void PreparePanes(){
        if(returningPanes==null)returningPanes=new[]{irisPane,dustPane,sideFirePane,sidePane,topPane};
    }
    void BeginReturn(){
        waitingForChat=false;returnCount++;
        mainHeader="";switchMidpoint=expectHeaderUntil=0;
        long now=Clock.ElapsedMilliseconds;
        PreparePanes();
        if(animationsPaused)composerFade.Reset();
        else if(leavingChat)composerFade.To(now,255);
        else {composerFade.Arm(now);composerFade.FirstFrame(now);}
        foreach(var pane in returningPanes){
            if(animationsPaused)pane.Fade.Reset();
            else if(leavingChat&&pane.Visible)pane.Fade.To(now,255);
            else pane.Fade.Arm(now);
        }
        leavingChat=false;
        // A cached sidebar snapshot may be identical even though its HWND was hidden.
        lastSideVersion=-1;lastTopDrawSec=-1;lastSideFire=-1;lastPaperDispatch=-1;
    }
    // Only a same-window departure can fade. Never put a cached layer on the desktop,
    // on a different host, or over a newly resized viewport.
    bool FadeOutChat(long now){
        if(animationsPaused)return false;
        if(!leavingChat){
            if(waitingForChat||!Visible||lastComposer==null)return false;
            waitingForChat=leavingChat=true;exitCount++;
            switchMidpoint=0;
            // Keep the last verified background until the fade ends or reverses.
            paperGoal=null;
            PreparePanes();
            composerFade.To(now,0);
            foreach(var pane in returningPanes)if(pane.Visible)pane.Fade.To(now,0);
        }
        if(!composerFade.Running)return false;
        var bounds=GetWindowScreenRect(Handle);
        if(bounds.Width!=lastComposer.Width||bounds.Height!=lastComposer.Height)return false;
        var pt=bounds.Location;var sz=bounds.Size;var zero=Point.Empty;
        int blend=composerFade.Apply(BLEND_PREMUL_255);
        if(!UpdateLayeredWindow(Handle,IntPtr.Zero,ref pt,ref sz,lastComposer.Hdc,ref zero,0,ref blend,ULW_ALPHA))return false;
        foreach(var pane in returningPanes)pane.FlushFade();
        if(quickMenu!=null)quickMenu.FadeAway();
        ApplyMasks();
        targetFrameIntervalMs=8;
        return true;
    }
    void TickFrame(){
        long now=Clock.ElapsedMilliseconds;
        bool wasRunning=composerFade.Running;
        if(wasRunning)composerFade.Advance(now);
        if(returningPanes!=null)foreach(var pane in returningPanes){
            if(pane.Fade.Running){wasRunning=true;pane.Fade.Advance(now);}
        }
        if(switchMidpoint!=0&&now>=switchMidpoint)RevealSwitch(now);
        RenderFrame();
        if(waitingForChat||returningPanes==null)return;
        bool runningFade=composerFade.Running;
        foreach(var pane in returningPanes){
            if(wasRunning)pane.FlushFade();
            runningFade|=pane.Fade.Running;
        }
        if(runningFade&&targetFrameIntervalMs<100)targetFrameIntervalMs=8;
    }

    static bool CanKeepPanel(Scene scene,Rectangle window,long epoch){
        return scene!=null && scene.PanelOnly && scene.EditorRect.IsEmpty &&
            scene.LayoutEpoch==epoch && scene.WinRect==window && !scene.ChatPanelRect.IsEmpty &&
            scene.ClientRect.Contains(scene.ChatPanelRect);
    }

    void RenderFrame()
    {
        Scene sc;
        SidebarSnapshot side;
        IntPtr h;
        long age;
        lock (gate)
        {
            sc = sharedScene;
            side = sharedSidebar;
            h = sharedTarget;
            age = Clock.ElapsedMilliseconds - sharedStampMs;
        }

        if(hostCovered&&!targetInForeground&&drawer==null&&HostVisible(h)){
            // Keep the last submitted surfaces in place underneath the covering
            // window. Do not hide/show or touch the user interface while parked.
            if(timerHighRes){timeEndPeriod(1);timerHighRes=false;}
            frameCount=0;previousSubmission=0;targetFrameIntervalMs=250;return;
        }
        if(motion==null && nativeDrag && h!=IntPtr.Zero && h==activeTargetHwnd)
            MoveLayers(h,GetWindowScreenRect(h));
        if(motion!=null&&DrawMotion(h,sc,side)){previousSubmission=0;return;}
        if(sc!=null && !sc.GeometryOnly && !sc.EditorRect.IsEmpty && h!=IntPtr.Zero)sc=Pinned(sc,h);
        // A newly validated pin can precede the slower transcript scan. Reuse only geometry,
        // never the old send target, work state or title while the scan is missing.
        var freshPin=position;
        bool bridging=!waitingForChat&&sc!=null && !sc.PanelOnly && sc.EditorRect.IsEmpty && h==lastGoodHost && live!=null &&
            freshPin!=null && freshPin.Host==h && freshPin.Body!=null && freshPin.Body==cachedComposer &&
            !freshPin.BodyBox.IsEmpty && freshPin.ThreadBox.Contains(freshPin.BodyBox) &&
            Clock.Elapsed.TotalMilliseconds-freshPin.At<150 && live.WinRect==freshPin.Window;
        if(bridging){
            sc=AlignScene(live,freshPin);sc.Title="";sc.Busy=false;sc.Idle=false;
            sc.ModelRect=sc.StopRect=Rectangle.Empty;
        }
        bool detached=h!=activeTargetHwnd || !HostVisible(h) || age>6000;
        if(sc!=null && sc.GeometryOnly && (age>1500 || sc.WinRect!=GetWindowScreenRect(h) ||
            sc.LayoutEpoch!=Interlocked.Read(ref layoutEpoch)))detached=true;
        if(detached||!targetInForeground||motion!=null||nativeDrag)previousSubmission=0;
        if(fpsWasForeground!=targetInForeground){
            fpsWasForeground=targetInForeground;
            frameCount=0;
        }
        bool panelOnly=!detached && sc!=null && sc.PanelOnly &&
            CanKeepPanel(sc,GetWindowScreenRect(h),Interlocked.Read(ref layoutEpoch));
        if(!panelOnly && !detached && (sc==null || sc.EditorRect.IsEmpty) && live!=null && !live.EditorRect.IsEmpty &&
           live.WinRect==GetWindowScreenRect(h) && h==lastGoodHost){
            long now=Clock.ElapsedMilliseconds;
            if(missingSince<0)missingSince=now;
            if(!leavingChat&&now-missingSince<90){
                if(quickMenu!=null)quickMenu.FadeAway();
                targetFrameIntervalMs=8;scanWake.Set();ApplyMasks();return;
            }
            if(FadeOutChat(now))return;
        }
        if(sc==null || (sc.EditorRect.IsEmpty&&!panelOnly) || detached)
        {
            HideAllOverlays(true);
            if(quickMenu!=null){
                quickMenu.Sync(null,activeTargetHwnd);
                ArrangePanes(activeTargetHwnd);
            }
            if (timerHighRes) { timeEndPeriod(1); timerHighRes=false; }
            frameCount=0;
            targetFrameIntervalMs = detached ? 250 : 33;
            return;
        }

        if(waitingForChat){
            // Do not briefly reveal a stale pin or the previous host during restore.
            if(bridging||sc.LayoutEpoch!=Interlocked.Read(ref layoutEpoch)){
                targetFrameIntervalMs=17;scanWake.Set();return;
            }
            BeginReturn();
        }
        double t = Clock.Elapsed.TotalSeconds;
        missingSince=-1;lastGoodHost=h;
        if(!bridging)ObserveHeader(sc,Clock.ElapsedMilliseconds);
        if (live==null || live.Title!=sc.Title) Interlocked.Exchange(ref lastUseMs,Clock.ElapsedMilliseconds);
        live = sc;
        if(!animationsPaused)AdvanceFire(sc,t);
        if(quickMenu!=null)quickMenu.Sync(bridging||sc.GeometryOnly?null:sc,h);
        if(panelOnly){
            lastComposer=null;
            if(Visible)Hide();
            paperGoal=null;paperReady=null;
            irisPane.HideSafe();dustPane.HideSafe();
        }
        if(animationsPaused){
            PaintChromeAndInput(sc,side,t,false,false);
            ArrangePanes(h);ApplyMasks();
            return;
        }
        if(!panelOnly){
            UpdateEye(sc,t);
            UpdateDust(sc,t);
        }

        // Detect real state transition for restrained top-chrome copper arc + sparks (cooldown >= 1.2s)
        if (!hasObservedState)
        {
            hasObservedState = true;
            prevBusyState = sc.Busy;
            prevTitleState = sc.Title ?? "";
        }
        else
        {
            bool busyChanged = (sc.Busy != prevBusyState);
            bool titleChanged = !string.IsNullOrEmpty(sc.Title) && !string.IsNullOrEmpty(prevTitleState) && sc.Title != prevTitleState;
            if ((busyChanged || titleChanged) && switchMidpoint==0 && (t - chromeArcStartSec) >= 1.2)
            {
                chromeArcStartSec = t;
                chromeArcWasFinish = busyChanged && !sc.Busy;
                chromeArcSeed = (int)(Clock.ElapsedMilliseconds & 0x7FFFFFFF);
            }
            prevBusyState = sc.Busy;
            if (!string.IsNullOrEmpty(sc.Title)) prevTitleState = sc.Title;
        }

        bool typingActive = (t - Interlocked.Read(ref lastKeyMs) / 1000.0) < 0.88;
        bool chromeArcActive = (t - chromeArcStartSec) >= 0 && (t - chromeArcStartSec) < 0.58;
        bool sideScrollActive = IsSidebarScrollTrackingActive();
        var paper=paperGoal;
        bool highFpsNeeded = sc.Busy || (paper!=null&&(paper.Rays||paper.Moon)) || (Fx.Ring.On && RimSpeed>.16) || typingActive || chromeArcActive || sideScrollActive || drawer!=null;

        // 2) Sidebar overlay (continuous real-coordinate tracking during scroll & inertia; strictly clipped & folder-isolated)
        bool sideAllowed = side != null
            && side.Valid
            && side.LayoutEpoch == sc.LayoutEpoch
            && side.WinRect == sc.WinRect;

        if (!Fx.Account.On || !sideAllowed || side.SidebarClip.IsEmpty)
        {
            sideFirePane.HideSafe();
        }
        else if (!sideFirePane.Visible || t-lastSideFire > (sideScrollActive?.028:highFpsNeeded?.016:.032))
        {
            var rect=side.SidebarClip;
            Rectangle strip=new Rectangle(rect.Left,rect.Bottom-55,Math.Max(1,rect.Width-15),55);
            sideFirePane.Present(strip,delegate(Graphics g,LayeredSurface surf)
            {
                surf.Clear();
                DrawSideFire(g,new Rectangle(0,0,strip.Width,strip.Height),t);
            });
            lastSideFire=t;
        }
        PaintRows(sc,side,t,sideScrollActive);
        // Scrolling only schedules row updates. Do not interrupt the other animation clocks.
        PaintChromeAndInput(sc,side,t,chromeArcActive,highFpsNeeded);
        ArrangePanes(h);ApplyMasks();
    }
    bool lastPaintedBusy;
    long missingSince=-1;
    IntPtr lastGoodHost;
    void PaintRows(Scene sc,SidebarSnapshot side,double t,bool sideScrollActive)
    {
        // Also covers queued scroll notifications and immediate folder clicks.
        if(waitingForChat||animationsPaused)return;
        if(railResumeAt!=0){
            if(side==null||!side.Valid||side.ScanAt<railResumeAt)return;
            railResumeAt=0;
        }
        bool sideAllowed=side!=null&&side.Valid&&side.LayoutEpoch==sc.LayoutEpoch&&side.WinRect==sc.WinRect;
        if (!Fx.Side.On || !sideAllowed)
        {
            sidePane.HideSafe();
        }
        else
        {
            Point ptr = Cursor.Position;
            Rectangle hover = Rectangle.Empty;
            if (targetInForeground && !side.SidebarClip.IsEmpty && side.SidebarClip.Contains(ptr))
            {
                for (int i = 0; i < side.Nav.Count; i++)
                {
                    if (side.Nav[i].Contains(ptr)) { hover = side.Nav[i]; break; }
                }
            }

            int cutoff=VisibleRailBottom(side);
            if(!hover.IsEmpty && hover.Bottom>cutoff)hover=Rectangle.Empty;
            bool hoverChanged = (hover != lastHoverBox) || (!hover.IsEmpty && ptr != lastHoverPtr);
            bool sideDataChanged = (side.Version != lastSideVersion);
            bool animated=false;
            foreach(var row in side.Rows)if(!row.Folder && (row.Current?sc.Busy:row.Working)){animated=true;break;}
            bool sideIntervalDue=animated && t-lastSideDrawSec>=((targetInForeground||drawer!=null)?.022:.064);

            if (sideDataChanged || hoverChanged || sideIntervalDue || sc.Busy!=lastPaintedBusy)
            {
                lastPaintedBusy=sc.Busy;
                bool hasContent = !side.SidebarUnion.IsEmpty || !hover.IsEmpty;
                if (!hasContent)
                {
                    sidePane.HideSafe();
                }
                else
                {
                    // Use stable SidebarClip bounds when available to prevent per-frame DIB reallocation during scroll
                    Rectangle region = !side.SidebarClip.IsEmpty ? side.SidebarClip : side.SidebarUnion;
                    if (!side.SidebarClip.IsEmpty && !region.IsEmpty) region = Rectangle.Intersect(region, side.SidebarClip);

                    sidePane.Present(region, delegate(Graphics g, LayeredSurface surf)
                    {
                        surf.Clear();
                        g.TranslateTransform(-region.X, -region.Y);
                        var shownRows=side.Rows;
                        if(cutoff!=int.MaxValue)shownRows=side.Rows.FindAll(delegate(Row row){return row.Box.Bottom<=cutoff;});
                        DrawLiveRows(g, shownRows, side.SidebarClip, sc.Busy, t, sc.DpiScale);
                        if (!hover.IsEmpty)
                        {
                            Rectangle clipHover = side.SidebarClip.IsEmpty ? hover : Rectangle.Intersect(hover, side.SidebarClip);
                            if (!clipHover.IsEmpty)
                            {
                                using (var hoverRegion = new Region(clipHover))
                                {
                                    for (int i = 0; i < side.Rows.Count; i++)
                                    {
                                        if (side.Rows[i].Folder && !side.Rows[i].Box.IsEmpty)
                                            hoverRegion.Exclude(side.Rows[i].Box);
                                    }
                                    g.SetClip(hoverRegion, CombineMode.Replace);
                                    Bloom(g, ptr.X, hover.Bottom, 55, 2, 0x641520, 56);
                                    Bloom(g, ptr.X, hover.Bottom - 2, 35, 1.1f, 0x8c2430, 93);
                                }
                            }
                        }
                    });
                }
                lastSideVersion = side.Version;
                lastSideDrawSec = t;
                lastHoverPtr = ptr;
                lastHoverBox = hover;
            }
        }

    }
    void PaintChromeAndInput(Scene sc, SidebarSnapshot side, double t,bool chromeArcActive,bool highFpsNeeded)
    {
        // 3) Top Windows menu-bar hairline + session header dark-steel copper arc theme
        if (topChromeEnabled && Fx.Top.On && !sc.TopChromeBounds.IsEmpty && sc.ChatPanelRect.Width>0)
        {
            double topMinDt = sc.Busy?.016:.032;
            if (!topPane.Visible || shown==null || sc.TopChromeBounds!=shown.TopChromeBounds || lastTopDrawSec<0 ||
                (!animationsPaused && (t-lastTopDrawSec)>=topMinDt))
            {
                topPane.Present(sc.TopChromeBounds, delegate(Graphics g, LayeredSurface surf)
                {
                    topCache.EnsureStatic(surf, sc);
                    if(!animationsPaused)TopChromeCache.DrawDynamic(g, sc, t, chromeArcStartSec, chromeArcSeed, chromeArcWasFinish);
                });
                lastTopDrawSec = t;
            }
        }
        else
        {
            topPane.HideSafe();
        }

        // 4) Composer dark steel frame + typing arc & sparks (zero-alloc DIBSection)
        Rectangle r = sc.EditorRect;
        if(animationsPaused||r.IsEmpty){
            if(timerHighRes){timeEndPeriod(1);timerHighRes=false;}
            targetFrameIntervalMs=animationsPaused?160:33;
            shown=live;
            return;
        }
        var plate=wantedPlate;
        if(plate!=null&&plate!=readyPlate&&plate.W==r.Width&&plate.H==r.Height&&
           (metalW!=r.Width+2*L||metalH!=r.Height+T+20)&&Clock.ElapsedMilliseconds<Interlocked.Read(ref burstGeometryUntil)) {
            PresentFast(sc,t);targetFrameIntervalMs=8;return;
        }
        RenderComposerInto(composerSurface, sc, t);
        var latest=position;
        if(!sc.GeometryOnly && latest!=null && latest.Host==activeTargetHwnd && latest.BodyBox!=r){
            if(latest.BodyBox.IsEmpty)scanWake.Set();
            else PresentFast(AlignScene(sc,latest),t);
            return;
        }
        var pt = new Point(r.Left - L, r.Top - T);
        var sz = new Size(composerSurface.Width, composerSurface.Height);
        var zero = Point.Empty;
        int blend = composerFade.Apply(BLEND_PREMUL_255);
        if (UpdateLayeredWindow(Handle, IntPtr.Zero, ref pt, ref sz, composerSurface.Hdc, ref zero, 0, ref blend, ULW_ALPHA))
        {
            lastComposer=composerSurface;
            if (!Visible) { Show(); stackDirty=true; }
            if(latest!=null && latest.BodyBox==r)RecordPin(latest);
            MarkSubmission(highFpsNeeded&&targetInForeground);
            if (frameCount++ == 0) fpsStartMs = Clock.ElapsedMilliseconds;
            if (frameCount == 120)
            {
                long dt = Math.Max(1, Clock.ElapsedMilliseconds - fpsStartMs);
                try
                {
                    WriteStatus(
                        "Composer " + r
                        + " main="+sc.ChatPanelRect+" top="+sc.TopChromeBounds+" FPS " + (119000.0 / dt).ToString("F1")
                        + " activeHz="+animationHz+" managedKB="+(GC.GetTotalMemory(false)/1024)+" gen0="+GC.CollectionCount(0)+" gen2="+GC.CollectionCount(2)
                        + presentations.Report("frame",true)+intervals.Report()+pins.Report("pin",false)+pinReads.Report("read",false)+pinApplies.Report("apply",false)+sidePresents.Report("side",false)
                        + " exits="+exitCount+" returns="+returnCount+" switches="+switchCount+" reveal="+composerFade.Alpha+" dragSteps="+dragSteps+" geometryUs=" + Interlocked.Read(ref positionUs) + " uiReadUs=" +Interlocked.Read(ref positionCostUs)
                        + " changes="+Interlocked.Read(ref changeCount)+" quickUs="+Interlocked.Read(ref appliedUs)
                        + " reflows="+settledCount+" maxApplyUs="+peakApply+" masks=" + cutouts.Length + " foreground="+targetInForeground
                        + " rps="+RimSpeed.ToString("F2")+" fireSpeed="+fireSpeed.ToString("F2")+" flameHeight="+FireHeight(fireLevel).ToString("F0")
                        + " subscribed=" + (watchedEdit != null)
                        + " fire=" + (InkAtlas!=null) + " periodUs=" + Interlocked.Read(ref lastTrackMicros) + " probeUs=" + Interlocked.Read(ref sampleMicros) + " pixelSamples="+Interlocked.Read(ref pixelSamples)+" pixelFallbacks="+Interlocked.Read(ref pixelFallbacks)+" railNative="+barLive+" rangeChanges="+Interlocked.Read(ref rangeChanges)+" bgMoves="+Interlocked.Read(ref backgroundMoves)+" barSamples="+Interlocked.Read(ref barGood)+" barShifts="+Interlocked.Read(ref barChanged)+" barMiss="+Interlocked.Read(ref barLost)+" barUs="+Interlocked.Read(ref barSampleUs)+" hasRange="+(basis!=null)+" sidePresentUs="+Interlocked.Read(ref sidePaintDelayUs)+" sideFrames=" + Interlocked.Read(ref sideTrackVersion) + " scrollSub=" + (cachedSidebarScroll != null)
                        + " scrollAnc=" + (cachedSidebarContainer != null)
                        + " folders="+(side==null?0:side.Toggles.Length)+" folds="+foldCount+" folding="+(foldCut!=int.MaxValue)+" activeRows=" + (side != null ? side.Rows.Count : 0)
                        + " iris="+(irisEnabled&&irisFrames!=null ? eye.frame.ToString():"off")+" alpha="+Pigment+" coverage="+maskCoverage+" paperStatus="+paperFault+" margin="+marginConfirmed+" base="+(paperBase<0?"unknown":paperBase.ToString("X6"))+" eyeBounds="+lastEyeBox
                        + " plates=" + (side == null ? 0 : side.Rows.FindAll(delegate(Row row){return row.Recency > 0;}).Count)
                        + " workingRows=" + (side == null ? 0 : side.Rows.FindAll(delegate(Row row){return row.Working;}).Count)
                        + " backgroundWork=" + (side == null ? 0 : side.Rows.FindAll(delegate(Row row){return !row.Current && row.Working;}).Count)
                        + " activeMark="+(side!=null && side.Rows.Exists(delegate(Row row){return row.Current;}))
                        + " header=" + sc.HeaderRect
                        + HaloReport()+" orbitFrames="+orbitPresents+" rayFrames="+rayPresents+" rayWorkerUs="+Interlocked.Read(ref rayWorkerUs)+" moon="+(paperGoal!=null&&paperGoal.Moon)+" halo="+(paperGoal!=null&&paperGoal.Rays)+" busy=" + sc.Busy+" idle="+sc.Idle+" scrollingChat="+(Clock.ElapsedMilliseconds<Interlocked.Read(ref paperScrollUntil))
                        + " dust=" + dustTick + " effort=" + sc.Effort + " heat=" + WorkingHeat(sc,t).ToString("F2") + " plate=" + (composerGlassEnabled ? composerPlatePercent + "%" : "off")
                        + " oxide=" + (composerOxideEnabled && ComposerOxideTexture.EnsureLoaded()));
                }
                catch { }
                frameCount = 0;
            }
            if (!reportedOk)
            {
                try { File.AppendAllText(LogPath, " layered OK"); } catch { }
                reportedOk = true;
            }
        }

        // Adaptive pacing for activity and idle periods
        if(!targetInForeground && drawer==null) {
            if(timerHighRes){timeEndPeriod(1);timerHighRes=false;}
            var visiblePaper=paperGoal;
            targetFrameIntervalMs=sc.Busy||(visiblePaper!=null&&(visiblePaper.Moon||visiblePaper.Rays))?17:33;
        }
        else if (highFpsNeeded)
        {
            if (!timerHighRes) { timeBeginPeriod(1); timerHighRes = true; }
            targetFrameIntervalMs = 8; // Adaptive foreground mode.
        }
        else
        {
            if (timerHighRes) { timeEndPeriod(1); timerHighRes = false; }
            targetFrameIntervalMs = 33; // idle fire
        }

        shown = live;
    }
}
