using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AuroraOC.Interop;

namespace AuroraOC;

public partial class MainWindow : Window
{
    private const int HistoryCapacity = 70;
    private const int TempSafetyC = 88;

    // ---- palette helpers ----
    private static readonly Brush CyanFg = Fz(Color.FromRgb(0x22, 0xD3, 0xEE));
    private static readonly Brush VioletFg = Fz(Color.FromRgb(0xA7, 0x8B, 0xFA));
    private static readonly Brush GreenFg = Fz(Color.FromRgb(0x34, 0xD3, 0x99));
    private static readonly Brush AmberFg = Fz(Color.FromRgb(0xFB, 0xBF, 0x24));
    private static readonly Brush RedFg = Fz(Color.FromRgb(0xF8, 0x71, 0x71));
    private static readonly Brush NeutralBadgeFg = Fz(Color.FromRgb(0x8E, 0xA2, 0xB7));

    private static Brush Fz(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    // ---- runtime state ----
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<double> _coreHist = new();
    private readonly List<double> _memHist = new();
    private readonly List<double> _tempHist = new();
    private readonly List<double> _powerHist = new();

    private readonly bool _autoStarted;
    private bool _elevated;
    private bool _nvReady;
    private bool _nvmlReady;
    private bool _initialized;
    private bool _suppressSliderEvents;
    private string _metric = "core";

    private bool _handoff;       // restarting elevated: do not touch state
    private bool _reallyExit;    // exit from tray menu
    private bool _sessionEnding; // Windows logoff / shutdown
    private bool _trayTipShown;

    private SavedConfig _config = new();
    private System.Windows.Forms.NotifyIcon? _trayIcon;

    private int _appliedCoreOffset;   // relative to factory baseline (MHz)
    private int _appliedMemOffset;
    private int _appliedPowerW;
    private int _powerDefaultW;
    private int _powerMinW;
    private int _powerMaxW;

    public MainWindow(bool autoStarted = false)
    {
        _autoStarted = autoStarted;
        InitializeComponent();

        if (_autoStarted)
        {
            // Launched by the logon task: stay in the background with only a tray icon.
            ShowInTaskbar = false;
            WindowState = WindowState.Minimized;
        }

        _elevated = IsElevated();
        SourceInitialized += OnSourceInitialized;
        StateChanged += (_, _) => ApplyWindowStateVisuals();
        Loaded += MainWindow_Loaded;
        Closing += MainWindow_Closing;
        _timer.Tick += OnTick;

        if (Application.Current != null)
        {
            Application.Current.SessionEnding += (_, _) =>
            {
                _sessionEnding = true;
                StateStore.RemoveLock();
            };
        }
    }

    // =====================================================================
    // Startup
    // =====================================================================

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

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attr, ref int value, int size);

