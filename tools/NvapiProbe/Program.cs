using System;
using System.Runtime.InteropServices;
using System.Text;

namespace NvapiProbe;

internal static unsafe class Program
{
    private const string NvapiDll = "nvapi64.dll";

    private const uint ID_Initialize = 0x0150E828;
    private const uint ID_Unload = 0xD22BDD7E;
    private const uint ID_EnumPhysicalGPUs = 0xE5AC921F;
    private const uint ID_GetFullName = 0xCEEE8E9F;
    private const uint ID_GetPstates20 = 0x6FF81213;
    private const uint ID_SetPstates20 = 0x0F4DAE6B;
    private const uint ID_GetRamType = 0x57F7CAAC;
    private const uint ID_GetMemSize = 0x46FBEB03;
    private const uint ID_GetSystemType = 0xBAAABFCC;
    private const uint ID_GetErrorMessage = 0x6C2D4E4D;

    [DllImport(NvapiDll, EntryPoint = "nvapi_QueryInterface", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr QueryInterfaceRaw(uint id);

    private static T GetFn<T>(uint id) where T : Delegate
    {
        IntPtr p = QueryInterfaceRaw(id);
        if (p == IntPtr.Zero) throw new InvalidOperationException($"QueryInterface(0x{id:X}) returned NULL");
        return Marshal.GetDelegateForFunctionPointer<T>(p);
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvInitFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvEnumGpusFn(IntPtr* handles, out int count);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGetNameFn(IntPtr gpu, byte* name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGetRamTypeFn(IntPtr gpu, out int memType);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGetMemSizeFn(IntPtr gpu, out int memSizeKb);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGetSystemTypeFn(IntPtr gpu, out int sysType);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGetPstates20Fn(IntPtr gpu, void* pstates);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvSetPstates20Fn(IntPtr gpu, void* pstates);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate int NvGetErrorMessageFn(int status, byte* msg);

    // ----- layout (V1 = 7316 = 0x1C94; V2 struct = 7416) -----
    [StructLayout(LayoutKind.Sequential)]
    private struct ParamDelta
    {
        public int Value;
        public int Min;
        public int Max;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ClockEntry
    {
        public uint DomainId;
        public uint TypeId;
        public uint IsEditable;
        public ParamDelta FreqDelta;
        public fixed uint Data[5];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BaseVoltageEntry
    {
        public uint DomainId;
        public uint IsEditable;
        public uint VoltUv;
        public ParamDelta VoltDelta;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Pstate
    {
        public uint PstateId;
        public uint IsEditable;
        public fixed byte ClocksRaw[8 * 44];
        public fixed byte BaseVoltagesRaw[4 * 24];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PstatesInfoV1
    {
        public uint Version;
        public uint IsEditable;
        public uint NumPstates;
        public uint NumClocks;
        public uint NumBaseVoltages;
        public fixed byte PstatesRaw[16 * 456];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PstatesInfoV2
    {
        public PstatesInfoV1 V1;
        public uint NumVoltages;
        public fixed byte VoltagesRaw[4 * 24];
    }

    private static string ErrMessage(int status)
    {
        try
        {
            var fn = GetFn<NvGetErrorMessageFn>(ID_GetErrorMessage);
            byte* buf = stackalloc byte[64];
            for (int i = 0; i < 64; i++) buf[i] = 0;
            int rc = fn(status, buf);
            string? s = Marshal.PtrToStringAnsi((IntPtr)buf);
            return rc == 0 && !string.IsNullOrEmpty(s) ? s : $"status {status}";
        }
        catch
        {
            return $"status {status}";
        }
    }

    private static int Main(string[] args)
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (args.Length >= 3 && args[^2] == "--out")
        {
            var sw = new StreamWriter(args[^1], false, new UTF8Encoding(false)) { AutoFlush = true };
            Console.SetOut(sw);
            args = args[..^2];
        }
        string cmd = args.Length > 0 ? args[0].ToLowerInvariant() : "dump";

        var init = GetFn<NvInitFn>(ID_Initialize);
        int rc = init();
        Console.WriteLine($"NvAPI_Initialize -> {rc} ({ErrMessage(rc)})");
        if (rc != 0) return 1;

        var enumGpus = GetFn<NvEnumGpusFn>(ID_EnumPhysicalGPUs);
        IntPtr* handles = stackalloc IntPtr[64];
        rc = enumGpus(handles, out int count);
        Console.WriteLine($"EnumPhysicalGPUs -> {rc}, count={count}");
        if (rc != 0 || count < 1) return 2;
        IntPtr gpu = handles[0];

        var getName = GetFn<NvGetNameFn>(ID_GetFullName);
        byte* nameBuf = stackalloc byte[64];
        rc = getName(gpu, nameBuf);
        string name = rc == 0 ? Marshal.PtrToStringAnsi((IntPtr)nameBuf) ?? "?" : "?";
        Console.WriteLine($"GPU0 name: {name} (rc={rc})");

        var getSysType = GetFn<NvGetSystemTypeFn>(ID_GetSystemType);
        getSysType(gpu, out int sysType);
        var getRamType = GetFn<NvGetRamTypeFn>(ID_GetRamType);
        getRamType(gpu, out int memType);
        var getMemSize = GetFn<NvGetMemSizeFn>(ID_GetMemSize);
        getMemSize(gpu, out int memKb);
        Console.WriteLine($"sysType={sysType} (1=laptop,2=desktop)  ramType={memType}  mem={memKb / 1024}MB");

        var getPs = GetFn<NvGetPstates20Fn>(ID_GetPstates20);
        var setPs = GetFn<NvSetPstates20Fn>(ID_SetPstates20);

        byte* buf = (byte*)NativeMemory.AllocZeroed(8192);
        try
        {
            int qrc = -999;
            string usedVer = "";
            var v2 = (PstatesInfoV2*)buf;
            v2->V1.Version = (uint)sizeof(PstatesInfoV2) | (3u << 16);
            qrc = getPs(gpu, v2);
            if (qrc == 0) usedVer = "V2-struct/ver3";
            if (qrc != 0)
            {
                NativeMemory.Clear(buf, 8192);
                v2->V1.Version = (uint)sizeof(PstatesInfoV2) | (2u << 16);
                qrc = getPs(gpu, v2);
                if (qrc == 0) usedVer = "V2-struct/ver2";
            }
            if (qrc != 0)
            {
                NativeMemory.Clear(buf, 8192);
                var v1 = (PstatesInfoV1*)buf;
                v1->Version = (uint)sizeof(PstatesInfoV1) | (1u << 16);
                qrc = getPs(gpu, v1);
                if (qrc == 0) usedVer = "V1-struct/ver1";
            }
            Console.WriteLine($"GetPstates20 -> {qrc} ({ErrMessage(qrc)}) via {usedVer}  sizeof(V1)={sizeof(PstatesInfoV1)} sizeof(V2)={sizeof(PstatesInfoV2)}");
            if (qrc != 0) return 3;

            var info = (PstatesInfoV1*)buf;
            Console.WriteLine($"  isEditable={info->IsEditable} numPstates={info->NumPstates} numClocks={info->NumClocks} numBaseVoltages={info->NumBaseVoltages}");

            int nPs = (int)Math.Min(info->NumPstates, 16u);
            int nCk = (int)Math.Min(info->NumClocks, 8u);
            for (int i = 0; i < nPs; i++)
            {
                var ps = (Pstate*)(info->PstatesRaw + i * 456);
                Console.WriteLine($"  PState[{i}] id={ps->PstateId} editable={ps->IsEditable}");
                for (int j = 0; j < nCk; j++)
                {
                    var c = (ClockEntry*)(ps->ClocksRaw + j * 44);
                    Console.WriteLine($"    clock[{j}] domain={c->DomainId} type={c->TypeId} editable={c->IsEditable} delta={c->FreqDelta.Value / 1000.0:F3}MHz range=[{c->FreqDelta.Min / 1000.0:F1},{c->FreqDelta.Max / 1000.0:F1}] data=[{c->Data[0]},{c->Data[1]},{c->Data[2]},{c->Data[3]},{c->Data[4]}]");
                }
                int nBv = (int)Math.Min(info->NumBaseVoltages, 4u);
                for (int j = 0; j < nBv; j++)
                {
                    var b = (BaseVoltageEntry*)(ps->BaseVoltagesRaw + j * 24);
                    Console.WriteLine($"    volt[{j}] domain={b->DomainId} editable={b->IsEditable} volt={b->VoltUv}uV delta={b->VoltDelta.Value}uV range=[{b->VoltDelta.Min},{b->VoltDelta.Max}]");
                }
            }
            uint nv = *(uint*)(buf + sizeof(PstatesInfoV1));
            Console.WriteLine($"  overVoltage.numVoltages={nv}");
            for (int j = 0; j < Math.Min((int)nv, 4); j++)
            {
                var b = (BaseVoltageEntry*)(buf + sizeof(PstatesInfoV1) + 4 + j * 24);
                Console.WriteLine($"    ov[{j}] domain={b->DomainId} editable={b->IsEditable} volt={b->VoltUv} delta={b->VoltDelta.Value} range=[{b->VoltDelta.Min},{b->VoltDelta.Max}]");
            }

            if (cmd == "dump") return 0;

            NativeMemory.Clear(buf, 8192);
            var setBuf = (PstatesInfoV1*)buf;
            setBuf->Version = usedVer.StartsWith("V1")
                ? ((uint)sizeof(PstatesInfoV1) | (1u << 16))
                : ((uint)sizeof(PstatesInfoV2) | ((usedVer.EndsWith("ver2") ? 2u : 3u) << 16));
            setBuf->NumPstates = 1;
            setBuf->NumClocks = 0;
            var p0 = (Pstate*)setBuf->PstatesRaw;
            p0->PstateId = 0;

            int clockIdx = 0;
            if (cmd == "setcore" && args.Length >= 2)
            {
                int mhz = int.Parse(args[1]);
                var c = (ClockEntry*)(p0->ClocksRaw + clockIdx * 44);
                c->DomainId = 0;
                c->FreqDelta.Value = mhz * 1000;
                clockIdx++;
            }
            else if (cmd == "setmem" && args.Length >= 2)
            {
                int mhz = int.Parse(args[1]);
                var c = (ClockEntry*)(p0->ClocksRaw + clockIdx * 44);
                c->DomainId = 4;
                c->FreqDelta.Value = mhz * 1000;
                clockIdx++;
            }
            else if (cmd == "setboth" && args.Length >= 3)
            {
                int mhz = int.Parse(args[1]);
                int memMhz = int.Parse(args[2]);
                var c0 = (ClockEntry*)(p0->ClocksRaw + clockIdx * 44);
                c0->DomainId = 0;
                c0->FreqDelta.Value = mhz * 1000;
                clockIdx++;
                var c1 = (ClockEntry*)(p0->ClocksRaw + clockIdx * 44);
                c1->DomainId = 4;
                c1->FreqDelta.Value = memMhz * 1000;
                clockIdx++;
            }
            else if (cmd == "setvolt" && args.Length >= 2)
            {
                setBuf->NumBaseVoltages = 1;
                var b = (BaseVoltageEntry*)p0->BaseVoltagesRaw;
                b->DomainId = 0;
                b->VoltDelta.Value = int.Parse(args[1]);
            }
            else
            {
                Console.WriteLine("unknown command");
                return 1;
            }
            setBuf->NumClocks = (uint)clockIdx;

            int src = setPs(gpu, setBuf);
            Console.WriteLine($"SetPstates20({cmd}) -> {src} ({ErrMessage(src)})");

            NativeMemory.Clear(buf, 8192);
            if (usedVer.StartsWith("V1")) ((PstatesInfoV1*)buf)->Version = (uint)sizeof(PstatesInfoV1) | (1u << 16);
            else ((PstatesInfoV2*)buf)->V1.Version = (uint)sizeof(PstatesInfoV2) | ((usedVer.EndsWith("ver2") ? 2u : 3u) << 16);
            qrc = getPs(gpu, buf);
            if (qrc == 0)
            {
                var info2 = (PstatesInfoV1*)buf;
                var pp = (Pstate*)info2->PstatesRaw;
                for (int j = 0; j < Math.Min((int)info2->NumClocks, 8); j++)
                {
                    var c = (ClockEntry*)(pp->ClocksRaw + j * 44);
                    Console.WriteLine($"  after: clock[{j}] domain={c->DomainId} delta={c->FreqDelta.Value / 1000.0:F3}MHz range=[{c->FreqDelta.Min},{c->FreqDelta.Max}] single={c->Data[0] / 1000.0:F3}MHz");
                }
                uint nv2 = *(uint*)(buf + sizeof(PstatesInfoV1));
                Console.WriteLine($"  after: numVoltages={nv2}");
                for (int j = 0; j < Math.Min((int)nv2, 4); j++)
                {
                    var b = (BaseVoltageEntry*)(buf + sizeof(PstatesInfoV1) + 4 + j * 24);
                    Console.WriteLine($"  after: ov[{j}] domain={b->DomainId} volt={b->VoltUv} delta={b->VoltDelta.Value}");
                }
            }
            else
            {
                Console.WriteLine($"  readback failed: {qrc} ({ErrMessage(qrc)})");
            }
            return 0;
        }
        finally
        {
            NativeMemory.Free(buf);
        }
    }
}
