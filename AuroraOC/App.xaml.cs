using System.IO;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using AuroraOC.Interop;

namespace AuroraOC;

public partial class App : Application
{
    private const string ShowEventName = "AuroraOC_ShowWindow";
    private Mutex? _instanceMutex;
    private EventWaitHandle? _showEvent;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnUnhandledException;

        bool selfTest = e.Args.Any(a => a.Equals("--selftest", StringComparison.OrdinalIgnoreCase));
        bool autoStarted = e.Args.Any(a => a.Equals(AutoStart.AutoStartArgument, StringComparison.OrdinalIgnoreCase));

        // Single instance. An elevated hand-off from a read-only window needs the
        // old instance a moment to release the mutex, hence the short wait.
        var mutex = new Mutex(false, "AuroraOC_SingleInstance");
        bool acquired;
        try
        {
            acquired = mutex.WaitOne(1200);
        }
        catch (AbandonedMutexException)
        {
            acquired = true; // previous owner died -> we own it now
        }

        if (!acquired)
        {
            mutex.Dispose();
            if (selfTest)
            {
                try
                {
                    File.WriteAllText(GetOutPath(e.Args), "Aurora OC 自检未执行：已有实例正在运行。\n", new UTF8Encoding(false));
                }
                catch
                {
                    // ignored
                }
                Shutdown(9);
            }
            else
            {
                // Manual launch while the app lives in the tray: ask the running
                // instance to bring its console window to the front.
                if (!autoStarted)
                {
                    try
                    {
                        using var ev = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
                        ev.Set();
                    }
                    catch
                    {
                        // ignored
                    }
                }
                Shutdown(0);
            }
            return;
        }
        _instanceMutex = mutex;

        if (selfTest)
        {
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            int code = RunSelfTest(e.Args, out string report, out string outPath);
            try
            {
                File.WriteAllText(outPath, report, new UTF8Encoding(false));
            }
            catch
            {
                // ignored
            }
            ReleaseInstanceMutex();
            Shutdown(code);
            return;
        }

        // Windows logoff / shutdown is a clean shutdown: keep the saved profile
        // so it is re-applied on the next logon.
        SessionEnding += (_, _) => StateStore.RemoveLock();

        var window = new MainWindow(autoStarted);
        MainWindow = window;
        window.Show();