    private void OnSourceInitialized(object? sender, EventArgs e)
    {
        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).Handle;
            int dark = 1;
            DwmSetWindowAttribute(hwnd, 20, ref dark, sizeof(int));   // DWMWA_USE_IMMERSIVE_DARK_MODE
            int corner = 2;
            DwmSetWindowAttribute(hwnd, 33, ref corner, sizeof(int)); // DWMWA_WINDOW_CORNER_PREFERENCE = ROUND
        }
        catch
        {
            // purely cosmetic
        }
    }

    private void MainWindow_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateElevationUi();
        InitializeTray();

        _config = StateStore.LoadConfig();
        bool abnormalPrev = StateStore.LockExists; // stale lock => previous run ended abnormally
        StateStore.CreateLock();

        // ----- NVAPI (clock offsets) -----
        bool nvOk = NvApi.Initialize(out string nvErr);
        if (nvOk)
        {
            _nvReady = true;
            HeaderGpuName.Text = NvApi.GpuName;
            string ram = NvApi.RamTypeName(NvApi.RamType);
            HeaderVram.Text = NvApi.MemoryMb > 0
                ? $"{Math.Round(NvApi.MemoryMb / 1024.0, MidpointRounding.AwayFromZero):0} GB · {ram}"
                : ram;
        }
        else
        {
            _nvReady = false;
            ErrorBannerText.Text = $"无法初始化超频接口：{nvErr}。当前只能显示界面，无法读取或写入超频参数。";
            ErrorBanner.Visibility = Visibility.Visible;
            HeaderGpuName.Text = "未检测到 NVIDIA 显卡";
            HeaderVram.Text = "—";
        }

        // ----- NVML (telemetry + power limit) -----
        if (NvMl.Initialize(out string nvmlErr))
        {
            _nvmlReady = true;
        }
        else
        {
            _nvmlReady = false;
            ErrorBannerText.Text = $"实时监控不可用：{nvmlErr}。超频功能仍可尝试使用，但无法显示温度/频率曲线。";
            ErrorBanner.Visibility = Visibility.Visible;
        }

        if (_nvReady)
        {
            ConfigureSliders();
        }
        else
        {
            DisableControls();
        }

        _initialized = true;
        UpdateSliderLabels();
        UpdateBadgesFromApplied();
        UpdateStateUi();
        RefreshChart();

        _timer.Start();
        OnTick(null, EventArgs.Empty);

        // Persisted profile: re-apply after a clean shutdown, fall back to
        // factory preset after an abnormal one (crash / power loss / force off).
        ApplyStartupProfile(abnormalPrev);

        if (_elevated)
        {
            try
            {
                AutoStartToggle.IsChecked = AutoStart.IsEnabled();
            }
            catch
            {
                AutoStartToggle.IsChecked = _config.AutoStart;
            }
        }
        else
        {
            // Read-only mode: avoid spawning schtasks, just reflect saved preference.
            AutoStartToggle.IsChecked = _config.AutoStart;
        }

        if (_autoStarted)
        {
            Hide(); // background only
        }
    }

    private void ConfigureSliders()
    {
        var info = NvApi.Info;
        int bCore = NvApi.BaselineCoreDeltaMhz;
        int bMem = NvApi.BaselineMemDeltaMhz;

        _suppressSliderEvents = true;

        // core: user-facing limits are intentionally tighter than the driver's ±1000 MHz
        int coreMin = Math.Max(-300, info.CoreMinDeltaMhz - bCore);
        int coreMax = Math.Min(500, info.CoreMaxDeltaMhz - bCore);
        if (coreMax <= coreMin) { coreMin = -100; coreMax = 100; }
        CoreSlider.Minimum = coreMin;
        CoreSlider.Maximum = coreMax;
        CoreSlider.Value = 0;
        CoreRangeText.Text = $"相对出厂状态偏移 · 驱动可调 {Signed(info.CoreMinDeltaMhz - bCore)} ~ {Signed(info.CoreMaxDeltaMhz - bCore)} MHz（出厂 +{bCore} MHz）";

        int memMin = Math.Max(-500, info.MemMinDeltaMhz - bMem);
        int memMax = Math.Min(2000, info.MemMaxDeltaMhz - bMem);
        if (memMax <= memMin) { memMin = -100; memMax = 100; }
        MemSlider.Minimum = memMin;
        MemSlider.Maximum = memMax;
        MemSlider.Value = 0;
        MemRangeText.Text = $"相对出厂状态偏移 · 驱动可调 {Signed(info.MemMinDeltaMhz - bMem)} ~ {Signed(info.MemMaxDeltaMhz - bMem)} MHz（出厂 +{bMem} MHz）";

        // power limit (NVML)
        if (_nvmlReady && NvMl.PowerLimitMaxMw > NvMl.PowerLimitMinMw)
        {
            _powerMinW = (int)Math.Round(NvMl.PowerLimitMinMw / 1000.0);
            _powerMaxW = (int)Math.Round(NvMl.PowerLimitMaxMw / 1000.0);
            _powerDefaultW = (int)Math.Round(NvMl.PowerLimitDefaultMw / 1000.0);
            _powerDefaultW = Math.Clamp(_powerDefaultW, _powerMinW, _powerMaxW);

            PowerSlider.IsEnabled = true;
            PowerSlider.Minimum = _powerMinW;
            PowerSlider.Maximum = _powerMaxW;
            PowerSlider.Value = _powerDefaultW;
            PowerRangeText.Text = $"显卡 TGP 可调范围 {_powerMinW} ~ {_powerMaxW} W · 默认 {_powerDefaultW} W";
            _appliedPowerW = _powerDefaultW;
        }
        else
        {
            _powerMinW = _powerMaxW = _powerDefaultW = 0;
            _appliedPowerW = 0;
            PowerSlider.IsEnabled = false;
            PowerRangeText.Text = "当前驱动未提供功耗上限控制";
        }

        _appliedCoreOffset = 0;
        _appliedMemOffset = 0;
        _suppressSliderEvents = false;
    }

    private void DisableControls()
    {
        _suppressSliderEvents = true;
        CoreSlider.IsEnabled = false;
        MemSlider.IsEnabled = false;
        PowerSlider.IsEnabled = false;
        ApplyBtn.IsEnabled = false;
        ResetBtn.IsEnabled = false;
        PresetStock.IsEnabled = false;
        PresetBoost.IsEnabled = false;
        AutoStartToggle.IsEnabled = false;
        CoreRangeText.Text = "—";
        MemRangeText.Text = "—";
        PowerRangeText.Text = "—";
        _suppressSliderEvents = false;
    }

    private void UpdateElevationUi()
    {
        if (_elevated)
        {
            AdminBanner.Visibility = Visibility.Collapsed;
            AdminDot.Fill = GreenFg;
            AdminText.Text = "管理员模式";
            AdminText.Foreground = Fz(Color.FromRgb(0x7F, 0xE7, 0xC4));
            AdminPill.Background = Fz(Color.FromRgb(0x0F, 0x2A, 0x22));
            AdminPill.BorderBrush = Fz(Color.FromRgb(0x1D, 0x5C, 0x4A));
        }
        else
        {
            AdminBanner.Visibility = Visibility.Visible;
            AdminDot.Fill = AmberFg;
            AdminText.Text = "只读模式";
            AdminText.Foreground = Fz(Color.FromRgb(0xF5, 0xD2, 0x8B));
            AdminPill.Background = Fz(Color.FromRgb(0x25, 0x1E, 0x0D));
            AdminPill.BorderBrush = Fz(Color.FromRgb(0x5E, 0x47, 0x17));
        }
    }

    // =====================================================================
    // Startup profile (clean vs abnormal shutdown)
    // =====================================================================

    private void ResetDesiredConfig()
    {
        _config.CoreOffset = 0;
        _config.MemOffset = 0;
        _config.PowerW = 0;
        StateStore.SaveConfig(_config);
    }

    private void ApplyStartupProfile(bool abnormalPrev)
    {
        if (!_nvReady)
        {
            SetStatus("error", "未找到可用的 NVIDIA 显卡 / 驱动接口（nvapi64.dll）");
            if (abnormalPrev) ResetDesiredConfig();
            UpdateStateUi();
            return;
        }

        if (abnormalPrev)
        {
            // Unexpected shutdown last time (power loss, force power off, crash):
            // never re-apply the old overclock, roll back to factory preset.
            ResetDesiredConfig();
            SetSliders(0, 0, _powerDefaultW);
            CheckPreset(PresetStock);
            _appliedCoreOffset = 0;
            _appliedMemOffset = 0;
            _appliedPowerW = _powerDefaultW;
            if (_elevated)
            {
                NvApi.SetOffsets(NvApi.BaselineCoreDeltaMhz, NvApi.BaselineMemDeltaMhz);
                if (_nvmlReady && _powerDefaultW > 0)
                    NvMl.SetPowerLimitMw((uint)(_powerDefaultW * 1000));
            }
            if (NvApi.ReadPstates(out var now, out _)) NvApi.Info = now;
            UpdateBadgesFromApplied();
            UpdateStateUi();
            SetStatus("warn", "检测到上次为异常关机（程序未正常退出），已回退为出厂预设并清除待应用的超频配置。");
            if (_autoStarted)
                ShowTrayBalloon("Aurora OC · 安全回退", "检测到上次异常关机，已回退到出厂预设。", System.Windows.Forms.ToolTipIcon.Warning);
            return;
        }

        // Clean shutdown: re-apply the saved profile.
        int core = _config.CoreOffset;
        int mem = _config.MemOffset;
        int savedPower = _config.PowerW;
        int power = savedPower > 0 ? savedPower : _powerDefaultW;

        bool nonDefault = core != 0 || mem != 0 ||
                          (savedPower > 0 && _powerDefaultW > 0 && savedPower != _powerDefaultW);

        if (!nonDefault)
        {
            SetSliders(0, 0, _powerDefaultW);
            CheckPreset(PresetStock);
            UpdateStateUi();
            return;
        }

        SetSliders(core, mem, power);
        int c = (int)Math.Round(CoreSlider.Value);
        int mm = (int)Math.Round(MemSlider.Value);
        int pw = (int)Math.Round(PowerSlider.Value);

        bool powerDefault = !(_nvmlReady && PowerSlider.IsEnabled) || pw == _powerDefaultW;
        if (c == 250 && mm == 250 && powerDefault) CheckPreset(PresetBoost);
        else if (c == 0 && mm == 0 && powerDefault) CheckPreset(PresetStock);
        else UncheckPresets();

        UpdateStateUi();

        if (_elevated)
        {
            string prefix = _autoStarted ? "自启动完成，已" : "已";
            bool ok = ApplyCurrentSettings($"{prefix}按关机前配置自动超频：核心 {Signed(c)} MHz · 显存 {Signed(mm)} MHz · 功耗墙 {pw} W");
            if (_autoStarted)
            {
                if (ok)
                    ShowTrayBalloon("Aurora OC · 已自动超频", $"核心 {Signed(c)} MHz · 显存 {Signed(mm)} MHz · 功耗墙 {pw} W", System.Windows.Forms.ToolTipIcon.Info);
                else
                    ShowTrayBalloon("Aurora OC · 自动超频失败", "请打开控制台查看状态。", System.Windows.Forms.ToolTipIcon.Error);
            }
        }
        else
        {
            SetStatus("info", $"检测到关机前配置（核心 {Signed(core)} MHz · 显存 {Signed(mem)} MHz），需要管理员权限才能自动应用，请点击上方「以管理员身份重启」。");
            if (_autoStarted)
                ShowTrayBalloon("Aurora OC", "自启动未取得管理员权限，未能自动应用超频。", System.Windows.Forms.ToolTipIcon.Warning);
        }
    }

    // =====================================================================
    // Tray / background mode
    // =====================================================================

    private void InitializeTray()
    {
        try
        {
            System.Drawing.Icon icon;
            try
            {
                icon = System.Drawing.Icon.ExtractAssociatedIcon(Environment.ProcessPath ?? "")
                       ?? System.Drawing.SystemIcons.Application;
            }
            catch
            {
                icon = System.Drawing.SystemIcons.Application;
            }

            var menu = new System.Windows.Forms.ContextMenuStrip();
            var showItem = new System.Windows.Forms.ToolStripMenuItem("显示控制台");
            showItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
            var resetItem = new System.Windows.Forms.ToolStripMenuItem("恢复出厂频率");
            resetItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(RestoreFromTray));
            var exitItem = new System.Windows.Forms.ToolStripMenuItem("退出 Aurora OC（恢复默认）");
            exitItem.Click += (_, _) => Dispatcher.BeginInvoke(new Action(ExitFromTray));

            menu.Items.Add(showItem);
            menu.Items.Add(resetItem);
            menu.Items.Add(new System.Windows.Forms.ToolStripSeparator());
            menu.Items.Add(exitItem);

            _trayIcon = new System.Windows.Forms.NotifyIcon
            {
                Icon = icon,
                Text = "Aurora OC · 后台运行中",
                ContextMenuStrip = menu,
                Visible = true
            };
            _trayIcon.DoubleClick += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
            _trayIcon.BalloonTipClicked += (_, _) => Dispatcher.BeginInvoke(new Action(ShowFromTray));
        }
        catch
        {
            _trayIcon = null;
        }
    }

    private void DisposeTray()
    {
        try
        {
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
        }
        catch
        {
            // ignored
        }
    }

    private void ShowTrayBalloon(string title, string text, System.Windows.Forms.ToolTipIcon icon = System.Windows.Forms.ToolTipIcon.Info)
    {
        try
        {
            _trayIcon?.ShowBalloonTip(3500, title, text, icon);
        }
        catch
        {
            // ignored
        }
    }

    /// <summary>Called when the user launches the exe again while we live in the tray.</summary>
    public void ShowFromExternal()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(ShowFromExternal));
            return;
        }
        ShowFromTray();
    }

    private void ShowFromTray()
    {
        ShowInTaskbar = true;
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Topmost = true;
        Topmost = false;
        Focus();
    }

    private void HideToTray()
    {
        Hide();
        if (!_trayTipShown)
        {
            _trayTipShown = true;
            ShowTrayBalloon("Aurora OC 仍在后台运行", "超频与监控保持生效。双击托盘图标恢复窗口，右键托盘图标可退出并恢复默认频率。");
        }
    }

    private void RestoreFromTray()
    {
        if (!_nvReady) return;
        SetSliders(0, 0, _powerDefaultW);
        CheckPreset(PresetStock);
        if (_elevated)
        {
            ApplyCurrentSettings("已恢复出厂默认频率与功耗设置");
        }
        else
        {
            UpdateStateUi();
            SetStatus("info", "已将参数恢复为出厂值（当前为只读模式，未写入显卡）");
        }
        ShowTrayBalloon("Aurora OC", "已恢复出厂频率设置。");
    }

    private void ExitFromTray()
    {
        _reallyExit = true;
        Close();
    }

    // =====================================================================
    // Telemetry tick
    // =====================================================================

    private void OnTick(object? sender, EventArgs e)
    {
        if (!_nvmlReady) return;
        var m = NvMl.ReadMetrics();
        if (!m.Valid) return;

        UpdateMetricCards(m);

        AddSample(_coreHist, m.CoreClockMhz);
        AddSample(_memHist, m.MemClockMhz);
        AddSample(_tempHist, m.TemperatureC);
        AddSample(_powerHist, Math.Round(m.PowerW, 1));

        RefreshChart();
        CheckThermalSafety(m);
    }

    private static void AddSample(List<double> list, double value)
    {
        list.Add(value);
        while (list.Count > HistoryCapacity) list.RemoveAt(0);
    }

    private void UpdateMetricCards(NvMl.Metrics m)
    {
        // core
        CoreClockText.Text = m.CoreClockMhz.ToString(CultureInfo.InvariantCulture);
        double coreScale = Math.Max(Math.Max(m.MaxCoreClockMhz, m.CoreClockMhz), 1000) * 1.06;
        CoreBar.Maximum = coreScale;
        CoreBar.Value = m.CoreClockMhz;

        // memory
        MemClockText.Text = m.MemClockMhz.ToString(CultureInfo.InvariantCulture);
        double memScale = Math.Max(Math.Max(m.MaxMemClockMhz, m.MemClockMhz), 1000) * 1.06;
        MemBar.Maximum = memScale;
        MemBar.Value = m.MemClockMhz;

        // temperature
        TempText.Text = m.TemperatureC.ToString(CultureInfo.InvariantCulture);
        TempBar.Value = Math.Min(100, m.TemperatureC);
        if (m.TemperatureC < 70)
        {
            TempRing.Set(m.TemperatureC, CyanFg);
            SetBadge(TempBadge, TempBadgeText, "安全", "#0F2A22", "#6EE7B7");
        }
        else if (m.TemperatureC < 82)
        {
            TempRing.Set(m.TemperatureC, AmberFg);
            SetBadge(TempBadge, TempBadgeText, "偏热", "#2A2210", "#FCD34D");
        }
        else
        {
            TempRing.Set(m.TemperatureC, RedFg);
            SetBadge(TempBadge, TempBadgeText, "高温", "#2A1214", "#FF9A9A");
        }

        // power
        PowerText.Text = m.PowerW.ToString("F1", CultureInfo.InvariantCulture);
        PowerLimitText.Text = $"/ {m.PowerLimitW:0} W";
        PowerBar.Maximum = Math.Max(1, m.PowerLimitW);
        PowerBar.Value = Math.Min(m.PowerW, m.PowerLimitW);
        PowerBadgeText.Text = $"{m.PowerW / Math.Max(1, m.PowerLimitW) * 100:0}%";

        // extra stats
        StatUtil.Text = $"{m.Utilization}%";
        StatFan.Text = $"{m.FanPercent}%";

        if (_trayIcon != null)
        {
            try
            {
                _trayIcon.Text = $"Aurora OC · {m.CoreClockMhz} MHz · {m.TemperatureC} °C";
            }
            catch
            {
                // tooltip length limit
            }
        }
    }

    private static void SetBadge(System.Windows.Controls.Border badge, System.Windows.Controls.TextBlock text, string label, string bg, string fg)
    {
        text.Text = label;
        badge.Background = Fz((Color)ColorConverter.ConvertFromString(bg));
        text.Foreground = Fz((Color)ColorConverter.ConvertFromString(fg));
    }

    private void CheckThermalSafety(NvMl.Metrics m)
    {
        if (!_nvReady || !_elevated || !_initialized) return;

        bool modified = _appliedCoreOffset != 0 || _appliedMemOffset != 0 || _appliedPowerW != _powerDefaultW;
        if (!modified) return;

        if (m.TemperatureC >= TempSafetyC)
        {
            EmergencyRestore();
            SetStatus("error", $"GPU 温度达到 {m.TemperatureC} °C（保护线 {TempSafetyC} °C），已自动回退为出厂设置。");
        }
    }

    private void EmergencyRestore()
    {
        ResetDesiredConfig();
        SetSliders(0, 0, _powerDefaultW);
        CheckPreset(PresetStock);
        _appliedCoreOffset = 0;
        _appliedMemOffset = 0;
        _appliedPowerW = _powerDefaultW;

        if (NvApi.Ready) NvApi.SetOffsets(NvApi.BaselineCoreDeltaMhz, NvApi.BaselineMemDeltaMhz);
        if (NvMl.Ready && _powerDefaultW > 0) NvMl.SetPowerLimitMw((uint)(_powerDefaultW * 1000));

        if (NvApi.ReadPstates(out var now, out _)) NvApi.Info = now;
        UpdateBadgesFromApplied();
        UpdateStateUi();
    }

    // =====================================================================
    // Chart / stats
    // =====================================================================

    private void RefreshChart()
    {
        List<double> hist;
        Color color;
        string unit;
        string fmt;
        switch (_metric)
        {
            case "mem":
                hist = _memHist; color = Color.FromRgb(0xA7, 0x8B, 0xFA); unit = "MHz"; fmt = "F0"; break;
            case "temp":
                hist = _tempHist; color = Color.FromRgb(0x34, 0xD3, 0x99); unit = "°C"; fmt = "F0"; break;
            case "power":
                hist = _powerHist; color = Color.FromRgb(0xFB, 0xBF, 0x24); unit = "W"; fmt = "F1"; break;
            default:
                hist = _coreHist; color = Color.FromRgb(0x22, 0xD3, 0xEE); unit = "MHz"; fmt = "F0"; break;
        }

        Chart.SetSeries(hist, color, unit, fmt, HistoryCapacity);
        StatCurrent.Foreground = Fz(color);

        if (hist.Count == 0)
        {
            StatCurrent.Text = StatMin.Text = StatMax.Text = StatAvg.Text = "--";
            return;
        }

        double cur = hist[^1];
        double min = double.MaxValue, max = double.MinValue, sum = 0;
        foreach (double v in hist)
        {
            if (v < min) min = v;
            if (v > max) max = v;
            sum += v;
        }
        double avg = sum / hist.Count;
        StatCurrent.Text = $"{cur.ToString(fmt, CultureInfo.InvariantCulture)} {unit}";
        StatMin.Text = $"{min.ToString(fmt, CultureInfo.InvariantCulture)} {unit}";
        StatMax.Text = $"{max.ToString(fmt, CultureInfo.InvariantCulture)} {unit}";
        StatAvg.Text = $"{avg.ToString(fmt, CultureInfo.InvariantCulture)} {unit}";
    }

    private void MetricTab_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb) return;
        _metric = tb.Name switch
        {
            nameof(TabMem) => "mem",
            nameof(TabTemp) => "temp",
            nameof(TabPower) => "power",
            _ => "core"
        };
        TabCore.IsChecked = _metric == "core";
        TabMem.IsChecked = _metric == "mem";
        TabTemp.IsChecked = _metric == "temp";
        TabPower.IsChecked = _metric == "power";
        RefreshChart();
    }

    // =====================================================================
    // Sliders / presets / apply
    // =====================================================================

    private static string Signed(int value) => value > 0 ? $"+{value}" : value.ToString(CultureInfo.InvariantCulture);

    private void UpdateSliderLabels()
    {
        CoreValueText.Text = Signed((int)Math.Round(CoreSlider.Value));
        MemValueText.Text = Signed((int)Math.Round(MemSlider.Value));
        int p = (int)Math.Round(PowerSlider.Value);
        PowerValueText.Text = p.ToString(CultureInfo.InvariantCulture);
        double max = PowerSlider.Maximum;
        PowerPctText.Text = max > 0 ? $"{PowerSlider.Value / max * 100:0}%" : "";
    }

    private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!_initialized || _suppressSliderEvents) return;
        UpdateSliderLabels();
        UncheckPresets();
        UpdateStateUi();
        SetStatus("info", "参数已修改，点击「应用超频」使设置生效");
    }

    private void SetSliders(int core, int mem, int power)
    {
        _suppressSliderEvents = true;
        CoreSlider.Value = Math.Clamp(core, CoreSlider.Minimum, CoreSlider.Maximum);
        MemSlider.Value = Math.Clamp(mem, MemSlider.Minimum, MemSlider.Maximum);
        if (PowerSlider.IsEnabled)
            PowerSlider.Value = Math.Clamp(power, PowerSlider.Minimum, PowerSlider.Maximum);
        _suppressSliderEvents = false;
        UpdateSliderLabels();
    }

    private void UncheckPresets()
    {
        PresetStock.IsChecked = false;
        PresetBoost.IsChecked = false;
    }

    private void CheckPreset(ToggleButton preset)
    {
        UncheckPresets();
        preset.IsChecked = true;
    }

    private void Preset_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb) return;
        if (!_initialized) return;

        int power = _powerDefaultW;
        (int core, int mem) = tb.Name switch
        {
            nameof(PresetBoost) => (250, 250),
            _ => (0, 0)
        };

        SetSliders(core, mem, power);
        CheckPreset(tb);
        UpdateStateUi();
        SetStatus("info", $"已载入「{tb.Content}」预设，点击「应用超频」生效");
    }

    private void ApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        ApplyCurrentSettings(null);
    }

    private bool ApplyCurrentSettings(string? okMessage)
    {
        if (!_nvReady)
        {
            SetStatus("error", "未检测到可用的 NVIDIA 显卡，无法应用设置");
            return false;
        }
        if (!_elevated)
        {
            SetStatus("warn", "需要管理员权限才能写入显卡设置，请点击上方「以管理员身份重启」");
            return false;
        }

        int coreUser = (int)Math.Round(CoreSlider.Value);
        int memUser = (int)Math.Round(MemSlider.Value);
        int powerW = (int)Math.Round(PowerSlider.Value);

        int coreDriver = NvApi.BaselineCoreDeltaMhz + coreUser;
        int memDriver = NvApi.BaselineMemDeltaMhz + memUser;

        int rc = NvApi.SetOffsets(coreDriver, memDriver);
        if (rc != 0)
        {
            SetStatus("error", $"写入频率失败：{NvApi.StatusText(rc)}");
            return false;
        }

        // Verify what the driver actually accepted.
        if (NvApi.ReadPstates(out var now, out _))
        {
            NvApi.Info = now;
            int actualCore = now.CoreDeltaMhz - NvApi.BaselineCoreDeltaMhz;
            int actualMem = now.MemDeltaMhz - NvApi.BaselineMemDeltaMhz;
            if (actualCore != coreUser || actualMem != memUser)
            {
                coreUser = actualCore;
                memUser = actualMem;
                _suppressSliderEvents = true;
                CoreSlider.Value = Math.Clamp(coreUser, CoreSlider.Minimum, CoreSlider.Maximum);
                MemSlider.Value = Math.Clamp(memUser, MemSlider.Minimum, MemSlider.Maximum);
                _suppressSliderEvents = false;
                UpdateSliderLabels();
            }
        }

        string extra = "";
        if (NvMl.Ready && PowerSlider.IsEnabled)
        {
            if (powerW != _appliedPowerW || _appliedPowerW == 0)
            {
                int prc = NvMl.SetPowerLimitMw((uint)(powerW * 1000));
                if (prc != 0)
                {
                    extra = $"（功耗上限设置失败，NVML 错误 {prc}）";
                }
                else
                {
                    _appliedPowerW = powerW;
                }
            }
        }

        _appliedCoreOffset = coreUser;
        _appliedMemOffset = memUser;

        // Persist desired profile for the next logon.
        _config.CoreOffset = coreUser;
        _config.MemOffset = memUser;
        _config.PowerW = _nvmlReady && PowerSlider.IsEnabled && _appliedPowerW != _powerDefaultW ? _appliedPowerW : 0;
        StateStore.SaveConfig(_config);

        UpdateBadgesFromApplied();
        UpdateStateUi();
        RefreshChart();

        if (!string.IsNullOrEmpty(okMessage))
            SetStatus("ok", okMessage + extra);
        else
            SetStatus("ok", $"已应用：核心 {Signed(coreUser)} MHz · 显存 {Signed(memUser)} MHz · 功耗墙 {powerW} W{extra}");
        return true;
    }

    private void ResetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!_nvReady) return;
        SetSliders(0, 0, _powerDefaultW);
        CheckPreset(PresetStock);

        if (_elevated)
        {
            ApplyCurrentSettings("已恢复出厂默认频率与功耗设置");
        }
        else
        {
            UpdateStateUi();
            SetStatus("info", "已将参数恢复为出厂值（当前为只读模式，未写入显卡）");
        }
    }

    private void AutoStartToggle_Click(object sender, RoutedEventArgs e)
    {
        if (!_initialized) return;
        bool want = AutoStartToggle.IsChecked == true;

        if (!_elevated)
        {
            AutoStartToggle.IsChecked = _config.AutoStart;
            SetStatus("warn", "设置开机自启动需要管理员权限，请先点击上方「以管理员身份重启」");
            return;
        }

        if (want)
        {
            string exe = Environment.ProcessPath ?? "";
            var (ok, msg) = AutoStart.Enable(exe);
            if (!ok)
            {
                AutoStartToggle.IsChecked = false;
                SetStatus("error", $"开启开机自启动失败：{msg}");
                return;
            }
            _config.AutoStart = true;
            StateStore.SaveConfig(_config);
            SetStatus("ok", "已开启开机自启动：登录后将在后台以管理员身份启动，并自动套用关机前配置。");
        }
        else
        {
            var (ok, msg) = AutoStart.Disable();
            if (!ok)
            {
                AutoStartToggle.IsChecked = true;
                SetStatus("error", $"关闭开机自启动失败：{msg}");
                return;
            }
            _config.AutoStart = false;
            StateStore.SaveConfig(_config);
            SetStatus("ok", "已关闭开机自启动。");
        }
    }

    private void ElevateBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            string? exe = Environment.ProcessPath;
            if (string.IsNullOrEmpty(exe)) return;
            var psi = new ProcessStartInfo
            {
                FileName = exe,
                UseShellExecute = true,
                Verb = "runas"
            };
            Process.Start(psi); // new elevated instance waits briefly for our single-instance mutex
            _handoff = true;
            StateStore.RemoveLock(); // a deliberate hand-off is not an abnormal shutdown
            Close();                 // Closing releases the mutex; new instance takes over
        }
        catch (Win32Exception)
        {
            SetStatus("warn", "已取消管理员授权，仍处于只读模式");
        }
        catch (Exception ex)
        {
            SetStatus("error", $"无法以管理员身份重启：{ex.Message}");
        }
    }

    // =====================================================================
    // Badges / summary / status
    // =====================================================================

    private void UpdateBadgesFromApplied()
    {
        if (!_nvReady) return;
        CoreBadgeText.Text = $"{Signed(NvApi.Info.CoreDeltaMhz)} MHz";
        MemBadgeText.Text = $"{Signed(NvApi.Info.MemDeltaMhz)} MHz";
    }

    private bool IsStockApplied()
    {
        if (!_nvReady) return true;
        return _appliedCoreOffset == 0 && _appliedMemOffset == 0 &&
               (!_nvmlReady || _appliedPowerW == _powerDefaultW);
    }

    private bool SliderDirty()
    {
        if (!_nvReady) return false;
        int c = (int)Math.Round(CoreSlider.Value);
        int m = (int)Math.Round(MemSlider.Value);
        int p = (int)Math.Round(PowerSlider.Value);
        if (c != _appliedCoreOffset || m != _appliedMemOffset) return true;
        if (_nvmlReady && PowerSlider.IsEnabled && p != _appliedPowerW) return true;
        return false;
    }

    private void UpdateStateUi()
    {
        if (!_nvReady)
        {
            StateBadgeText.Text = "不可用";
            SummaryState.Text = "不可用";
            SummaryState.Foreground = NeutralBadgeFg;
            return;
        }

        string state;
        Color fg;
        Color bg;
        Color border;

        if (SliderDirty())
        {
            state = "待应用";
            fg = Color.FromRgb(0xFC, 0xD3, 0x4D);
            bg = Color.FromRgb(0x2A, 0x22, 0x10);
            border = Color.FromRgb(0x6B, 0x55, 0x1C);
        }
        else if (IsStockApplied())
        {
            state = "出厂设置";
            fg = Color.FromRgb(0x8E, 0xA2, 0xB7);
            bg = Color.FromRgb(0x10, 0x19, 0x23);
            border = Color.FromRgb(0x22, 0x30, 0x3F);
        }
        else
        {
            state = "已超频";
            fg = Color.FromRgb(0x6E, 0xE7, 0xB7);
            bg = Color.FromRgb(0x0F, 0x2A, 0x22);
            border = Color.FromRgb(0x1D, 0x5C, 0x4A);
        }

        StateBadgeText.Text = state;
        StateBadgeText.Foreground = Fz(fg);
        StateBadge.Background = Fz(bg);
        StateBadge.BorderBrush = Fz(border);

        SummaryCore.Text = $"{Signed(_appliedCoreOffset)} MHz";
        SummaryMem.Text = $"{Signed(_appliedMemOffset)} MHz";
        SummaryPower.Text = _nvmlReady && PowerSlider.IsEnabled ? $"{(_appliedPowerW > 0 ? _appliedPowerW : _powerDefaultW)} W" : "—";
        SummaryState.Text = state;
        SummaryState.Foreground = Fz(fg);
    }

    private void SetStatus(string kind, string text)
    {
        StatusText.Text = text;
        StatusDot.Fill = kind switch
        {
            "ok" => GreenFg,
            "warn" => AmberFg,
            "error" => RedFg,
            _ => CyanFg
        };
    }

    // =====================================================================
    // Window chrome
    // =====================================================================

    private void TitleBar_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount == 2)
        {
            ToggleMaximize();
            return;
        }
        if (e.ButtonState == MouseButtonState.Pressed)
        {
            try { DragMove(); } catch { /* ignore */ }
        }
    }

    private void ToggleMaximize()
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void ApplyWindowStateVisuals()
    {
        RootBorder.CornerRadius = WindowState == WindowState.Maximized ? new CornerRadius(0) : new CornerRadius(14);
        RootBorder.BorderThickness = WindowState == WindowState.Maximized ? new Thickness(0) : new Thickness(1);
        if (WindowState == WindowState.Maximized)
        {
            // WindowChrome keeps the window inside the work area, but make sure of it.
            var wa = SystemParameters.WorkArea;
            MaxHeight = wa.Height + 8;
        }
        else
        {
            MaxHeight = double.PositiveInfinity;
        }
    }

    private void MinimizeBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;
    private void MaximizeBtn_Click(object sender, RoutedEventArgs e) => ToggleMaximize();
    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    private void MainWindow_Closing(object? sender, CancelEventArgs e)
    {
        if (_handoff)
        {
            _timer.Stop();
            DisposeTray();
            App.ReleaseInstanceMutex();
            return;
        }

        if (!_reallyExit && !_sessionEnding)
        {
            // Keep running in the background (tray); overclock stays applied.
            e.Cancel = true;
            HideToTray();
            return;
        }

        _timer.Stop();
        try
        {
            if (_elevated && NvApi.Ready)
            {
                // Leaving the machine at factory clocks on real exit is the safe default.
                NvApi.SetOffsets(NvApi.BaselineCoreDeltaMhz, NvApi.BaselineMemDeltaMhz);
            }
            if (_elevated && NvMl.Ready && _powerDefaultW > 0)
            {
                NvMl.SetPowerLimitMw((uint)(_powerDefaultW * 1000));
            }
        }
        catch
        {
            // never block shutdown
        }
        finally
        {
            try { NvMl.Shutdown(); } catch { }
            StateStore.RemoveLock(); // clean exit: saved profile is re-applied next launch
            DisposeTray();
            App.ReleaseInstanceMutex();
        }
    }
}
