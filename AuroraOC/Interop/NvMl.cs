using System.Runtime.InteropServices;
using System.Text;

namespace AuroraOC.Interop;

/// <summary>
/// NVML wrapper for live telemetry (clocks, temperature, power, load, fan)
/// and power-limit control. nvml.dll ships with the NVIDIA display driver.
/// </summary>
internal static class NvMl
{
    private const string Dll = "nvml.dll";

    [StructLayout(LayoutKind.Sequential)]
    private struct Utilization
    {
        public uint Gpu;
        public uint Memory;
        public uint Encoder;
        public uint Decoder;
        public uint Reserved0;
        public uint Reserved1;
        public uint Reserved2;
        public uint Reserved3;
        public uint Reserved4;
        public uint Reserved5;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryInfo
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlInit_v2();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlShutdown();
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetTemperature(IntPtr device, uint sensorType, out uint temp);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization utilization);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetPowerManagementLimit(IntPtr device, out uint milliwatts);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetPowerManagementLimitConstraints(IntPtr device, out uint minMw, out uint maxMw);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetPowerManagementDefaultLimit(IntPtr device, out uint defaultMw);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceSetPowerManagementLimit(IntPtr device, uint milliwatts);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetClockInfo(IntPtr device, uint type, out uint mhz);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetMaxClockInfo(IntPtr device, uint type, out uint mhz);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetFanSpeed(IntPtr device, out uint percent);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetMemoryInfo(IntPtr device, out MemoryInfo info);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlDeviceGetPerformanceState(IntPtr device, out uint pstate);
    [DllImport(Dll, CallingConvention = CallingConvention.Cdecl)] private static extern int nvmlSystemGetDriverVersion(byte[] version, uint length);

    private const uint ClockGraphics = 0;
    private const uint ClockMemory = 2;

    public static bool Ready { get; private set; }
    public static IntPtr Device { get; private set; }
    public static string DriverVersion { get; private set; } = "";
    public static uint PowerLimitMinMw { get; private set; }
    public static uint PowerLimitMaxMw { get; private set; }
    public static uint PowerLimitDefaultMw { get; private set; }

    public struct Metrics
    {
        public bool Valid;
        public uint CoreClockMhz;
        public uint MemClockMhz;
        public uint MaxCoreClockMhz;
        public uint MaxMemClockMhz;
        public uint TemperatureC;
        public uint Utilization;
        public double PowerW;
        public double PowerLimitW;
        public uint FanPercent;
        public uint Pstate;
        public ulong MemoryUsedMb;
        public ulong MemoryTotalMb;
    }

    public static bool Initialize(out string error)
    {
        error = "";
        try
        {
            int rc = nvmlInit_v2();
            if (rc != 0)
            {
                error = $"NVML 初始化失败 ({rc})";
                return false;
            }
            rc = nvmlDeviceGetHandleByIndex_v2(0, out IntPtr dev);
            if (rc != 0)
            {
                error = $"无法打开 GPU 监控设备 ({rc})";
                return false;
            }
            Device = dev;
            Ready = true;

            byte[] buf = new byte[96];
            if (nvmlSystemGetDriverVersion(buf, (uint)buf.Length) == 0)
            {
                int len = Array.IndexOf(buf, (byte)0);
                DriverVersion = Encoding.ASCII.GetString(buf, 0, len < 0 ? buf.Length : len);
            }

            if (nvmlDeviceGetPowerManagementLimitConstraints(dev, out uint min, out uint max) == 0)
            {
                PowerLimitMinMw = min;
                PowerLimitMaxMw = max;
            }
            if (nvmlDeviceGetPowerManagementDefaultLimit(dev, out uint def) == 0)
            {
                PowerLimitDefaultMw = def;
            }
            return true;
        }
        catch (DllNotFoundException)
        {
            error = "未找到 nvml.dll（需要安装 NVIDIA 显卡驱动）";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    public static Metrics ReadMetrics()
    {
        var m = new Metrics();
        if (!Ready) return m;
        try
        {
            IntPtr d = Device;
            if (nvmlDeviceGetClockInfo(d, ClockGraphics, out uint core) == 0) m.CoreClockMhz = core;
            if (nvmlDeviceGetClockInfo(d, ClockMemory, out uint mem) == 0) m.MemClockMhz = mem;
            if (nvmlDeviceGetMaxClockInfo(d, ClockGraphics, out uint maxCore) == 0) m.MaxCoreClockMhz = maxCore;
            if (nvmlDeviceGetMaxClockInfo(d, ClockMemory, out uint maxMem) == 0) m.MaxMemClockMhz = maxMem;
            if (nvmlDeviceGetTemperature(d, 0, out uint temp) == 0) m.TemperatureC = temp;
            if (nvmlDeviceGetUtilizationRates(d, out Utilization util) == 0) m.Utilization = util.Gpu;
            if (nvmlDeviceGetPowerUsage(d, out uint mw) == 0) m.PowerW = mw / 1000.0;
            if (nvmlDeviceGetPowerManagementLimit(d, out uint lim) == 0) m.PowerLimitW = lim / 1000.0;
            if (nvmlDeviceGetFanSpeed(d, out uint fan) == 0) m.FanPercent = fan;
            if (nvmlDeviceGetPerformanceState(d, out uint ps) == 0) m.Pstate = ps;
            if (nvmlDeviceGetMemoryInfo(d, out MemoryInfo mi) == 0)
            {
                m.MemoryUsedMb = mi.Used / (1024 * 1024);
                m.MemoryTotalMb = mi.Total / (1024 * 1024);
            }
            m.Valid = true;
        }
        catch
        {
            m.Valid = false;
        }
        return m;
    }

    public static int SetPowerLimitMw(uint milliwatts)
    {
        if (!Ready) return -1;
        try
        {
            return nvmlDeviceSetPowerManagementLimit(Device, milliwatts);
        }
        catch
        {
            return -1;
        }
    }

    public static void Shutdown()
    {
        if (Ready)
        {
            try { nvmlShutdown(); } catch { }
            Ready = false;
        }
    }
}
