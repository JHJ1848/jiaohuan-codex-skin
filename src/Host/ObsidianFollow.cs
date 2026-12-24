using System;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Threading;
using System.Windows.Forms;

// Build alongside Launch.cs so both entry points use the same package and SID checks.
internal static partial class Launch
{
    internal static int FollowCodex(EventWaitHandle stop, string home)
    {
        SecurityIdentifier sid = GetCurrentUserSid();
        if (sid == null) return 3;
        int sessionId;
        using (Process me = Process.GetCurrentProcess()) sessionId = me.SessionId;
        var guard = @"Local\CodexGlass.Launcher." + sid.Value;
        string launcher = Path.Combine(home, "LaunchCodex.exe");
        string glass = Path.Combine(home, GlassExeName);
        while (!stop.WaitOne(0))
        {
            IntPtr handle = IntPtr.Zero;
            try
            {
                HostMatch oldest = FindOldestHost(sessionId, sid);
                if (oldest == null) { stop.WaitOne(1500); continue; }
                handle = OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, false, oldest.Pid);
                HostMatch current;
                string reason;
                if (handle == IntPtr.Zero || !TryVerifyHostHandle(handle, oldest.Pid, sid, out current, out reason) ||
                    oldest.CreationTime != current.CreationTime)
                { stop.WaitOne(750); continue; }
                if (stop.WaitOne(0)) return 0;
                if (!IsMutexActive(guard) && !IsMutexActive(@"Local\ObsidianArcCodex") &&
                    FindRunningGlassPid(glass, sessionId, sid) == 0)
                {
                    // Attach only. Never invoke the normal launcher path that opens Codex.
                    var request = new ProcessStartInfo(launcher, "--attach");
                    request.WorkingDirectory = home;
                    request.UseShellExecute = false;
                    request.CreateNoWindow = true;
                    request.WindowStyle = ProcessWindowStyle.Hidden;
                    using (Process child = Process.Start(request))
                    {
                        if (child == null || (child.WaitForExit(550) && child.ExitCode != 0))
                        { stop.WaitOne(5000); continue; }
                    }
                }
                // No repeated polling while the host runs. A manual tray exit lasts
                // for the remaining lifetime of this Codex process.
                IntPtr[] handles = { stop.SafeWaitHandle.DangerousGetHandle(), handle };
                uint result = WaitForMultipleObjects(2, handles, false, INFINITE);
                GC.KeepAlive(stop);
                if (result == WAIT_OBJECT_0) return 0;
                stop.WaitOne(result == WAIT_OBJECT_0 + 1 ? 1000 : 3500);
            }
            catch (Exception) { stop.WaitOne(5000); }
            finally { if (handle != IntPtr.Zero) CloseHandle(handle); }
        }
        return 0;
    }
    internal static bool WatchActive(string name) { return IsMutexActive(name); }
    internal static void CheckConsole() { EnsureConsoleAttached(); }
}