        // Background listener: a second manual launch signals us to show the window.
        try
        {
            _showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);
            var listener = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        if (!_showEvent.WaitOne()) break;
                        Current?.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (Current?.MainWindow is MainWindow mw) mw.ShowFromExternal();
                        }));
                    }
                    catch
                    {
                        break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "AuroraOC-ShowListener"
            };
            listener.Start();
        }
        catch
        {
            // ignored
        }
    }

    private static string GetOutPath(string[] args)
    {
        string outPath = Path.Combine(AppContext.BaseDirectory, "selftest-result.txt");
        for (int i = 0; i < args.Length; i++)
        {
            if (args[i].Equals("--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
                outPath = args[i + 1];
        }
        return outPath;
    }

    public static void ReleaseInstanceMutex()
    {
        if (Current is App app && app._instanceMutex != null)
        {
            try { app._instanceMutex.ReleaseMutex(); } catch { /* not owned */ }
            app._instanceMutex.Dispose();
            app._instanceMutex = null;
        }
    }

    private static int RunSelfTest(string[] args, out string report, out string outPath)
    {
        var sb = new StringBuilder();
        outPath = Path.Combine(AppContext.BaseDirectory, "selftest-result.txt");

        int coreOff = 120;
        int memOff = 400;
        bool testPower = false;

        var nums = new List<int>();
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--selftest", StringComparison.OrdinalIgnoreCase)) continue;
            if (a.Equals("--out", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                outPath = args[++i];
                continue;
            }
            if (a.Equals("--power", StringComparison.OrdinalIgnoreCase))
            {
                testPower = true;
                continue;
            }
            if (int.TryParse(a, out int v)) nums.Add(v);
        }
        if (nums.Count >= 1) coreOff = nums[0];
        if (nums.Count >= 2) memOff = nums[1];

        sb.AppendLine($"Aurora OC 自检 · {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"管理员权限: {IsElevated()}");

        if (!NvApi.Initialize(out string initErr))
        {
            sb.AppendLine($"NVAPI 初始化失败: {initErr}");
            report = sb.ToString();
            return 2;
        }

        sb.AppendLine($"GPU: {NvApi.GpuName}");
        var info = NvApi.Info;
        sb.AppendLine($"驱动出厂偏移: 核心 {Signed(info.CoreDeltaMhz)} MHz, 显存 {Signed(info.MemDeltaMhz)} MHz");
        sb.AppendLine($"核心可编辑={info.CoreEditable} 范围 [{info.CoreMinDeltaMhz}, {info.CoreMaxDeltaMhz}] MHz, 基准/最大 {info.CoreBaseMhz}/{info.CoreSingleMaxMhz} MHz");
        sb.AppendLine($"显存可编辑={info.MemEditable} 范围 [{info.MemMinDeltaMhz}, {info.MemMaxDeltaMhz}] MHz, 当前 {info.MemSingleMhz} MHz");

        bool nvml = NvMl.Initialize(out string nvmlErr);
        if (nvml)
        {
            sb.AppendLine($"NVML: 驱动 {NvMl.DriverVersion}, 功耗墙 {NvMl.PowerLimitMinMw / 1000.0:0.#}~{NvMl.PowerLimitMaxMw / 1000.0:0.#} W (默认 {NvMl.PowerLimitDefaultMw / 1000.0:0.#} W)");
            var b0 = NvMl.ReadMetrics();
            sb.AppendLine($"应用前 NVML: 核心 {b0.CoreClockMhz} MHz / 显存 {b0.MemClockMhz} MHz / {b0.TemperatureC} °C");
        }
        else
        {
            sb.AppendLine($"NVML 初始化失败: {nvmlErr}");
        }

        int targetCore = NvApi.BaselineCoreDeltaMhz + coreOff;
        int targetMem = NvApi.BaselineMemDeltaMhz + memOff;
        int rc = NvApi.SetOffsets(targetCore, targetMem);
        sb.AppendLine($"SetPstates20(核心 {Signed(targetCore)} MHz, 显存 {Signed(targetMem)} MHz) -> {rc} ({NvApi.StatusText(rc)})");

        bool ok = false;
        if (rc == 0)
        {
            bool readOk = NvApi.ReadPstates(out var now, out string readErr);
            if (readOk)
            {
                sb.AppendLine($"回读 P-State: 核心 {Signed(now.CoreDeltaMhz)} MHz, 显存 {Signed(now.MemDeltaMhz)} MHz (期望 {Signed(targetCore)}/{Signed(targetMem)})");
                ok = now.CoreDeltaMhz == targetCore && now.MemDeltaMhz == targetMem;
            }
            else
            {
                sb.AppendLine($"回读失败: {readErr}");
            }

            if (nvml)
            {
                Thread.Sleep(1500);
                var m = NvMl.ReadMetrics();
                sb.AppendLine($"应用后 NVML: 核心 {m.CoreClockMhz} MHz / 显存 {m.MemClockMhz} MHz / {m.TemperatureC} °C / {m.PowerW:F1} W");
            }

            if (testPower && NvMl.Ready && NvMl.PowerLimitMinMw > 0 && NvMl.PowerLimitDefaultMw > NvMl.PowerLimitMinMw)
            {
                uint testMw = NvMl.PowerLimitMinMw;
                int prc = NvMl.SetPowerLimitMw(testMw);
                Thread.Sleep(300);
                var pm = NvMl.ReadMetrics();
                sb.AppendLine($"SetPowerLimit {testMw / 1000.0:0.#} W -> {prc}, 当前限制 {pm.PowerLimitW:0.#} W");
                NvMl.SetPowerLimitMw(NvMl.PowerLimitDefaultMw);
            }
        }

        int rcBack = NvApi.SetOffsets(NvApi.BaselineCoreDeltaMhz, NvApi.BaselineMemDeltaMhz);
        sb.AppendLine($"恢复出厂 -> {rcBack} ({NvApi.StatusText(rcBack)})");
        if (NvApi.ReadPstates(out var back, out _))
            sb.AppendLine($"恢复后回读: 核心 {Signed(back.CoreDeltaMhz)} MHz, 显存 {Signed(back.MemDeltaMhz)} MHz");

        if (NvMl.Ready) NvMl.Shutdown();

        sb.AppendLine(ok ? "结果: PASS" : "结果: FAIL");
        report = sb.ToString();
        return ok ? 0 : 4;
    }

    private static string Signed(int value) => value > 0 ? $"+{value}" : value.ToString();

    private static bool IsElevated()
    {
        try
        {
            using var identity = System.Security.Principal.WindowsIdentity.GetCurrent();
            var principal = new System.Security.Principal.WindowsPrincipal(identity);
            return principal.IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }

    private void OnUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        try
        {
            // Best effort: never leave the GPU overclocked after a crash, and
            // forget the saved profile so the next launch starts at factory.
            NvApi.RestoreDefaultsBestEffort();
        }
        catch
        {
            // ignored
        }

        try
        {
            var cfg = StateStore.LoadConfig();
            cfg.CoreOffset = 0;
            cfg.MemOffset = 0;
            cfg.PowerW = 0;
            StateStore.SaveConfig(cfg);
        }
        catch
        {
            // ignored
        }
        StateStore.RemoveLock();

        MessageBox.Show(
            "程序遇到未处理的错误，已尝试将显卡恢复为默认频率。\n\n" + e.Exception.Message,
            "Aurora OC",
            MessageBoxButton.OK,
            MessageBoxImage.Error);
        Environment.Exit(1);
    }
}
