using System.Runtime.InteropServices;

namespace AuroraOC.Interop;

/// <summary>
/// Thin wrapper over the undocumented NVAPI pstate 2.0 interface, which is what
/// NVIDIA's own control panel and third-party overclocking tools use to apply
/// core / memory clock offsets. Works on consumer GeForce cards; requires the
/// process to run with an elevated (administrator) token for writes.
/// </summary>
internal static unsafe class NvApi
{
    private const string Dll = "nvapi64.dll";

    private const uint IdInitialize = 0x0150E828;
    private const uint IdEnumPhysicalGpus = 0xE5AC921F;
    private const uint IdGetFullName = 0xCEEE8E9F;
    private const uint IdGetPstates20 = 0x6FF81213;
    private const uint IdSetPstates20 = 0x0F4DAE6B;
    private const uint IdGetRamType = 0x57F7CAAC;
    private const uint IdGetMemSize = 0x46FBEB03;
    private const uint IdGetSystemType = 0xBAAABFCC;

    // Struct layout (NVAPI pstate 2.0): clock entry = 44 bytes, base voltage = 24,
    // pstate = 456, V1 info = 20 + 16*456 = 7316, V2 info = 7416.
    private const int PstatesInfoV2Size = 7416;
    private const int ClockEntrySize = 44;
    private const int PstateSize = 456;
    private const int PstatesOffset = 20;

    private const int ClockDomainCore = 0;
    private const int ClockDomainMemory = 4;

