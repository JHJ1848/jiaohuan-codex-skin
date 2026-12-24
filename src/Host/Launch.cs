using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Threading;

internal static partial class Launch
{
    private const string AppTarget = @"shell:AppsFolder\OpenAI.Codex_2p2nqsd0c76g0!App";
    private const string ExpectedPackageFamily = "OpenAI.Codex_2p2nqsd0c76g0";
    private const string HostProcName = "ChatGPT";
    private const string HostExeName = "ChatGPT.exe";
    private const string GlassProcName = "CodexGlass";
    private const string GlassExeName = "CodexGlass.exe";

    private const uint SYNCHRONIZE = 0x00100000;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint TOKEN_QUERY = 0x0008;
    private const int TokenUser = 1;
    private const uint INFINITE = 0xFFFFFFFF;
    private const uint WAIT_OBJECT_0 = 0x00000000;
    private const uint WAIT_TIMEOUT = 0x00000102;
    private const uint WM_QUIT = 0x0012;
    private const int STD_OUTPUT_HANDLE = -11;
    private const int ATTACH_PARENT_PROCESS = -1;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;
    private static readonly IntPtr HWND_MESSAGE = new IntPtr(-3);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    private sealed class HostMatch
    {
        public int Pid;
        public long CreationTime;
        public string ImagePath;
        public string PackageFamily;
    }

    private sealed class ScanResult
    {
        public readonly List<HostMatch> Matches = new List<HostMatch>();
        public readonly List<string> Rejected = new List<string>();
    }

    [STAThread]
    private static int Main(string[] args)
    {
        bool attachOnly = false;
        bool checkOnly = false;

        if (args != null)
        {
            for (int i = 0; i < args.Length; i++)
            {
                string a = args[i];
                if (string.Equals(a, "--attach", StringComparison.OrdinalIgnoreCase))
                    attachOnly = true;
                else if (string.Equals(a, "--check", StringComparison.OrdinalIgnoreCase))
                    checkOnly = true;
            }
        }

        string launcherPath = Path.GetFullPath(Assembly.GetExecutingAssembly().Location);
        string baseDir = Path.GetDirectoryName(launcherPath) ?? ".";
        string glassPath = Path.GetFullPath(Path.Combine(baseDir, GlassExeName));
        int sessionId = Process.GetCurrentProcess().SessionId;
        SecurityIdentifier userSid = GetCurrentUserSid();
        string mutexName = @"Local\CodexGlass.Launcher." + (userSid != null ? userSid.Value : "default");

        if (checkOnly)
            return RunCheck(launcherPath, glassPath, sessionId, userSid, mutexName);

        bool createdNew;
        using (Mutex mutex = new Mutex(true, mutexName, out createdNew))
        {
            if (!createdNew)
            {
                if (!attachOnly)
                    ActivateHost();
                return 0;
            }

            try
            {
                return RunGuard(baseDir, glassPath, sessionId, userSid, attachOnly);
            }
            finally
            {
                try { mutex.ReleaseMutex(); } catch { }
            }
        }
    }

    private static int RunCheck(string launcherPath, string glassPath, int sessionId, SecurityIdentifier userSid, string mutexName)
    {
        EnsureConsoleAttached();

        bool glassExists = File.Exists(glassPath);
        ScanResult hostScan = ScanHosts(sessionId, userSid);
        int runningGlassPid = FindRunningGlassPid(glassPath, sessionId, userSid);
        bool launcherActive = IsMutexActive(mutexName);

        Console.WriteLine("launcher=" + launcherPath);
        Console.WriteLine("app_target=" + AppTarget);
        Console.WriteLine("expected_package=" + ExpectedPackageFamily);
        Console.WriteLine("session_id=" + sessionId);
        Console.WriteLine("user_sid=" + (userSid != null ? userSid.Value : "unknown"));
        Console.WriteLine("glass_path=" + glassPath);
        Console.WriteLine("glass_exists=" + glassExists);
        Console.WriteLine("glass_running_pid=" + (runningGlassPid > 0 ? runningGlassPid.ToString() : "none"));
        Console.WriteLine("launcher_mutex_active=" + launcherActive);
        Console.WriteLine("host_count=" + hostScan.Matches.Count);

        for (int i = 0; i < hostScan.Matches.Count; i++)
        {
            HostMatch m = hostScan.Matches[i];
            Console.WriteLine("host[" + i + "]=pid:" + m.Pid + " pkg:" + m.PackageFamily + " path:" + m.ImagePath);
        }
        for (int i = 0; i < hostScan.Rejected.Count; i++)
        {
            Console.WriteLine("rejected[" + i + "]=" + hostScan.Rejected[i]);
        }

        return glassExists ? 0 : 2;
    }

