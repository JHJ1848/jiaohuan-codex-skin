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
    readonly OverlayPane topPane = new OverlayPane();
    readonly LayeredSurface composerSurface = new LayeredSurface();
    readonly TopChromeCache topCache = new TopChromeCache();

    NotifyIcon tray;
    ToolStripMenuItem miPlateToggle, miPlate0, miPlate25, miPlate45, miPlate65, miOxideToggle, miTopChromeToggle;

    bool topChromeEnabled = true;


    IntPtr winEventFg = IntPtr.Zero;
    IntPtr winEventMove = IntPtr.Zero;
    IntPtr winEventLoc = IntPtr.Zero;
    WinEventDelegate winEventProc;

    bool sideDragging;
    Point sideDownPt;

    volatile bool running = true;
    volatile bool timerHighRes = false;
    volatile int targetFrameIntervalMs = 120;

    Scene live = new Scene();
    Scene shown;
    long lastSideVersion = -1;
    double lastSideDrawSec = -1;
    double lastTopDrawSec = -1, lastFullChrome=-1;
    Point lastHoverPtr = Point.Empty;
    Rectangle lastHoverBox = Rectangle.Empty;

    bool hasObservedState = false;
    bool prevBusyState = false;
    string prevTitleState = "";
    double chromeArcStartSec = -10;
    int chromeArcSeed = 101;
    bool chromeArcWasFinish = false;

    int frameCount;
    long fpsStartMs;
    bool reportedOk;
}
