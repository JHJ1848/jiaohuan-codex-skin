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
        using(var frameTimer=new TickWait())
        while (running && !IsDisposed)
        {
            try
            {
                Invoke(new Action(TickFrame));
            }
            catch (ObjectDisposedException) { return; }
            catch (InvalidOperationException) { return; }

            double interval = targetFrameIntervalMs==8 ? 1000.0/130.0 : targetFrameIntervalMs;
            if (interval >= 100)
            {
                nextMs = 0;
                uiWake.WaitOne((int)interval);
                continue;
            }

            double now = Clock.Elapsed.TotalMilliseconds;
            nextMs = nextMs <= 0 ? now + interval : Math.Max(now, nextMs + interval);
            if (nextMs>now)frameTimer.Until(nextMs-now);
        }
    }

    void TickFrame()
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

        if(motion==null && nativeDrag && h!=IntPtr.Zero && h==activeTargetHwnd)
            MoveLayers(h,GetWindowScreenRect(h));
        if(motion!=null&&DrawMotion(h,sc,side))return;
        if(sc!=null && !sc.EditorRect.IsEmpty && h!=IntPtr.Zero)sc=Pinned(sc,h);
        if(sc==null || sc.EditorRect.IsEmpty || h!=activeTargetHwnd || !HostVisible(h) || age>6000)
        {
            HideAllOverlays();
            if (timerHighRes) { timeEndPeriod(1); timerHighRes=false; }
            frameCount=0;
            targetFrameIntervalMs = 250;
            return;
        }

        double t = Clock.Elapsed.TotalSeconds;
        if (live==null || live.Title!=sc.Title) Interlocked.Exchange(ref lastUseMs,Clock.ElapsedMilliseconds);
        live = sc;
        AdvanceFire(sc,t);
        if(quickMenu!=null)quickMenu.Sync(sc,h);
        UpdateTrayState(sc);
        UpdateEye(sc,t);
        UpdateDust(sc,t);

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
            if ((busyChanged || titleChanged) && (t - chromeArcStartSec) >= 1.2)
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
        bool highFpsNeeded = sc.Busy || RimSpeed>.16 || typingActive || chromeArcActive || sideScrollActive;

        // 2) Sidebar overlay (continuous real-coordinate tracking during scroll & inertia; strictly clipped & folder-isolated)
        bool sideAllowed = side != null
            && side.Valid
            && side.LayoutEpoch == sc.LayoutEpoch
            && side.WinRect == sc.WinRect;

        if (!sideAllowed || side.SidebarClip.IsEmpty)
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
        if(sideScrollActive && shown!=null && shown.EditorRect==sc.EditorRect && t-lastFullChrome<.023){
            targetFrameIntervalMs=8;ArrangePanes(h);ApplyMasks();return;
        }
        lastFullChrome=t;
        PaintChromeAndInput(sc,side,t,chromeArcActive,highFpsNeeded);
        ArrangePanes(h);ApplyMasks();
    }
    bool lastPaintedBusy;
    void PaintRows(Scene sc,SidebarSnapshot side,double t,bool sideScrollActive)
    {
        bool sideAllowed=side!=null&&side.Valid&&side.LayoutEpoch==sc.LayoutEpoch&&side.WinRect==sc.WinRect;
        if (!sideAllowed)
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
            bool sideIntervalDue=animated && t-lastSideDrawSec>=(targetInForeground?.022:.064);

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
        if (topChromeEnabled && !sc.TopChromeBounds.IsEmpty)
        {
            double topMinDt = chromeArcActive ? .020 : sc.Busy?.042:.105;
            if (!topPane.Visible || shown==null || sc.TopChromeBounds!=shown.TopChromeBounds || (t-lastTopDrawSec)>=topMinDt)
            {
                topPane.Present(sc.TopChromeBounds, delegate(Graphics g, LayeredSurface surf)
                {
                    topCache.EnsureStatic(surf, sc);
                    TopChromeCache.DrawDynamic(g, sc, t, chromeArcStartSec, chromeArcSeed, chromeArcWasFinish);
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
        if(Clock.ElapsedMilliseconds<Interlocked.Read(ref burstGeometryUntil)) {
            PresentFast(sc,t);targetFrameIntervalMs=8;return;
        }
        RenderComposerInto(composerSurface, sc, t);
        var latest=position;
        if(latest!=null && latest.Host==activeTargetHwnd && latest.BodyBox!=r){
            if(latest.BodyBox.IsEmpty) {if(Visible) Hide();}
            else PresentFast(AlignScene(sc,latest),t);
            return;
        }
        var pt = new Point(r.Left - L, r.Top - T);
        var sz = new Size(composerSurface.Width, composerSurface.Height);
        var zero = Point.Empty;
        int blend = BLEND_PREMUL_255;
        if (UpdateLayeredWindow(Handle, IntPtr.Zero, ref pt, ref sz, composerSurface.Hdc, ref zero, 0, ref blend, ULW_ALPHA))
        {
            if (!Visible) { Show(); stackDirty=true; }
            if(latest!=null && latest.BodyBox==r)RecordPin(latest);
            if (frameCount++ == 0) fpsStartMs = Clock.ElapsedMilliseconds;
            if (frameCount == 120)
            {
                long dt = Math.Max(1, Clock.ElapsedMilliseconds - fpsStartMs);
                try
                {
                    File.WriteAllText(LogPath,
                        "Composer " + r
                        + " FPS " + (119000.0 / dt).ToString("F1")
                        + " dragSteps="+dragSteps+" geometryUs=" + Interlocked.Read(ref positionUs) + " uiReadUs=" +Interlocked.Read(ref positionCostUs)
                        + " changes="+Interlocked.Read(ref changeCount)+" quickUs="+Interlocked.Read(ref appliedUs)
                        + " reflows="+settledCount+" maxApplyUs="+peakApply+" masks=" + cutouts.Length + " foreground="+targetInForeground
                        + " rps="+RimSpeed.ToString("F2")+" fireSpeed="+fireSpeed.ToString("F2")+" flameHeight="+FireHeight(fireLevel).ToString("F0")
                        + " subscribed=" + (watchedEdit != null)
                        + " fire=" + (InkAtlas!=null) + " periodUs=" + Interlocked.Read(ref lastTrackMicros) + " probeUs=" + Interlocked.Read(ref sampleMicros) + " thumb="+barLive+" thumbY="+lastBarY+" barSamples="+Interlocked.Read(ref barGood)+" barShifts="+Interlocked.Read(ref barChanged)+" barMiss="+Interlocked.Read(ref barLost)+" barUs="+Interlocked.Read(ref barSampleUs)+" hasRange="+(basis!=null)+" sidePresentUs="+Interlocked.Read(ref sidePaintDelayUs)+" sideFrames=" + Interlocked.Read(ref sideTrackVersion) + " scrollSub=" + (cachedSidebarScroll != null)
                        + " scrollAnc=" + (cachedSidebarContainer != null)
                        + " folders="+(side==null?0:side.Toggles.Length)+" folds="+foldCount+" folding="+(foldCut!=int.MaxValue)+" activeRows=" + (side != null ? side.Rows.Count : 0)
                        + " iris="+(irisEnabled&&irisFrames!=null ? eye.frame.ToString():"off")+" alpha="+Pigment+" coverage="+maskCoverage+" paperStatus="+paperFault+" margin="+marginConfirmed+" base="+(paperBase<0?"unknown":paperBase.ToString("X6"))+" eyeBounds="+lastEyeBox
                        + " plates=" + (side == null ? 0 : side.Rows.FindAll(delegate(Row row){return row.Recency > 0;}).Count)
                        + " workingRows=" + (side == null ? 0 : side.Rows.FindAll(delegate(Row row){return row.Working;}).Count)
                        + " backgroundWork=" + (side == null ? 0 : side.Rows.FindAll(delegate(Row row){return !row.Current && row.Working;}).Count)
                        + " activeMark="+(side!=null && side.Rows.Exists(delegate(Row row){return row.Current;}))
                        + " header=" + sc.HeaderRect
                        + " busy=" + sc.Busy+" idle="+sc.Idle+" scrollingChat="+(Clock.ElapsedMilliseconds<Interlocked.Read(ref paperScrollUntil))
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
        if(!targetInForeground) {
            if(timerHighRes){timeEndPeriod(1);timerHighRes=false;}
            targetFrameIntervalMs=sc.Busy?25:60;
        }
        else if (highFpsNeeded)
        {
            if (!timerHighRes) { timeBeginPeriod(1); timerHighRes = true; }
            targetFrameIntervalMs = 8; // 130 Hz animation budget; adapt to actual render cost.
        }
        else
        {
            if (timerHighRes) { timeEndPeriod(1); timerHighRes = false; }
            targetFrameIntervalMs = 30; // idle fire
        }

        shown = live;
    }
}