    private static int RunGuard(string baseDir, string glassPath, int sessionId, SecurityIdentifier userSid, bool attachOnly)
    {
        if (!File.Exists(glassPath))
            return 2;

        HostMatch host;
        if (attachOnly)
        {
            host = FindOldestHost(sessionId, userSid);
            if (host == null)
                return 0;
        }
        else
        {
            if (!ActivateHost())
                return 1;

            host = WaitForHostStart(sessionId, userSid, 30000);
            if (host == null)
                return 1;
        }

        Process ownedGlass = null;
        IntPtr glassHandle = IntPtr.Zero;
        bool closeGlassHandle = false;
        int glassPid = 0;

        try
        {
            int existingGlassPid = FindRunningGlassPid(glassPath, sessionId, userSid);
            if (existingGlassPid > 0)
            {
                glassHandle = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, existingGlassPid);
                if (glassHandle != IntPtr.Zero)
                {
                    closeGlassHandle = true;
                    glassPid = existingGlassPid;
                }
            }

            if (glassHandle == IntPtr.Zero)
            {
                ProcessStartInfo psi = new ProcessStartInfo(glassPath);
                psi.UseShellExecute = false;
                psi.WorkingDirectory = baseDir;
                ownedGlass = Process.Start(psi);
                if (ownedGlass == null)
                    return 3;
                glassHandle = ownedGlass.Handle;
                glassPid = ownedGlass.Id;
            }

            WaitUntilHostOrGlassExits(glassHandle, sessionId, userSid);

            if (ownedGlass != null && WaitForSingleObject(glassHandle, 0) == WAIT_TIMEOUT)
                GracefulQuitGlass(ownedGlass, glassHandle, glassPid);

            return 0;
        }
        finally
        {
            if (closeGlassHandle && glassHandle != IntPtr.Zero)
                CloseHandle(glassHandle);
            if (ownedGlass != null)
                ownedGlass.Dispose();
        }
    }

    private static void WaitUntilHostOrGlassExits(IntPtr glassHandle, int sessionId, SecurityIdentifier userSid)
    {
        while (true)
        {
            if (WaitForSingleObject(glassHandle, 0) != WAIT_TIMEOUT)
                return;

            HostMatch host = FindOldestHost(sessionId, userSid);
            if (host == null)
            {
                if (WaitForSingleObject(glassHandle, 600) != WAIT_TIMEOUT)
                    return;
                host = FindOldestHost(sessionId, userSid);
                if (host == null)
                    return;
            }

            IntPtr hostHandle = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, host.Pid);
            if (hostHandle == IntPtr.Zero)
            {
                if (WaitForSingleObject(glassHandle, 250) != WAIT_TIMEOUT)
                    return;
                continue;
            }

            try
            {
                if (!IsVerifiedHostHandle(hostHandle, userSid))
                    continue;

                IntPtr[] handles = new IntPtr[] { glassHandle, hostHandle };
                uint wait = WaitForMultipleObjects(2, handles, false, INFINITE);
                if (wait == WAIT_OBJECT_0)
                    return;
                if (wait != WAIT_OBJECT_0 + 1)
                    return;
            }
            finally
            {
                CloseHandle(hostHandle);
            }
        }
    }

    private static void GracefulQuitGlass(Process glassProc, IntPtr glassHandle, int glassPid)
    {
        if (WaitForSingleObject(glassHandle, 0) != WAIT_TIMEOUT)
            return;

        HashSet<uint> uiThreads = CollectProcessWindowThreads((uint)glassPid);
        foreach (uint tid in uiThreads)
            PostThreadMessage(tid, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);

        if (uiThreads.Count > 0 && WaitForSingleObject(glassHandle, 2000) == WAIT_OBJECT_0)
            return;

        if (WaitForSingleObject(glassHandle, 0) != WAIT_TIMEOUT)
        {
            uint mainTid = FindEarliestThreadId(glassProc);
            if (mainTid != 0 && !uiThreads.Contains(mainTid))
                PostThreadMessage(mainTid, WM_QUIT, UIntPtr.Zero, IntPtr.Zero);

            WaitForSingleObject(glassHandle, 3000);
        }
    }

    private static HashSet<uint> CollectProcessWindowThreads(uint targetPid)
    {
        HashSet<uint> tids = new HashSet<uint>();

        EnumWindows(delegate(IntPtr hWnd, IntPtr lParam)
        {
            uint pid;
            uint tid = GetWindowThreadProcessId(hWnd, out pid);
            if (tid != 0 && pid == targetPid)
                tids.Add(tid);
            return true;
        }, IntPtr.Zero);

        IntPtr msgWnd = IntPtr.Zero;
        while (true)
        {
            msgWnd = FindWindowEx(HWND_MESSAGE, msgWnd, null, null);
            if (msgWnd == IntPtr.Zero)
                break;
            uint pid;
            uint tid = GetWindowThreadProcessId(msgWnd, out pid);
            if (tid != 0 && pid == targetPid)
                tids.Add(tid);
        }

        return tids;
    }

    private static uint FindEarliestThreadId(Process proc)
    {
        uint bestTid = 0;
        DateTime earliest = DateTime.MaxValue;
        try
        {
            proc.Refresh();
            foreach (ProcessThread t in proc.Threads)
            {
                try
                {
                    uint tid = (uint)t.Id;
                    if (bestTid == 0)
                        bestTid = tid;
                    DateTime start = t.StartTime;
                    if (start < earliest)
                    {
                        earliest = start;
                        bestTid = tid;
                    }
                }
                catch { }
            }
        }
        catch { }
        return bestTid;
    }

    private static bool ActivateHost()
    {
        try
        {
            ProcessStartInfo psi = new ProcessStartInfo(AppTarget);
            psi.UseShellExecute = true;
            using (Process p = Process.Start(psi)) { }
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static HostMatch WaitForHostStart(int sessionId, SecurityIdentifier userSid, int timeoutMs)
    {
        Stopwatch sw = Stopwatch.StartNew();
        while (true)
        {
            HostMatch host = FindOldestHost(sessionId, userSid);
            if (host != null)
                return host;
            if (sw.ElapsedMilliseconds >= timeoutMs)
                return null;
            Thread.Sleep(250);
        }
    }

    private static HostMatch FindOldestHost(int sessionId, SecurityIdentifier userSid)
    {
        ScanResult scan = ScanHosts(sessionId, userSid);
        HostMatch oldest = null;
        for (int i = 0; i < scan.Matches.Count; i++)
        {
            HostMatch m = scan.Matches[i];
            if (oldest == null || m.CreationTime < oldest.CreationTime)
                oldest = m;
        }
        return oldest;
    }

    private static ScanResult ScanHosts(int sessionId, SecurityIdentifier userSid)
    {
        ScanResult result = new ScanResult();
        Process[] procs = Process.GetProcessesByName(HostProcName);
        for (int i = 0; i < procs.Length; i++)
        {
            Process p = procs[i];
            try
            {
                int pid = p.Id;
                if (p.SessionId != sessionId)
                {
                    result.Rejected.Add("pid:" + pid + " reason:different_session");
                    continue;
                }

                IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero)
                {
                    result.Rejected.Add("pid:" + pid + " reason:open_failed");
                    continue;
                }

                try
                {
                    HostMatch match;
                    string reason;
                    if (TryVerifyHostHandle(hProc, pid, userSid, out match, out reason))
                        result.Matches.Add(match);
                    else
                        result.Rejected.Add("pid:" + pid + " reason:" + reason);
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }
        return result;
    }

    private static bool IsVerifiedHostHandle(IntPtr hProc, SecurityIdentifier userSid)
    {
        HostMatch ignored;
        string reason;
        return TryVerifyHostHandle(hProc, 0, userSid, out ignored, out reason);
    }

    private static bool TryVerifyHostHandle(IntPtr hProc, int pid, SecurityIdentifier currentUserSid, out HostMatch match, out string reason)
    {
        match = null;
        reason = null;

        if (!IsSameUser(hProc, currentUserSid))
        {
            reason = "different_user";
            return false;
        }

        string pkgFamily = GetProcessPackageFamilyName(hProc);
        if (!string.Equals(pkgFamily, ExpectedPackageFamily, StringComparison.OrdinalIgnoreCase))
        {
            reason = string.IsNullOrEmpty(pkgFamily) ? "no_package" : ("package_mismatch:" + pkgFamily);
            return false;
        }

        string imagePath = QueryProcessImagePath(hProc);
        if (string.IsNullOrEmpty(imagePath))
        {
            reason = "path_unavailable";
            return false;
        }

        if (!string.Equals(Path.GetFileName(imagePath), HostExeName, StringComparison.OrdinalIgnoreCase))
        {
            reason = "exe_mismatch:" + imagePath;
            return false;
        }

        if (!IsPathInOfficialPackage(hProc, imagePath))
        {
            reason = "path_outside_package:" + imagePath;
            return false;
        }

        long created, exit, kernel, user;
        if (!GetProcessTimes(hProc, out created, out exit, out kernel, out user))
            created = long.MaxValue;

        match = new HostMatch();
        match.Pid = pid;
        match.CreationTime = created;
        match.ImagePath = imagePath;
        match.PackageFamily = pkgFamily;
        return true;
    }

    private static bool IsPathInOfficialPackage(IntPtr hProc, string imagePath)
    {
        string normalizedImage;
        try { normalizedImage = Path.GetFullPath(imagePath); }
        catch { return false; }

        string pkgFull = GetProcessPackageFullName(hProc);
        if (!string.IsNullOrEmpty(pkgFull))
        {
            string pkgRoot = GetPackagePath(pkgFull);
            if (!string.IsNullOrEmpty(pkgRoot))
            {
                try
                {
                    string normalizedRoot = Path.GetFullPath(pkgRoot);
                    if (!normalizedRoot.EndsWith("\\", StringComparison.Ordinal))
                        normalizedRoot += "\\";
                    return normalizedImage.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase);
                }
                catch { }
            }
        }

        string windowsApps = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
            @"WindowsApps\OpenAI.Codex_");
        bool underWindowsApps = normalizedImage.StartsWith(windowsApps, StringComparison.OrdinalIgnoreCase)
            || (normalizedImage.Length > 28
                && char.IsLetter(normalizedImage[0])
                && normalizedImage.Substring(1).StartsWith(@":\WindowsApps\OpenAI.Codex_", StringComparison.OrdinalIgnoreCase));
        return underWindowsApps
            && normalizedImage.IndexOf("__2p2nqsd0c76g0\\", StringComparison.OrdinalIgnoreCase) >= 0;
    }

    private static int FindRunningGlassPid(string glassPath, int sessionId, SecurityIdentifier userSid)
    {
        int foundPid = 0;
        Process[] procs = Process.GetProcessesByName(GlassProcName);
        for (int i = 0; i < procs.Length; i++)
        {
            Process p = procs[i];
            try
            {
                if (foundPid != 0 || p.SessionId != sessionId)
                    continue;
                int pid = p.Id;
                IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
                if (hProc == IntPtr.Zero)
                    continue;
                try
                {
                    if (!IsSameUser(hProc, userSid))
                        continue;
                    string imagePath = QueryProcessImagePath(hProc);
                    if (!string.IsNullOrEmpty(imagePath)
                        && string.Equals(Path.GetFullPath(imagePath), glassPath, StringComparison.OrdinalIgnoreCase))
                    {
                        foundPid = pid;
                    }
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
            catch { }
            finally
            {
                p.Dispose();
            }
        }
        return foundPid;
    }

    private static bool IsMutexActive(string mutexName)
    {
        Mutex existing = null;
        try
        {
            if (Mutex.TryOpenExisting(mutexName, out existing))
                return true;
        }
        catch { }
        finally
        {
            if (existing != null)
                existing.Dispose();
        }
        return false;
    }

    private static SecurityIdentifier GetCurrentUserSid()
    {
        try
        {
            using (WindowsIdentity id = WindowsIdentity.GetCurrent())
            {
                return id != null ? id.User : null;
            }
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSameUser(IntPtr hProc, SecurityIdentifier currentUserSid)
    {
        if (currentUserSid == null)
            return false;

        IntPtr hToken;
        if (!OpenProcessToken(hProc, TOKEN_QUERY, out hToken))
            return false;

        try
        {
            int len;
            GetTokenInformation(hToken, TokenUser, IntPtr.Zero, 0, out len);
            if (len <= 0)
                return false;

            IntPtr buf = Marshal.AllocHGlobal(len);
            try
            {
                if (!GetTokenInformation(hToken, TokenUser, buf, len, out len))
                    return false;
                IntPtr sidPtr = Marshal.ReadIntPtr(buf);
                SecurityIdentifier procSid = new SecurityIdentifier(sidPtr);
                return procSid.Equals(currentUserSid);
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        finally
        {
            CloseHandle(hToken);
        }
    }

    private static string GetProcessPackageFamilyName(IntPtr hProc)
    {
        uint len = 256;
        StringBuilder sb = new StringBuilder((int)len);
        int rc = GetPackageFamilyName(hProc, ref len, sb);
        if (rc == ERROR_INSUFFICIENT_BUFFER && len > 0)
        {
            sb = new StringBuilder((int)len);
            rc = GetPackageFamilyName(hProc, ref len, sb);
        }
        return rc == 0 ? sb.ToString() : null;
    }

    private static string GetProcessPackageFullName(IntPtr hProc)
    {
        uint len = 256;
        StringBuilder sb = new StringBuilder((int)len);
        int rc = GetPackageFullName(hProc, ref len, sb);
        if (rc == ERROR_INSUFFICIENT_BUFFER && len > 0)
        {
            sb = new StringBuilder((int)len);
            rc = GetPackageFullName(hProc, ref len, sb);
        }
        return rc == 0 ? sb.ToString() : null;
    }

    private static string GetPackagePath(string packageFullName)
    {
        uint len = 1024;
        StringBuilder sb = new StringBuilder((int)len);
        int rc = GetPackagePathByFullName(packageFullName, ref len, sb);
        if (rc == ERROR_INSUFFICIENT_BUFFER && len > 0)
        {
            sb = new StringBuilder((int)len);
            rc = GetPackagePathByFullName(packageFullName, ref len, sb);
        }
        return rc == 0 ? sb.ToString() : null;
    }

    private static string QueryProcessImagePath(IntPtr hProc)
    {
        uint size = 1024;
        StringBuilder sb = new StringBuilder((int)size);
        if (QueryFullProcessImageName(hProc, 0, sb, ref size))
            return sb.ToString();
        if (Marshal.GetLastWin32Error() == ERROR_INSUFFICIENT_BUFFER)
        {
            size = 32768;
            sb = new StringBuilder((int)size);
            if (QueryFullProcessImageName(hProc, 0, sb, ref size))
                return sb.ToString();
        }
        return null;
    }

    private static void EnsureConsoleAttached()
    {
        IntPtr hOut = GetStdHandle(STD_OUTPUT_HANDLE);
        if (hOut == IntPtr.Zero || hOut == new IntPtr(-1) || GetFileType(hOut) == 0)
            AttachConsole(ATTACH_PARENT_PROCESS);
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint desiredAccess, bool inheritHandle, int processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int tokenInformationClass, IntPtr tokenInformation, int tokenInformationLength, out int returnLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFamilyName(IntPtr hProcess, ref uint packageFamilyNameLength, StringBuilder packageFamilyName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackageFullName(IntPtr hProcess, ref uint packageFullNameLength, StringBuilder packageFullName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetPackagePathByFullName(string packageFullName, ref uint pathLength, StringBuilder path);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(IntPtr hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(IntPtr hProcess, out long creationTime, out long exitTime, out long kernelTime, out long userTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, bool bWaitAll, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(IntPtr hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool AttachConsole(int dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr GetStdHandle(int nStdHandle);

    [DllImport("kernel32.dll")]
    private static extern uint GetFileType(IntPtr hFile);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hWndParent, IntPtr hWndChildAfter, string lpszClass, string lpszWindow);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostThreadMessage(uint idThread, uint msg, UIntPtr wParam, IntPtr lParam);
}