    [DllImport(Dll, EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterfaceRaw(uint id);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int InitFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int EnumGpusFn(IntPtr* handles, out int count);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetNameFn(IntPtr gpu, byte* name);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int PstatesFn(IntPtr gpu, void* info);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int GetIntFn(IntPtr gpu, out int value);

    private static T Fn<T>(uint id) where T : Delegate
    {
        IntPtr ptr = QueryInterfaceRaw(id);
        if (ptr == IntPtr.Zero)
            throw new InvalidOperationException($"NVAPI 接口 0x{id:X8} 不可用");
        return Marshal.GetDelegateForFunctionPointer<T>(ptr);
    }

    public static bool Ready { get; private set; }
    public static IntPtr GpuHandle { get; private set; }
    public static string GpuName { get; private set; } = "";
    public static int RamType { get; private set; }
    public static int MemoryMb { get; private set; }
    public static bool IsLaptop { get; private set; }

    /// <summary>Snapshot of P0 capabilities / current offsets, in MHz (same unit as nvidia-smi).</summary>
    public sealed class PstateInfo
    {
        public int CoreDeltaMhz;
        public int MemDeltaMhz;
        public int CoreMinDeltaMhz;
        public int CoreMaxDeltaMhz;
        public int MemMinDeltaMhz;
        public int MemMaxDeltaMhz;
        public int CoreBaseMhz;
        public int CoreSingleMaxMhz;
        public int MemSingleMhz;
        public bool CoreEditable;
        public bool MemEditable;
        public int NumPstates;
    }

    public static PstateInfo Info { get; set; } = new();
    public static int BaselineCoreDeltaMhz { get; private set; }
    public static int BaselineMemDeltaMhz { get; private set; }
    public static bool BaselineCaptured { get; private set; }

    public static bool Initialize(out string error)
    {
        error = "";
        try
        {
            var init = Fn<InitFn>(IdInitialize);
            int rc = init();
            if (rc != 0)
            {
                error = StatusText(rc);
                return false;
            }

            var enumGpus = Fn<EnumGpusFn>(IdEnumPhysicalGpus);
            IntPtr* handles = stackalloc IntPtr[64];
            rc = enumGpus(handles, out int count);
            if (rc != 0 || count < 1)
            {
                error = "未检测到 NVIDIA 独立显卡";
                return false;
            }
            GpuHandle = handles[0];

            var getName = Fn<GetNameFn>(IdGetFullName);
            byte* nameBuf = stackalloc byte[64];
            new Span<byte>(nameBuf, 64).Clear();
            rc = getName(GpuHandle, nameBuf);
            GpuName = rc == 0 ? Marshal.PtrToStringAnsi((IntPtr)nameBuf) ?? "NVIDIA GPU" : "NVIDIA GPU";

            try
            {
                Fn<GetIntFn>(IdGetRamType)(GpuHandle, out int ram);
                RamType = ram;
                Fn<GetIntFn>(IdGetMemSize)(GpuHandle, out int kb);
                MemoryMb = kb / 1024;
                Fn<GetIntFn>(IdGetSystemType)(GpuHandle, out int sysType);
                IsLaptop = sysType == 1;
            }
            catch
            {
                // Optional metadata only.
            }

            if (!ReadPstates(out PstateInfo info, out string readError))
            {
                error = readError;
                return false;
            }

            Info = info;
            BaselineCoreDeltaMhz = info.CoreDeltaMhz;
            BaselineMemDeltaMhz = info.MemDeltaMhz;
            BaselineCaptured = true;
            Ready = true;
            return true;
        }
        catch (DllNotFoundException)
        {
            error = "未找到 nvapi64.dll（需要安装 NVIDIA 显卡驱动）";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static void PreparePstatesBuffer(byte* buf)
    {
        new Span<byte>(buf, PstatesInfoV2Size).Clear();
        *(uint*)(buf + 0) = (uint)PstatesInfoV2Size | (3u << 16);
    }

    public static bool ReadPstates(out PstateInfo info, out string error)
    {
        info = new PstateInfo();
        error = "";
        if (!Ready && GpuHandle == IntPtr.Zero)
        {
            error = "NVAPI 未初始化";
            return false;
        }

        byte* buf = stackalloc byte[PstatesInfoV2Size];
        PreparePstatesBuffer(buf);
        try
        {
            var getPs = Fn<PstatesFn>(IdGetPstates20);
            int rc = getPs(GpuHandle, buf);
            if (rc != 0)
            {
                error = StatusText(rc);
                return false;
            }

            uint numPstates = *(uint*)(buf + 8);
            uint numClocks = *(uint*)(buf + 12);
            info.NumPstates = (int)numPstates;
            int nPs = (int)Math.Min(numPstates, 16u);
            int nCk = (int)Math.Min(numClocks, 8u);

            int target = -1;
            for (int i = 0; i < nPs; i++)
            {
                byte* ps = buf + PstatesOffset + i * PstateSize;
                if (*(uint*)(ps + 0) == 0)
                {
                    target = i;
                    break;
                }
            }
            if (target < 0)
            {
                error = "未找到 P0 性能状态";
                return false;
            }

            byte* p0 = buf + PstatesOffset + target * PstateSize;
            bool gotCore = false, gotMem = false;
            for (int j = 0; j < nCk; j++)
            {
                byte* c = p0 + 8 + j * ClockEntrySize;
                uint domain = *(uint*)(c + 0);
                bool editable = (*(uint*)(c + 8) & 1u) != 0;
                int delta = *(int*)(c + 12) / 1000;
                int min = *(int*)(c + 16) / 1000;
                int max = *(int*)(c + 20) / 1000;
                int single = (int)(*(uint*)(c + 24) / 1000u);

                if (domain == ClockDomainCore && !gotCore)
                {
                    gotCore = true;
                    info.CoreDeltaMhz = delta;
                    info.CoreMinDeltaMhz = min;
                    info.CoreMaxDeltaMhz = max;
                    info.CoreEditable = editable;
                    info.CoreBaseMhz = single;
                    info.CoreSingleMaxMhz = (int)(*(uint*)(c + 28) / 1000u);
                }
                else if (domain == ClockDomainMemory && !gotMem)
                {
                    gotMem = true;
                    info.MemDeltaMhz = delta;
                    info.MemMinDeltaMhz = min;
                    info.MemMaxDeltaMhz = max;
                    info.MemEditable = editable;
                    info.MemSingleMhz = single;
                }
            }

            if (!gotCore || !gotMem)
            {
                error = "当前显卡未暴露核心/显存频率控制域";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Applies driver-level clock offsets (relative to NVIDIA nominal, in MHz).
    /// Both domains are always sent together so one never resets the other.
    /// Returns NVAPI status (0 = success).
    /// </summary>
    public static int SetOffsets(int coreDeltaMhz, int memDeltaMhz)
    {
        if (!Ready) return -4;

        byte* buf = stackalloc byte[PstatesInfoV2Size];
        PreparePstatesBuffer(buf);
        *(uint*)(buf + 8) = 1;  // numPstates
        *(uint*)(buf + 12) = 2; // numClocks

        byte* p0 = buf + PstatesOffset;
        *(uint*)(p0 + 0) = 0; // P0

        byte* c0 = p0 + 8;
        *(uint*)(c0 + 0) = ClockDomainCore;
        *(int*)(c0 + 12) = coreDeltaMhz * 1000;

        byte* c1 = p0 + 8 + ClockEntrySize;
        *(uint*)(c1 + 0) = ClockDomainMemory;
        *(int*)(c1 + 12) = memDeltaMhz * 1000;

        try
        {
            var setPs = Fn<PstatesFn>(IdSetPstates20);
            return setPs(GpuHandle, buf);
        }
        catch (Exception)
        {
            return -1;
        }
    }

    public static void RestoreDefaultsBestEffort()
    {
        if (Ready && BaselineCaptured)
        {
            try { SetOffsets(BaselineCoreDeltaMhz, BaselineMemDeltaMhz); } catch { }
        }
    }

    public static string StatusText(int status) => status switch
    {
        0 => "成功",
        -1 => "NVAPI 返回错误",
        -2 => "未找到 NVAPI 库",
        -3 => "当前驱动不支持该功能",
        -4 => "NVAPI 尚未初始化",
        -5 => "参数无效（偏移超出驱动范围）",
        -6 => "未找到 NVIDIA 显卡",
        -8 => "无效的 GPU 句柄",
        -9 => "NVAPI 结构版本不兼容",
        -104 => "当前显卡/驱动不支持该设置",
        -107 => "无效的性能级别",
        -137 => "需要管理员权限（请以管理员身份运行）",
        -158 => "驱动不允许修改该设置",
        -175 => "访问被拒绝",
        _ => $"NVAPI 错误 ({status})"
    };

    public static string RamTypeName(int type) => type switch
    {
        8 => "GDDR5",
        10 => "GDDR5X",
        12 => "HBM2",
        14 => "GDDR6",
        15 => "GDDR6X",
        16 => "GDDR7",
        0 => "显存",
        _ => "显存"
    };
}
