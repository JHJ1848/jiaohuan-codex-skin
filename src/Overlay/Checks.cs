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
    // ===================== Offline Self-Test & Render Verification (No Daemon, No Target App Access) =====================
    static bool HasGlassEdge(Bitmap surface, int x0, int y)
    {
        for (int x=x0; x<x0+6; x++)
            if (surface.GetPixel(x, y).A>0) return true;
        return false;
    }

    static void CheckPanelWithoutComposer(List<string> failures)
    {
        var window=new Rectangle(100,80,1250,800);
        var viewport=new Rectangle(420,162,730,718);
        var scene=new Scene{ClientRect=window,WinRect=window,LayoutEpoch=7,MenuBarLineY=114,PanelOnly=true};
        ApplyMainPanel(scene,viewport);
        if(!CanKeepPanel(scene,window,7)||!scene.EditorRect.IsEmpty||
           scene.TopChromeBounds.Left!=viewport.Left||scene.TopChromeBounds.Right!=viewport.Right)
            failures.Add("Missing composer must preserve primary chrome without inventing a send target");
        var moved=window; moved.Offset(10,0);
        if(CanKeepPanel(scene,moved,7)||CanKeepPanel(scene,window,8))
            failures.Add("Stale window or layout accepted for panel-only display");
        scene.EditorRect=new Rectangle(450,760,600,98);
        if(CanKeepPanel(scene,window,7))failures.Add("Restored composer still in panel-only mode");
        scene.EditorRect=Rectangle.Empty;scene.PanelOnly=false;
        if(CanKeepPanel(scene,window,7))failures.Add("Unverified panel accepted after leaving chat");
    }

    static int RunSelfTest()
    {
        var failures = new List<string>();
        PhraseMenu.CheckLayout(failures);
        CheckPanelWithoutComposer(failures);
        var fade=new ReturnFade();
        const int baseBlend=0x015a0000;
        if(fade.Apply(baseBlend)!=baseBlend)failures.Add("Unexpected fade before a return");
        fade.Arm(500);
        fade.FirstFrame(580); // the worker delivered this layer late
        int priorAlpha=-1;
        for(int ms=0;ms<=ReturnFade.Duration;ms++){
            fade.Advance(580+ms);
            int alpha=(fade.Apply(baseBlend)>>16)&255;
            if(alpha<priorAlpha||alpha>90||(ms==0&&alpha!=0)||
               (ms==ReturnFade.Duration/2&&Math.Abs(alpha-45)>1)){
                failures.Add("Non-monotonic return opacity");break;
            }
            priorAlpha=alpha;
        }
        if(fade.Running||fade.Apply(baseBlend)!=baseBlend)failures.Add("Return did not restore layer opacity");
        fade.Arm(900);fade.FirstFrame(900);fade.Advance(940);
        fade.Arm(946);fade.FirstFrame(949);
        if(fade.Alpha!=0)failures.Add("Interrupted return flashed");
        fade.Arm(1200);fade.FirstFrame(2200);
        if(fade.Alpha!=255)failures.Add("Stale return affected late settings change");
        fade.To(2300,0);
        fade.Advance(2300+ReturnFade.Duration/2);
        int halfway=fade.Alpha;
        fade.To(2300+ReturnFade.Duration/2,255);
        if(Math.Abs(halfway-128)>1||fade.Alpha!=halfway)failures.Add("Discontinuous fade reversal");
        fade.Advance(2300+2*ReturnFade.Duration);
        fade.To(3100,0);
        for(int ms=0,prior=255;ms<=ReturnFade.Duration;ms++){
            fade.Advance(3100+ms);
            if(fade.Alpha>prior){failures.Add("Exit opacity increased");break;}
            prior=fade.Alpha;
        }
        if(fade.Alpha!=0||fade.Running)failures.Add("Exit did not reach transparency");
        var budget=new FrameBudget();
        for(int i=0;i<10;i++)budget.Next(32);
        if(budget.Hz!=120)failures.Add("Transient stall caused quality loss");
        for(int i=0;i<34;i++)budget.Next(12);
        if(budget.Hz!=60)failures.Add("Expected 60 Hz under sustained pressure");
        for(int i=0;i<60;i++)budget.Next(24);
        if(budget.Hz!=30)failures.Add("Expected 30 Hz under sustained overload");
        for(int i=0;i<260;i++)budget.Next(3);
        if(budget.Hz!=120)failures.Add("Pacing did not recover");
        var testCuts=new List<Rectangle>();
        var hostBounds=new Rectangle(0,0,1200,920);
        var tooltip=new Rectangle(343,800,76,44);
        AddCut(testCuts,Rectangle.Empty,hostBounds);
        AddCut(testCuts,tooltip,hostBounds);
        AddCut(testCuts,tooltip,hostBounds);
        if(testCuts.Count!=1||testCuts[0]!=tooltip)failures.Add("Tooltip mask must match the exact measured popup");
        if(FireHeight(IdleFire(1))>=FireHeight(IdleFire(5))||FireRate(true,1,.2f)>=FireRate(true,5,.2f))
            failures.Add("Effort must affect both flame size and speed");
        ScrollPosition original,expanded;
        if(!ScrollPosition.FromPercent(1234,123400.0/4300,100.0*1800/3066,out original)||
           !ScrollPosition.FromPercent(1234,123400.0/6042,100.0*1800/4808,out expanded)||
           original.Offset!=1800||expanded.Offset!=original.Offset||
           ScrollPosition.FromPercent(1234,0,50,out expanded)||
           ScrollPosition.FromPercent(1234,20,-1,out expanded))
            failures.Add("Rail offset must remain stable when more history loads");
        var gesture=new ThumbGesture();
        NotifySidebarClickOrDragEnd();
        if(IsSidebarScrollTrackingActive())failures.Add("Click reactivated thumb sampling");
        gesture.Record(true);gesture.Record(false);
        if(gesture.ShouldSample(true)||gesture.ShouldSample(false)||!gesture.ShouldSample(true))
            failures.Add("Faded scrollbar re-entered pixel tracking before a new gesture");
        var stripe=new int[1000];
        for(int i=70;i<270;i++)stripe[i]=0xffffff;
        int baseline=ReadThumb(stripe,1,1000,4000);
        stripe[70]=stripe[269]=0;
        if(baseline!=350||ReadThumb(stripe,1,1000,4000)!=baseline)
            failures.Add("Rounded scrollbar caps shifted the rail");
        // A recycled thread is not a valid translation for all of its neighbours.
        var aBox=new Rectangle(12,301,485,42);var bBox=new Rectangle(12,522,485,42);
        var aAfter=aBox;var bAfter=bBox;aAfter.Offset(0,-141);bAfter.Offset(0,-140);
        if(!ConsistentShift(aBox,aAfter,bBox,bAfter)||ConsistentShift(aBox,aAfter,bBox,bBox))
            failures.Add("Concurrent scroll vs. recycled row");
        var railFixture=new SidebarTrackEngine();
        railFixture.ViewportClip=new Rectangle(0,185,524,1050);
        railFixture.Toggles=new[]{new Rectangle(12,293,80,50)};
        railFixture.ThreadRows.Add(new TrackedSidebarItem{LiveBox=aBox,Current=true,Working=true});
        railFixture.ThreadRows.Add(new TrackedSidebarItem{LiveBox=bBox,Working=true});
        var railFrame=railFixture.BuildSnapshot(1,0);
        if(railFrame.Rows.Count!=1||railFrame.Rows[0].Box!=bBox)
            failures.Add("A thread plate crossed a section header");
        // Both editors have the same inner classes. Only the outer frame identifies the primary conversation.
        if(ShellKind("thread-scroll-container")!=0 || ShellKind("relative @container/app-shell-main-content frame")!=1 ||
           ShellKind("has-[[data-thread-floating-chat-actions]]:thread-tab-controls")!=-1 ||
           ShellKind("ltr:ps-[var(--floating-chat-dock-left,0px)]")!=-1) failures.Add("Split host classification");
        var split=BuildMockScene(1);
        split.ClientRect=new Rectangle(0,0,2560,1528);
        split.EditorRect=new Rectangle(647,1358,1105,147);
        split.MenuBarLineY=47;
        var primary=new Rectangle(542,123,1315,1406);
        ApplyMainPanel(split,primary);
        if(split.TopChromeBounds.Right>1857||split.TopChromeBounds.Left!=542||split.HeaderLineY!=122||
           !primary.Contains(IrisBox(split)))failures.Add("Main panel bounds");
        var core=IrisBox(split);
        var moonArea=EclipseBox(split,core,true);
        if(!primary.Contains(moonArea)||moonArea.Width<=EclipseBox(split,core,false).Width||
           moonArea.Left+moonArea.Width/2!=core.Left+core.Width/2||moonArea.Top+moonArea.Height/2!=core.Top+core.Height/2)
            failures.Add("Lunar field bounds");
        var cfg=new FxConfig();
        var eclipseClock=new EclipseClock();
        var still=new EyeMotion();
        cfg.Halo.On=false;
        eclipseClock.Step(0,still,0,cfg,true);
        eclipseClock.Step(.1,still,0,cfg,true);
        if(eclipseClock.Orbit<=0||eclipseClock.Light!=0||eclipseClock.Phase!=0)
            failures.Add("Lunar rotation depends on a running halo");
        // Compare two real composited frames, including all three tracks and a protected text stripe.
        const int span=352;
        var backdrop=new PaperMask();
        var sample=new PaperJob{Config=cfg,Diameter=160,Moon=true,Light=1,Shock=1};
        var frameA=new int[span*span];var frameB=new int[span*span];
        var clear=new int[span*span];
        cfg.Halo.On=sample.Rays=true;
        backdrop.Compose(frameA,span,null,sample);
        sample.Phase=sample.Orbit=.5;
        backdrop.Compose(frameB,span,null,sample);
        int[] changes=new int[4];
        for(int i=0;i<frameA.Length;i++){
            if(frameA[i]==frameB[i])continue;
            double x=i%span+.5-span/2,y=i/span+.5-span/2;
            double radius=Math.Sqrt(x*x+y*y)*512/sample.Diameter;
            if(radius<45){failures.Add("Lunar pupil shifted");break;}
            for(int ring=0;ring<3;ring++)if(Math.Abs(radius-84-ring*65)<28)changes[ring]++;
            if(radius>260)changes[3]++;
        }
        if(Array.Exists(changes,c=>c<50))failures.Add("Frozen lunar orbit or corona");
        for(int i=0;i<clear.Length;i+=11)clear[i]=0xdddddd;
        backdrop.Protect(clear,frameB,0,frameA);
        for(int i=0;i<clear.Length;i+=11)if(frameB[i]!=0){failures.Add("Lunar mask over text");break;}
        // A desktop capture can arrive one composition behind the last submit.
        // Accept our own pigment only, not text, and never write to either history buffer.
        int oldPixel=unchecked((int)0x20160403),newPixel=unchecked((int)0x301F0201);
        int oldTone=EclipseField.Over(oldPixel,unchecked((int)0xff181818))&0xffffff;
        var before=new[]{oldPixel,oldPixel,oldPixel};
        var pending=new[]{newPixel,newPixel,newPixel};
        backdrop.Protect(new[]{oldTone,0xe6e3e2,0x181818},pending,0x181818,new int[3],255,before,255);
        if(pending[0]!=newPixel||pending[1]!=0||pending[2]!=newPixel||backdrop.allowed!=2)
            failures.Add("Delayed compositor pigment or text protection");
        var history=new PaperBuffers();
        var staged=new PaperResult{Pixels=history.Rent(16,null,null,null)};
        var latest=new PaperResult{Pixels=history.Rent(16,staged,null,null)};
        var delayed=new PaperResult{Pixels=history.Rent(16,staged,latest,null)};
        var writable=history.Rent(16,staged,latest,delayed);
        if(writable==staged.Pixels||writable==latest.Pixels||writable==delayed.Pixels)
            failures.Add("A displayed or pending frame was reused");
        for(int i=0;i<5;i++){
            cfg.Ring.Style=i;
            var serializer=new System.Runtime.Serialization.Json.DataContractJsonSerializer(typeof(FxConfig));
            using(var buffer=new MemoryStream()){
                serializer.WriteObject(buffer,cfg);buffer.Position=0;
                var copy=(FxConfig)serializer.ReadObject(buffer);
                copy.Validate();
                if(copy.Ring.Style!=i||copy.Side.Count!=8)failures.Add("Settings round trip");
            }
        }
        if (DustProgress(59.9)!=0 || DustProgress(60)!=0 || DustProgress(330)!=.5f || DustProgress(600)!=1 || DustProgress(660)!=1)
            failures.Add("Idle dust progression failed");
        if(!PersistentModel("GPT-6.3 Astra \u00a0 Persistent")||PersistentModel("Persistent")||
           PersistentModel("GPT-6.3 Astra 中")||PersistentModel("处理中 0秒")||PersistentModel("GPT-6.3 Astra Persistent off"))
            failures.Add("Selected persistent model label");
        if (PowerLevel("High effort Max")!=5 || PowerLevel("extra high")!=4 || PowerLevel("高")!=3 || PowerLevel("auto")!=0)
            failures.Add("Reasoning effort display labels");
        for(int l=0;l<=5;l++)
        {
            if(PowerFire(false,l,250)!=0 || PowerFire(true,l,2)>=PowerFire(true,l,90)||PowerFire(true,l,600)>1) failures.Add("Power range");
        }

        // 1. Test RawViewWalker scrollable ancestor selection on 2560x1528 with scrollSub=False (x:0..529, y:232..1460)
        {
            var client2560 = new Rectangle(0, 0, 2560, 1528);
            var editor2560 = new Rectangle(560, 1300, 1940, 180);
            var seeds = new List<Rectangle>
            {
                new Rectangle(12, 276, 505, 42),
                new Rectangle(12, 740, 505, 42),
                new Rectangle(12, 1380, 505, 42)
            };

            // Case A: scrollSub=False, with Tailwind overflow class
            var chainA = new List<ScrollAncestorCandidate>
            {
                new ScrollAncestorCandidate { Handle = "rowWrap", Bounds = new Rectangle(12, 276, 505, 42), ClassName = "flex", HasScrollPattern = false, ClipsOverflowChild = false, Depth = 1 },
                new ScrollAncestorCandidate { Handle = "folderGroup", Bounds = new Rectangle(8, 232, 513, 380), ClassName = "space-y-1", HasScrollPattern = false, ClipsOverflowChild = false, Depth = 2 },
                new ScrollAncestorCandidate { Handle = "scrollContent", Bounds = new Rectangle(0, 110, 529, 3200), ClassName = "relative", HasScrollPattern = false, ClipsOverflowChild = false, Depth = 3 },
                new ScrollAncestorCandidate { Handle = "scrollViewport", Bounds = new Rectangle(0, 232, 529, 1228), ClassName = "flex-1 overflow-y-auto", HasScrollPattern = false, ClipsOverflowChild = true, Depth = 4 },
                new ScrollAncestorCandidate { Handle = "outerSidebar", Bounds = new Rectangle(0, 34, 529, 1494), ClassName = "flex flex-col", HasScrollPattern = false, ClipsOverflowChild = false, Depth = 5 },
                new ScrollAncestorCandidate { Handle = "mainShell", Bounds = new Rectangle(0, 0, 2560, 1528), ClassName = "root", HasScrollPattern = false, ClipsOverflowChild = false, Depth = 6 }
            };
            var winA = SelectScrollableAncestorCandidate(chainA, seeds, client2560, editor2560, 34, 232, 1460, 1.0f);
            if (winA == null || (string)winA.Handle != "scrollViewport")
                failures.Add("Ancestor selection (with overflow class, scrollSub=False) failed: got " + (winA != null ? winA.Handle : "null"));

            // Case B: scrollSub=False, NO CSS overflow class hint, non-overflowing list (relies purely on geometry + fixed bounds)
            var chainB = new List<ScrollAncestorCandidate>
            {
                new ScrollAncestorCandidate { Handle = "folderGroup", Bounds = new Rectangle(8, 232, 513, 380), ClassName = "", HasScrollPattern = false, ClipsOverflowChild = false, Depth = 2 },
                new ScrollAncestorCandidate { Handle = "scrollViewport", Bounds = new Rectangle(0, 232, 529, 1228), ClassName = "", HasScrollPattern = false, ClipsOverflowChild = false, Depth = 4 },
                new ScrollAncestorCandidate { Handle = "outerSidebar", Bounds = new Rectangle(0, 34, 529, 1494), ClassName = "", HasScrollPattern = false, ClipsOverflowChild = false, Depth = 5 }
            };
            var winB = SelectScrollableAncestorCandidate(chainB, seeds, client2560, editor2560, 34, 232, 1460, 1.0f);
            if (winB == null || (string)winB.Handle != "scrollViewport")
                failures.Add("Ancestor selection (classless adaptive geometry) failed: got " + (winB != null ? winB.Handle : "null"));

            Rectangle clip2560 = ComputeSidebarClipBounds(winA != null ? winA.Bounds : Rectangle.Empty, client2560, 529, 34, 232, 1460, 1.0f);
            if (clip2560 != new Rectangle(0, 232, 529, 1228))
                failures.Add("ComputeSidebarClipBounds mismatch: expected (0,232,529,1228), got " + clip2560);
        }

        // 2. Test real-coordinate clipping, checkmark button immunity, and sticky folder pixel isolation
        {
            var clip = new Rectangle(0, 232, 529, 1228); // Y: 232..1460
            // Valid full row
            if (!IsRowIntersectingClip(new Rectangle(12, 300, 505, 40), clip, 1f, false))
                failures.Add("Valid sidebar row was falsely rejected");
            // Partially clipped top & bottom rows MUST stay visible so animation slides smoothly behind clip edge
            if (!IsRowIntersectingClip(new Rectangle(12, 212, 505, 40), clip, 1f, false))
                failures.Add("Partially top-clipped row should remain visible for real-coordinate clipping");
            if (!IsRowIntersectingClip(new Rectangle(12, 1442, 505, 40), clip, 1f, false))
                failures.Add("Partially bottom-clipped row should remain visible for real-coordinate clipping");
            // Fully outside top fixed area / bottom footer MUST be rejected
            if (IsRowIntersectingClip(new Rectangle(12, 160, 505, 40), clip, 1f, false))
                failures.Add("Row completely in top fixed area (y<232) was NOT excluded");
            if (IsRowIntersectingClip(new Rectangle(12, 1466, 505, 40), clip, 1f, false))
                failures.Add("Row completely in bottom footer (y>1460) was NOT excluded");
            // Checkmark / inline action button (narrow width) MUST be rejected
            if (IsValidRowGeometry(new Rectangle(484, 1422, 24, 24), 1f, false))
                failures.Add("Small checkmark button (24x24) was falsely accepted as a row");
            if (IsRowIntersectingClip(new Rectangle(484, 1422, 24, 24), clip, 1f, false))
                failures.Add("Small checkmark button was falsely accepted by clip check");

            // Render-level pixel verification: top/bottom clip & sticky folder isolation
            long nowU = NowUnix();
            var testRows = new List<Row>
            {
                new Row { Box = new Rectangle(12, 232, 505, 34), When = nowU - 60, Folder = true, Key = "ProjectA" },
                new Row { Box = new Rectangle(12, 244, 505, 40), When = nowU - 10, Current = true, Folder = false, Key = "UnderStickyFolder" },
                new Row { Box = new Rectangle(12, 212, 505, 40), When = nowU - 10, Recency = .65f, Folder = false, Key = "TopPartial" },
                new Row { Box = new Rectangle(12, 1442, 505, 40), When = nowU - 10, Recency = .65f, Folder = false, Key = "BottomPartial" }
            };
            using (var bmp = new Bitmap(540, 1528, PixelFormat.Format32bppPArgb))
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(Color.Transparent);
                DrawLiveRows(g, testRows, clip, true, 1.25, 1f);

                // Above clip (top fixed area y=220) and below clip (bottom footer y=1468) MUST have alpha == 0
                if (bmp.GetPixel(100, 220).A != 0)
                    failures.Add("Top fixed area leak: painted alpha=" + bmp.GetPixel(100, 220).A + " at y=220 (<232)");
                if (bmp.GetPixel(100, 1468).A != 0)
                    failures.Add("Bottom footer leak: painted alpha=" + bmp.GetPixel(100, 1468).A + " at y=1468 (>1460)");
                // A partially clipped row retains its translucent plate and glass edge.
                if (bmp.GetPixel(100, 1450).A < 5 || bmp.GetPixel(100, 1450).A > 26 || !HasGlassEdge(bmp, 12, 1450))
                    failures.Add("Bottom partially-clipped row was NOT rendered inside clip at y=1450");
                // Inside sticky folder body (y=248, where thread row UnderStickyFolder overlaps folder y=232..266) MUST NOT have thread bar painted!
                if (bmp.GetPixel(100, 248).A != 0)
                    failures.Add("Thread row painted onto sticky folder row at y=248 (alpha=" + bmp.GetPixel(100, 248).A + ")");
                // The plate and glass edge must resume below the sticky folder.
                if (bmp.GetPixel(100, 274).A < 5 || bmp.GetPixel(100, 274).A > 30 || !HasGlassEdge(bmp, 12, 274))
                    failures.Add("Thread row below sticky folder was NOT rendered at y=274");
            }
        }

        // Recent rows use rank rather than elapsed time. Working rows outlive the rank cutoff.
        {
            var sessions = new List<TrackedSidebarItem>();
            for (int i = 11; i >= 0; i--)
                sessions.Add(new TrackedSidebarItem { When = NowUnix() - 86400L*i,
                    Current = i == 10, Working = i == 1 || i == 11, Key = i.ToString() });
            RankSessions(sessions);
            if (sessions.Count != 10 || !sessions[8].Current || !sessions[9].Working ||
                sessions[7].Recency < .4f || sessions[8].Recency != 0f)
                failures.Add("Sidebar rank cutoff lost a recent, selected or working row");
            for (int i = 1; i < RecentPlateCount; i++)
                if (Math.Abs(sessions[i-1].Recency - sessions[i].Recency - .08f) > .001f)
                    failures.Add("Sidebar rank spacing changed");
        }

        // 3. Test scroll continuity (no hide, no layoutEpoch bump), variable-speed inertia, sticky folder & virtual-list anchor recovery
        {
            long layoutBefore = Interlocked.Read(ref layoutEpoch);
            NotifySidebarScrollActivity(false);
            if (Interlocked.Read(ref layoutEpoch) != layoutBefore)
                failures.Add("Sidebar scroll unexpectedly bumped layoutEpoch (would drop editor/header)");
            if (!IsSidebarScrollTrackingActive())
                failures.Add("NotifySidebarScrollActivity did not activate live tracking");

            var clip = new Rectangle(0, 232, 529, 1228);
            var win = new Rectangle(0, 0, 2560, 1528);
            var engine = new SidebarTrackEngine();
            long nowU = NowUnix();

            // Simulated live DOM positions (moved by variable velocity + inertia tail, NOT fixed wheel steps!)
            var mockRects = new Dictionary<object, Rectangle>();
            var mockAlive = new Dictionary<object, bool>();
            object hCont = "container";
            object hFolderSticky = "folder_sticky";
            object hFolderMoving = "folder_moving";
            object hT1 = "t1", hT2 = "t2", hT3 = "t3", hAnchorOld = "old_anchor";

            mockRects[hCont] = clip;
            mockRects[hFolderSticky] = new Rectangle(12, 232, 505, 34);
            mockRects[hFolderMoving] = new Rectangle(12, 620, 505, 34);
            mockRects[hT1] = new Rectangle(12, 276, 505, 42);
            mockRects[hT2] = new Rectangle(12, 330, 505, 42);
            mockRects[hT3] = new Rectangle(12, 668, 505, 42);
            mockRects[hAnchorOld] = new Rectangle(12, 840, 505, 42);
            foreach (var k in mockRects.Keys) mockAlive[k] = true;

            var initThreads = new List<TrackedSidebarItem>
            {
                new TrackedSidebarItem { Handle = hT1, Key = "T1", When = nowU - 30, Current = true, LiveBox = mockRects[hT1], NominalHeight = 42 },
                new TrackedSidebarItem { Handle = hT2, Key = "T2", When = nowU - 120, LiveBox = mockRects[hT2], NominalHeight = 42 },
                new TrackedSidebarItem { Handle = hT3, Key = "T3", When = nowU - 600, LiveBox = mockRects[hT3], NominalHeight = 42 }
            };
            var initFolders = new List<TrackedSidebarItem>
            {
                new TrackedSidebarItem { Handle = hFolderSticky, Key = "FSticky", Folder = true, When = nowU - 60, LiveBox = mockRects[hFolderSticky], NominalHeight = 34, IsSticky = true },
                new TrackedSidebarItem { Handle = hFolderMoving, Key = "FMoving", Folder = true, When = nowU - 240, LiveBox = mockRects[hFolderMoving], NominalHeight = 34, IsSticky = false }
            };
            var initAnchors = new List<TrackedSidebarItem>
            {
                initThreads[0], initThreads[1], initThreads[2],
                new TrackedSidebarItem { Handle = hAnchorOld, Key = "Old", LiveBox = mockRects[hAnchorOld], NominalHeight = 42 }
            };
            var initNavs = new List<TrackedNavItem>
            {
                new TrackedNavItem { LiveBox = mockRects[hT1] },
                new TrackedNavItem { LiveBox = mockRects[hT2] }
            };
            engine.ReplaceFromScan(initThreads, initFolders, initAnchors, initNavs, clip, new Rectangle(0, 0, 529, 1528), win, layoutBefore, 1f);

            Func<object, ElementProbeResult> mockProbe = delegate(object handle)
            {
                bool alive;
                Rectangle r;
                if (!mockAlive.TryGetValue(handle, out alive) || !alive || !mockRects.TryGetValue(handle, out r))
                    return new ElementProbeResult { Available = false };
                return new ElementProbeResult { Available = true, IsOffscreen = false, Bounds = r };
            };

            // Variable scroll steps + inertia decay tail (real pixel deltas, non-uniform)
            int[] scrollDeltas = new[] { -19, -27, -23, -16, -11, -7, -4, -2, -1, 0 };
            int ver = 1;
            for (int step = 0; step < scrollDeltas.Length; step++)
            {
                int dy = scrollDeltas[step];
                // Advance real simulated positions: sticky folder stays at y=232, moving folder & thread rows shift by dy
                mockRects[hT1] = new Rectangle(12, mockRects[hT1].Y + dy, 505, 42);
                mockRects[hT2] = new Rectangle(12, mockRects[hT2].Y + dy, 505, 42);
                mockRects[hT3] = new Rectangle(12, mockRects[hT3].Y + dy, 505, 42);
                mockRects[hAnchorOld] = new Rectangle(12, mockRects[hAnchorOld].Y + dy, 505, 42);
                mockRects[hFolderMoving] = new Rectangle(12, Math.Max(232, mockRects[hFolderMoving].Y + dy), 505, 34);
                // hFolderSticky intentionally stays pinned at y=232!

                int mdx, mdy;
                bool needRefresh;
                bool ok = engine.StepTick(mockProbe, hCont, clip, out mdx, out mdy, out needRefresh);
                var snap = engine.BuildSnapshot(++ver, step * 14);
                if (!ok || !snap.Valid)
                    failures.Add("Scroll continuity broken at step " + step);
                if (mdy != dy)
                    failures.Add("Real dy mismatch at step " + step + ": expected " + dy + ", got " + mdy);

                // Verify thread rows tracked exact real Y and sticky folder did NOT drift
                Row trackedT2 = null, trackedSticky = null;
                for (int r = 0; r < snap.Rows.Count; r++)
                {
                    if (snap.Rows[r].Key == "T2") trackedT2 = snap.Rows[r];
                    if (snap.Rows[r].Key == "FSticky") trackedSticky = snap.Rows[r];
                }
                if (trackedT2 == null || trackedT2.Box.Y != mockRects[hT2].Y)
                    failures.Add("Thread row T2 position drift at step " + step);
                if (trackedSticky == null || trackedSticky.Box.Y != 232)
                    failures.Add("Sticky folder drifted from y=232 at step " + step);
            }

            // Simulate virtual-list anchor loss (all cached anchors unmounted/recycled) -> must trigger re-anchor and NOT teleport
            mockAlive[hT1] = false;
            mockAlive[hT2] = false;
            mockAlive[hT3] = false;
            mockRects[hAnchorOld] = new Rectangle(12, 1390, 505, 42); // sudden virtual-node recycle teleport (>600px)
            int badDx, badDy;
            bool needRecover;
            bool okAfterLoss = engine.StepTick(mockProbe, hCont, clip, out badDx, out badDy, out needRecover);
            if (okAfterLoss || !needRecover || engine.HasValidAnchors)
                failures.Add("Anchor invalidation/recycle detection failed (should request scoped re-anchor)");

            // Recover with surviving row + newly visible scrolled-in row
            object hTNew = "t_new";
            mockRects[hTNew] = new Rectangle(12, 1320, 505, 42);
            mockAlive[hTNew] = true;
            mockAlive[hT3] = true;
            var recoveredThreads = new List<TrackedSidebarItem>
            {
                new TrackedSidebarItem { Handle = hT3, Key = "T3", When = nowU - 600, LiveBox = mockRects[hT3], NominalHeight = 42 },
                new TrackedSidebarItem { Handle = hTNew, Key = "TNew", When = nowU - 90, LiveBox = mockRects[hTNew], NominalHeight = 42 }
            };
            engine.ReplaceFromScan(recoveredThreads, initFolders, recoveredThreads, initNavs, clip, new Rectangle(0, 0, 529, 1528), win, layoutBefore, 1f);
            mockRects[hT3] = new Rectangle(12, mockRects[hT3].Y - 12, 505, 42);
            mockRects[hTNew] = new Rectangle(12, mockRects[hTNew].Y - 12, 505, 42);
            int recDx, recDy;
            bool recNeed;
            if (!engine.StepTick(mockProbe, hCont, clip, out recDx, out recDy, out recNeed) || recDy != -12)
                failures.Add("Post-recovery anchor tracking failed: recDy=" + recDy);

            // Reset test scroll window so global state stays clean
            Interlocked.Exchange(ref sideScrollActiveUntilMs, 0);
            sideDragActive = false;
        }

        // 3. Test Composer-only plate: oxide.png load, aspect-preserving crop, interior bounds, high center translucency & static cache hits
        using (var compSurf = new LayeredSurface())
        {
            bool loaded = ComposerOxideTexture.EnsureLoaded();
            if (!loaded) failures.Add("oxide.png failed to load from " + BaseDir);

            Rectangle crop = ComposerOxideTexture.ComputeAspectCrop(1400, 1650, 917, 147);
            double cropRatio = (double)crop.Width / Math.Max(1, crop.Height);
            double dstRatio = 917.0 / 147.0;
            if (Math.Abs(cropRatio - dstRatio) > 0.08)
                failures.Add("oxide.png crop aspect mismatch: " + cropRatio.ToString("F2") + " vs " + dstRatio.ToString("F2"));

            int w = 917, h = 147;
            metalBytes = null;
            metalStaticRebuilds = 0;

            // Default: smoked glass 45% + edge copper oxide ON
            EnsureMetalStatic(compSurf, w, h, true, 45, true);
            if (metalStaticRebuilds != 1) failures.Add("Expected initial metalStaticRebuilds=1, got " + metalStaticRebuilds);

            // Cache hit on identical args
            EnsureMetalStatic(compSurf, w, h, true, 45, true);
            if (metalStaticRebuilds != 1) failures.Add("EnsureMetalStatic failed cache hit on identical args");

            // Scope check: strictly zero alpha outside EditorRect (spark margin & outer edges beyond 6px rim shadow)
            Color outTop = compSurf.Bitmap.GetPixel(L + w / 2, 8);
            Color outLeft = compSurf.Bitmap.GetPixel(2, T + h / 2);
            Color outRight = compSurf.Bitmap.GetPixel(L + w + L - 3, T + h / 2);
            if (outTop.A != 0 || outLeft.A != 0 || outRight.A != 0)
                failures.Add(string.Format("Composer plate leaked outside EditorRect: topA={0} leftA={1} rightA={2}", outTop.A, outLeft.A, outRight.A));

            // Center & button-zone translucency check: low alpha so text & buttons remain crisp
            Color centerMid = compSurf.Bitmap.GetPixel(L + w / 2, T + h / 2);
            Color textSpot = compSurf.Bitmap.GetPixel(L + 120, T + 48);
            Color btnSpot = compSurf.Bitmap.GetPixel(L + w / 2, T + h - 28);
            if (centerMid.A == 0 || centerMid.A > 40 || textSpot.A > 42 || btnSpot.A > 42)
                failures.Add(string.Format("Center/button translucency out of range: midA={0} textA={1} btnA={2}", centerMid.A, textSpot.A, btnSpot.A));

            // Edge copper-oxide patina check: inner border band clearly richer than center & stronger with oxide ON than OFF
            int edgeMaxWithOxide = 0;
            for (int sx = 24; sx < w - 24; sx += 16)
            {
                int aTop = compSurf.Bitmap.GetPixel(L + sx, T + 4).A;
                int aBot = compSurf.Bitmap.GetPixel(L + sx, T + h - 5).A;
                if (aTop > edgeMaxWithOxide) edgeMaxWithOxide = aTop;
                if (aBot > edgeMaxWithOxide) edgeMaxWithOxide = aBot;
            }
            if (edgeMaxWithOxide <= centerMid.A + 25)
                failures.Add("Edge patina/vignette did not emphasize border over center: edgeMax=" + edgeMaxWithOxide + " midA=" + centerMid.A);

            // Toggle oxide OFF -> must rebuild once & reduce max edge alpha
            EnsureMetalStatic(compSurf, w, h, true, 45, false);
            if (metalStaticRebuilds != 2) failures.Add("Expected rebuild on oxide toggle, got " + metalStaticRebuilds);
            int edgeMaxNoOxide = 0;
            for (int sx = 24; sx < w - 24; sx += 16)
            {
                int aTop = compSurf.Bitmap.GetPixel(L + sx, T + 4).A;
                int aBot = compSurf.Bitmap.GetPixel(L + sx, T + h - 5).A;
                if (aTop > edgeMaxNoOxide) edgeMaxNoOxide = aTop;
                if (aBot > edgeMaxNoOxide) edgeMaxNoOxide = aBot;
            }
            if (edgeMaxWithOxide <= edgeMaxNoOxide + 8)
                failures.Add("Oxide toggle had insufficient edge effect: with=" + edgeMaxWithOxide + " without=" + edgeMaxNoOxide);

            // Turn both glass and oxide OFF -> interior must be completely clear (A == 0)
            EnsureMetalStatic(compSurf, w, h, false, 0, false);
            if (metalStaticRebuilds != 3) failures.Add("Expected rebuild on plate off, got " + metalStaticRebuilds);
            if (compSurf.Bitmap.GetPixel(L + w / 2, T + h / 2).A != 0)
                failures.Add("Interior alpha was not 0 when glass=off and oxide=off");

            // Resize check -> rebuilds once
            EnsureMetalStatic(compSurf, w + 40, h, true, 45, true);
            if (metalStaticRebuilds != 4) failures.Add("Expected rebuild on resize, got " + metalStaticRebuilds);

            Console.WriteLine(string.Format("ComposerPlate: oxideLoaded={0} midA={1} textA={2} btnA={3} edgeOxideMaxA={4} edgeGlassOnlyMaxA={5} rebuilds={6}",
                loaded, centerMid.A, textSpot.A, btnSpot.A, edgeMaxWithOxide, edgeMaxNoOxide, metalStaticRebuilds));
        }

        // 4. Test TopChrome geometry & DPI scaling + 120-frame performance benchmark (Composer + TopChrome)
        var sc = BuildMockScene(1.25f);
        var topCache = new TopChromeCache();
        metalBytes = null;
        metalStaticRebuilds = 0;
        using (var topSurf = new LayeredSurface())
        using (var compSurf = new LayeredSurface())
        using (var sideSurf = new LayeredSurface())
        {
            topSurf.Ensure(sc.TopChromeBounds.Width, sc.TopChromeBounds.Height);
            sideSurf.Ensure(sc.SidebarClip.Width, sc.SidebarClip.Height);
            // Warm up static caches once
            topCache.EnsureStatic(topSurf, sc);
            RenderComposerInto(compSurf, sc, 0.5);
            var pixels=new int[compSurf.Width*compSurf.Height];
            try{
                animationsPaused=true;
                RenderComposerInto(compSurf,sc,0.6);
                Marshal.Copy(compSurf.Bits,pixels,0,pixels.Length);
                if(Array.Exists(pixels,p=>p!=0))failures.Add("Paused composer retained skin pixels");
            }finally{animationsPaused=false;}
            RenderComposerInto(compSurf,sc,0.7);
            Marshal.Copy(compSurf.Bits,pixels,0,pixels.Length);
            if(!Array.Exists(pixels,p=>(p>>24)!=0))failures.Add("Composer did not return after resume");
            if (topCache.RebuildCount != 1) failures.Add("TopChrome static cache rebuild count unexpected: " + topCache.RebuildCount);
            if (metalStaticRebuilds != 1) failures.Add("Composer static cache rebuild count unexpected: " + metalStaticRebuilds);

            var sw = Stopwatch.StartNew();
            const int frames = 240;
            var timings=new double[frames];
            int overBudget=0;
            for (int i = 0; i < frames; i++)
            {
                long begin=Stopwatch.GetTimestamp();
                double t = 1.0 + i / 120.0;
                if (i % 10 == 0) Interlocked.Exchange(ref lastKeyMs, (long)(t * 1000));
                topCache.EnsureStatic(topSurf, sc);
                TopChromeCache.DrawDynamic(topSurf.Graphics, sc, t, 1.05, 777, false);
                RenderComposerInto(compSurf, sc, t);
                sideSurf.Clear();
                sideSurf.Graphics.ResetClip();
                sideSurf.Graphics.ResetTransform();
                sideSurf.Graphics.TranslateTransform(-sc.SidebarClip.X, -sc.SidebarClip.Y);
                DrawLiveRows(sideSurf.Graphics, sc.Rows, sc.SidebarClip, sc.Busy, t, sc.DpiScale);
                timings[i]=(Stopwatch.GetTimestamp()-begin)*1000.0/Stopwatch.Frequency;
                if(timings[i]>1000.0/120)overBudget++;
            }
            sw.Stop();
            double avgMs = sw.Elapsed.TotalMilliseconds / frames;
            Array.Sort(timings);
            if (topCache.RebuildCount != 1) failures.Add("TopChrome static layer rebuilt during animation!");
            if (metalStaticRebuilds != 1) failures.Add("Composer static layer rebuilt during animation!");
            Console.WriteLine("Offscreen draw, n={0} avg={1:F3}ms p95={2:F3}ms p99={3:F3}ms over8.33={4} staticRebuilds={5}/{6}",
                frames,avgMs,timings[(int)Math.Ceiling(frames*.95)-1],timings[(int)Math.Ceiling(frames*.99)-1],
                overBudget,topCache.RebuildCount,metalStaticRebuilds);
            if (avgMs > 16.0) failures.Add("Render latency exceeded 16ms frame budget: " + avgMs.ToString("F2") + "ms");
        }

        if (failures.Count > 0)
        {
            foreach (var f in failures) Console.Error.WriteLine("FAIL: " + f);
            return 1;
        }
        Console.WriteLine("SELF-TEST PASS: all checks passed.");
        return 0;
    }

    static Scene BuildMockScene(float dpiScale)
    {
        if (InkAtlas == null && Interlocked.CompareExchange(ref InkLoadState, InkLoadBusy, InkLoadIdle)==InkLoadIdle) InkLoadWorker(null);
        var sc = new Scene
        {
            DpiScale = dpiScale,
            WinRect = new Rectangle(0, 0, 1320, 760),
            ClientRect = new Rectangle(0, 0, 1320, 760),
            EditorRect = new Rectangle(340, 560, 917, 147),
            HeaderRect = new Rectangle(340, 36, 940, 44),
            SidebarClip = new Rectangle(0, 72, 309, 622),
            SidebarZone = new Rectangle(0, 0, 309, 760),
            StopRect = new Rectangle(1196, 648, 42, 42),
            ModelRect = new Rectangle(1000, 648, 168, 42),
            Busy = true,
            SidebarValid = true,
            Title = "Profile the rendering loop", Effort = 5, Started = -90, Mock = true
        };
        sc.ChatPanelRect = Rectangle.FromLTRB(310, 80, 1320, 760);
        ComputeTopChromeGeometry(sc, (int)Math.Round(34 * dpiScale));

        int[] ages = { 0, 120, 1800, 10800, 43200, 87000 };
        sc.Rows.Add(new Row { Box = new Rectangle(10, 82, 286, 30), When = NowUnix() - 120, Folder = true });
        for (int j = 0; j < 6; j++)
        {
            var rb = new Rectangle(10, 120 + j * 44, 286, 40);
            if (IsRowIntersectingClip(rb, sc.SidebarClip, dpiScale, false))
            {
                sc.Rows.Add(new Row { Box = rb, When = NowUnix() - ages[j], Current = j == 0, Working = j == 1, Recency = RecentStrength(j) });
                sc.Nav.Add(rb);
                sc.SidebarUnion = sc.SidebarUnion.IsEmpty ? rb : Rectangle.Union(sc.SidebarUnion, rb);
            }
        }
        return sc;
    }

    static int RunRenderCheck(string outPath)
    {
        var sc = BuildMockScene(1.0f);
        using (var canvas = new Bitmap(1320, 760, PixelFormat.Format32bppPArgb))
        using (var g = Graphics.FromImage(canvas))
        using (var topSurf = new LayeredSurface())
        using (var compSurf = new LayeredSurface())
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            // Opaque dark Codex window & chat area (zero whole-window alpha, zero chat-panel oxide overlay)
            using (var winBg = new SolidBrush(Color.FromArgb(255, 13, 13, 15)))
            {
                g.FillRectangle(winBg, 0, 0, 1320, 760);
            }
            using (var sbBg = new SolidBrush(Color.FromArgb(255, 18, 18, 21)))
            {
                g.FillRectangle(sbBg, 0, 34, 309, 726);
            }
            // Opaque composer host backing before our composer-only smoked glass & edge oxide overlay
            using (var edBg = new SolidBrush(Color.FromArgb(255, 22, 22, 25)))
            using (var path = Rim(sc.EditorRect.X, sc.EditorRect.Y, sc.EditorRect.Width, sc.EditorRect.Height, 24))
            {
                g.FillPath(edBg, path);
            }
            // Simulated Windows menu bar, session header, opaque chat messages, sidebar labels & composer text/buttons
            using (var ft = new Font("Microsoft YaHei UI", 14, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                g.DrawString("File     Edit     View     Help", ft, Brushes.Silver, 16, 8);
                g.DrawString("—   □   ×", ft, Brushes.Silver, 1236, 8);
                g.DrawString("jiaohuan-codex-skin", ft, Brushes.Silver, 22, 86);
                g.DrawString("Profile the rendering loop", ft, Brushes.White, 353, 47);
                g.DrawString("main   /   Running", ft, Brushes.LightGray, 1140, 47);
                g.DrawString("The sidebar redraws every border on each scroll event.", ft, Brushes.Gainsboro, 358, 148);
                g.DrawString("I’ll cache the static borders and measure how much time that saves.", ft, Brushes.Silver, 358, 182);
                g.DrawString("Settings", ft, Brushes.Gray, 24, 718);
                g.DrawString("Compare the frame times before and after the change.", ft, Brushes.WhiteSmoke, 366, 582);
                g.DrawString("Include a fast scroll and a window resize.", ft, Brushes.LightGray, 366, 610);
                g.DrawString("+     Default permissions", ft, Brushes.LightGray, 362, 659);
                g.DrawString("High effort", ft, Brushes.LightGray, 1016, 659);
                g.FillEllipse(Brushes.White, 1196, 648, 42, 42);
                g.FillRectangle(Brushes.Black, 1210, 662, 14, 14);
            }
            // Draw Sidebar rows (clipped strictly above footer)
            double t = 1.12;
            Interlocked.Exchange(ref lastKeyMs, (long)((t - 0.05) * 1000));
            DrawRows(g, sc, t);
            g.ResetClip();

            using (var font = new Font("Segoe UI", 14, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                var titles = new[] { "Profile the rendering loop", "Build the skin catalog", "Tune the glass texture", "Review the skin controls", "Check window scaling", "Write release notes" };
                for (int i = 0; i < titles.Length; i++)
                    g.DrawString(titles[i], font, i < 2 ? Brushes.WhiteSmoke : Brushes.Silver, 24, 130 + 44*i);
            }

            // Draw Top Chrome (menu bar hairline + session header dark-steel copper arc + short transition arc)
            var topCache = new TopChromeCache();
            topSurf.Ensure(sc.TopChromeBounds.Width, sc.TopChromeBounds.Height);
            topCache.EnsureStatic(topSurf, sc);
            TopChromeCache.DrawDynamic(topSurf.Graphics, sc, t, 1.04, 777, false);
            g.DrawImageUnscaled(topSurf.Bitmap, sc.TopChromeBounds.X, sc.TopChromeBounds.Y);

            // Draw Composer-only smoked glass + edge copper oxide + dark-steel rim + typing arcs/sparks
            RenderComposerInto(compSurf, sc, t);
            g.DrawImageUnscaled(compSurf.Bitmap, sc.EditorRect.X - L, sc.EditorRect.Y - T);

            string dir = Path.GetDirectoryName(outPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            canvas.Save(outPath, ImageFormat.Png);
            Console.WriteLine("RENDER-CHECK SAVED: " + outPath);
        }
        return 0;
    }
}