internal static class ObsidianFollow
{
    const string Title = "Codex · " + Skin.Name;
    const string Program = "ObsidianFollow.exe";
    static readonly string[] RuntimeFiles = Skin.RuntimeFiles;
    static readonly string Source = Path.GetDirectoryName(Assembly.GetExecutingAssembly().Location);
    static readonly string Home = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData, Environment.SpecialFolderOption.DoNotVerify), "CodexObsidian");
    static readonly string Target = Path.Combine(Home, Program);
    static readonly string AutoLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Startup, Environment.SpecialFolderOption.DoNotVerify), "Codex " + Skin.Name + " - 跟随启动.lnk");
    static readonly string SettingsLink = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs, Environment.SpecialFolderOption.DoNotVerify), "Codex " + Skin.Name + " - 跟随设置.lnk");
    static readonly string Unique = @"Local\CodexObsidian.Follow." + WindowsIdentity.GetCurrent().User.Value;
    static readonly string StopName = Unique + ".Stop";
    static bool SamePath(string a, string b)
    {
        return !String.IsNullOrEmpty(a) && !String.IsNullOrEmpty(b) &&
            String.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase);
    }
    static bool SameFile(string a, string b)
    {
        if (SamePath(a,b)) return true;
        using (FileStream x = File.OpenRead(a))
        using (FileStream y = File.OpenRead(b))
        using (var algo = System.Security.Cryptography.SHA256.Create())
        {
            if (x.Length != y.Length) return false;
            return Convert.ToBase64String(algo.ComputeHash(x)) == Convert.ToBase64String(algo.ComputeHash(y));
        }
    }
    static bool Shortcut(string path, string args, bool create)
    {
        bool exists = File.Exists(path);
        if (!exists && !create) return false;
        if (create) Directory.CreateDirectory(Path.GetDirectoryName(path));
        object shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell", true));
        object entry = null;
        try
        {
            entry = ((dynamic)shell).CreateShortcut(path);
            dynamic lnk = entry;
            if (exists)
            {
                if (!SamePath((string)lnk.TargetPath, Target) || ((string)lnk.Arguments ?? "") != args)
                    throw new IOException("存在其他同名快捷方式，已保留原文件。\r\n" + path);
                return true;
            }
            lnk.TargetPath = Target;
            lnk.Arguments = args;
            lnk.WorkingDirectory = Home;
            lnk.Description = args == "--watch" ? "登录后等待 Codex 启动，再加载" + Skin.Name + "。不会打开 Codex。" : "启用或关闭" + Skin.Name + "跟随启动";
            lnk.Save();
            if (!File.Exists(path)) throw new IOException("没有创建快捷方式。");
            return true;
        }
        finally
        {
            if (entry != null) Marshal.FinalReleaseComObject(entry);
            Marshal.FinalReleaseComObject(shell);
        }
    }
    static bool Enabled() { return Shortcut(AutoLink,"--watch",false); }
    static int Watch()
    {
        if (!SamePath(Assembly.GetExecutingAssembly().Location,Target) || !Enabled()) return 4;
        bool first;
        using (var mutex = new Mutex(true,Unique,out first))
        {
            if (!first) return 0;
            try
            {
                using (var stop = new EventWaitHandle(false,EventResetMode.ManualReset,StopName))
                {
                    if (!File.Exists(AutoLink)) return 0;
                    return Launch.FollowCodex(stop, Home);
                }
            }
            finally { mutex.ReleaseMutex(); }
        }
    }
    static void StopWatcher()
    {
        EventWaitHandle stop;
        if (EventWaitHandle.TryOpenExisting(StopName,out stop))
            using(stop){stop.Set();}
        for(int i=0;i<65 && Launch.WatchActive(Unique);i++)Thread.Sleep(50);
        if(Launch.WatchActive(Unique))throw new IOException("跟随程序还在退出。请稍后再试。");
    }
    static void Disable()
    {
        if (Enabled()) File.Delete(AutoLink);
        StopWatcher();
    }
    static void Install()
    {
        bool enabled=Enabled();
        bool settings=Shortcut(SettingsLink,"",false);
        if (Directory.Exists(Home) && (File.GetAttributes(Home) & FileAttributes.ReparsePoint)!=0)
            throw new IOException("安装目录为链接。请使用普通文件夹。");
        string self = Assembly.GetExecutingAssembly().Location;
        string[] sources = new string[RuntimeFiles.Length+1];
        for (int i=0;i<RuntimeFiles.Length;i++) sources[i]=Path.Combine(Source,RuntimeFiles[i]);
        sources[sources.Length-1]=self;
        for (int i=0;i<sources.Length;i++)
        {
            string file=sources[i], target=Path.Combine(Home,i<RuntimeFiles.Length ? RuntimeFiles[i] : Program);
            if (!File.Exists(file)) throw new FileNotFoundException("请完整解压所有文件。缺少 " + Path.GetFileName(file));
            if (File.Exists(target) && !SameFile(file,target))
                throw new IOException("发现不同版本，未覆盖现有文件。\r\n" + target);
        }
        Directory.CreateDirectory(Home);
        for (int i=0;i<sources.Length;i++)
        {
            string name=i<RuntimeFiles.Length?RuntimeFiles[i]:Program;
            string target=Path.Combine(Home,name);
            if (!File.Exists(target)) File.Copy(sources[i],target,false);
        }
        try
        {
            Shortcut(SettingsLink,"",true);
            Shortcut(AutoLink,"--watch",true);
            if (!Launch.WatchActive(Unique))
            {
                var info=new ProcessStartInfo(Target,"--watch");
                info.UseShellExecute=false;
                info.WorkingDirectory=Home;
                info.CreateNoWindow=true;
                info.WindowStyle=ProcessWindowStyle.Hidden;
                using (Process child=Process.Start(info))
                {
                    for(int i=0;i<70 && !Launch.WatchActive(Unique) && child!=null && !child.HasExited;i++) Thread.Sleep(50);
                    if (!Launch.WatchActive(Unique))throw new IOException("跟随程序未能启动。");
                }
            }
        }
        catch
        {
            if (!enabled && Enabled()) File.Delete(AutoLink);
            if (!settings && Shortcut(SettingsLink,"",false)) File.Delete(SettingsLink);
            throw;
        }
    }
    static void Report()
    {
        Launch.CheckConsole();
        Console.WriteLine("startup=" + Enabled() + " watcher=" + Launch.WatchActive(Unique)
            + " settings=" + Shortcut(SettingsLink,"",false) + " installed=" + File.Exists(Target));
    }
    [STAThread]
    static int Main(string[] args)
    {
        string mode=args.Length==0?"":args[0];
        try
        {
            if (mode=="--watch") return Watch();
            if (mode=="--status"){Report();return 0;}
            if (mode=="--install"){Install();Report();return 0;}
            if (mode=="--disable"){Disable();Report();return 0;}
            if (mode!="")return 2;
            Application.EnableVisualStyles();
            bool on=Enabled();
            string question=on ?
                "已启用跟随启动。要关闭吗？\r\n\r\n关闭后不会再随登录启动跟随程序。当前正在运行的特效可在系统托盘中退出。" :
                "安装并启用跟随启动？\r\n\r\n登录 Windows 后，跟随程序会等待你打开 Codex，再加载特效。它不会主动打开 Codex。\r\n\r\n仅影响当前用户，文件保存在\r\n" + Home + "\r\n\r\n可从开始菜单打开“Codex " + Skin.Name + " - 跟随设置”随时关闭。";
            if(MessageBox.Show(question,Title,MessageBoxButtons.YesNo,MessageBoxIcon.Question,MessageBoxDefaultButton.Button2)!=DialogResult.Yes) return 0;
            if(on)Disable();else Install();
            MessageBox.Show(on?"已关闭跟随启动。":"已启用。以后从原版图标打开 Codex 就能加载特效。",Title,MessageBoxButtons.OK,MessageBoxIcon.Information);
            return 0;
        }
        catch(Exception ex)
        {
            if(mode=="")MessageBox.Show(ex.Message,Title,MessageBoxButtons.OK,MessageBoxIcon.Warning);
            else if(mode!="--watch"){Launch.CheckConsole();Console.Error.WriteLine(ex.Message);}
            return 1;
        }
    }
}
