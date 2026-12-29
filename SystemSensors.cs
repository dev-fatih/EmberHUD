using System;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace EmberHUD;

public readonly record struct SystemTelemetry(
    double CpuUsagePercent,
    double CpuClockGhz,
    double CpuTempC,
    bool HasCpuTemp,
    double CpuPowerW,
    bool HasCpuPower,
    double RamUsedGb,
    double RamTotalGb,
    double RamPercent,
    bool HasNvidiaGpu,
    bool IsGpuSleeping,
    double GpuUsagePercent,
    double GpuTempC,
    double GpuPowerW,
    uint GpuClockMhz,
    double VramUsedGb,
    double VramTotalGb);

public sealed class SystemSensors : IDisposable
{
    private const uint PDH_FMT_DOUBLE = 0x00000200;

    private IntPtr _pdhQuery;
    private IntPtr _cpuUtilCounter;
    private IntPtr _cpuPerfCounter;
    private IntPtr _cpuTempCounter;
    private readonly double _cpuBaseMhz;
    private bool _hasCpuTempCounter;

    private ulong _prevIdle, _prevKernel, _prevUser;

    // Windows Energy Meter Interface (EMI) for CPU package power (RAPL)
    private const uint IOCTL_EMI_GET_VERSION = 0x224000;
    private const uint IOCTL_EMI_GET_METADATA_SIZE = 0x224004;
    private const uint IOCTL_EMI_GET_METADATA = 0x224008;
    private const uint IOCTL_EMI_GET_MEASUREMENT = 0x22400C;
    private const int EmiMeasurementEntrySize = 16; // 8-byte energy + 8-byte timestamp

    private const uint GENERIC_READ = 0x80000000;
    private const uint FILE_SHARE_READ_WRITE = 0x00000003;
    private const uint OPEN_EXISTING = 3;
    private const uint DIGCF_PRESENT = 0x00000002;
    private const uint DIGCF_DEVICEINTERFACE = 0x00000010;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;

    private static readonly DEVPROPKEY DEVPKEY_Device_PowerData = new()
    {
        fmtid = new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"),
        pid = 32
    };

    private IntPtr _emiHandle = IntPtr.Zero;
    private int _emiPkgChannel = -1;
    private byte[]? _emiBuf;
    private ulong _prevEmiEnergy;
    private ulong _prevEmiTime;
    private double _lastCpuPowerW;
    private bool _hasCpuPower;

    private readonly PawnIoMsrReader _msrReader;

    private bool _nvmlInitialized;
    private bool _nvmlInitAttempted;
    private IntPtr _nvmlDevice;
    private uint _nvidiaDevInst;
    private bool _hasNvidiaDevInst;
    private bool _isOptimusHybrid;
    private int _consecutiveIdleGpuTicks;
    private long _nvmlPauseUntilTicks;
    private long _lastGpuPowerPollTicks;
    private double _cachedGpuPowerW;
    private bool _disposed;

    public SystemSensors()
    {
        _cpuBaseMhz = ReadCpuBaseMhz();
        // Init PawnIO first so we skip ACPI thermal polling when MSR is available
        _msrReader = new PawnIoMsrReader();
        InitPdh(needAcpiThermalFallback: !_msrReader.IsAvailable);
        InitCpuEmi();
        InitNvidiaDeviceNode();
    }

    private static double ReadCpuBaseMhz()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            if (key?.GetValue("~MHz") is int mhz && mhz > 500) return mhz;
        }
        catch { }
        return 2400.0;
    }

    private void InitPdh(bool needAcpiThermalFallback)
    {
        if (PdhOpenQuery(null, IntPtr.Zero, out _pdhQuery) != 0) return;

        // Use % Processor Time rather than % Processor Utility for consistent load readings
        PdhAddEnglishCounterW(_pdhQuery, @"\Processor Information(_Total)\% Processor Time", IntPtr.Zero, out _cpuUtilCounter);
        PdhAddEnglishCounterW(_pdhQuery, @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out _cpuPerfCounter);

        // Fall back to ACPI thermal zone only when PawnIO MSR is unavailable
        if (needAcpiThermalFallback &&
            (PdhAddEnglishCounterW(_pdhQuery, @"\Thermal Zone Information(\_TZ.THRM)\High Precision Temperature", IntPtr.Zero, out _cpuTempCounter) == 0 ||
             PdhAddEnglishCounterW(_pdhQuery, @"\Thermal Zone Information(\_TZ.TZ00)\High Precision Temperature", IntPtr.Zero, out _cpuTempCounter) == 0))
        {
            _hasCpuTempCounter = true;
        }

        PdhCollectQueryData(_pdhQuery);
    }

    private void InitCpuEmi()
    {
        try
        {
            Guid emiGuid = new("45BD8344-7ED6-49CF-A440-C276C933B053");
            IntPtr devInfo = SetupDiGetClassDevs(ref emiGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return;
            try
            {
                var ifData = new SP_DEVICE_INTERFACE_DATA { cbSize = (uint)Marshal.SizeOf<SP_DEVICE_INTERFACE_DATA>() };
                for (uint i = 0; i < 16 && SetupDiEnumDeviceInterfaces(devInfo, IntPtr.Zero, ref emiGuid, i, ref ifData); i++)
                {
                    uint req = 0;
                    SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifData, IntPtr.Zero, 0, out req, IntPtr.Zero);
                    if (req < 8 || req > 4096) continue;

                    IntPtr detailBuf = Marshal.AllocHGlobal((int)req);
                    try
                    {
                        Marshal.WriteInt32(detailBuf, IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetailW(devInfo, ref ifData, detailBuf, req, out _, IntPtr.Zero))
                            continue;

                        string? devPath = Marshal.PtrToStringUni(IntPtr.Add(detailBuf, 4));
                        if (string.IsNullOrEmpty(devPath)) continue;

                        IntPtr h = CreateFileW(devPath, GENERIC_READ, FILE_SHARE_READ_WRITE, IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
                        if (h == IntPtr.Zero || h == new IntPtr(-1)) continue;

                        byte[] verBuf = new byte[4];
                        if (!DeviceIoControl(h, IOCTL_EMI_GET_VERSION, IntPtr.Zero, 0, verBuf, 4, out _, IntPtr.Zero) ||
                            BitConverter.ToUInt16(verBuf, 0) != 2)
                        {
                            CloseHandle(h);
                            continue;
                        }

                        byte[] mszBuf = new byte[8];
                        if (!DeviceIoControl(h, IOCTL_EMI_GET_METADATA_SIZE, IntPtr.Zero, 0, mszBuf, 8, out _, IntPtr.Zero))
                        {
                            CloseHandle(h);
                            continue;
                        }

                        uint metaSize = BitConverter.ToUInt32(mszBuf, 0);
                        if (metaSize < 72 || metaSize > 65536)
                        {
                            CloseHandle(h);
                            continue;
                        }

                        byte[] meta = new byte[metaSize];
                        if (!DeviceIoControl(h, IOCTL_EMI_GET_METADATA, IntPtr.Zero, 0, meta, metaSize, out _, IntPtr.Zero))
                        {
                            CloseHandle(h);
                            continue;
                        }

                        int chCount = BitConverter.ToUInt16(meta, 66);
                        if (chCount <= 0 || chCount > 64)
                        {
                            CloseHandle(h);
                            continue;
                        }

                        int pkgIdx = -1;
                        int cpuFallbackIdx = -1;
                        int off = 68;
                        for (int c = 0; c < chCount && off + 6 <= meta.Length; c++)
                        {
                            int unit = BitConverter.ToInt32(meta, off);
                            ushort nameSz = BitConverter.ToUInt16(meta, off + 4);
                            string chName = off + 6 + nameSz <= meta.Length
                                ? Encoding.Unicode.GetString(meta, off + 6, nameSz).TrimEnd('\0')
                                : "";
                            off += 6 + nameSz;

                            if (unit == 0) // PicowattHours
                            {
                                if (chName.Contains("PKG", StringComparison.OrdinalIgnoreCase) ||
                                    chName.Contains("Package", StringComparison.OrdinalIgnoreCase))
                                {
                                    pkgIdx = c;
                                    break;
                                }
                                if (cpuFallbackIdx < 0 &&
                                    (chName.Contains("RAPL", StringComparison.OrdinalIgnoreCase) ||
                                     chName.Contains("Processor", StringComparison.OrdinalIgnoreCase) ||
                                     chName.Contains("CPU", StringComparison.OrdinalIgnoreCase)))
                                {
                                    cpuFallbackIdx = c;
                                }
                            }
                        }

                        int chosen = pkgIdx >= 0 ? pkgIdx : cpuFallbackIdx;
                        if (chosen >= 0)
                        {
                            byte[] meas = new byte[chCount * EmiMeasurementEntrySize];
                            if (DeviceIoControl(h, IOCTL_EMI_GET_MEASUREMENT, IntPtr.Zero, 0, meas, (uint)meas.Length, out _, IntPtr.Zero))
                            {
                                _emiHandle = h;
                                _emiPkgChannel = chosen;
                                _emiBuf = meas;
                                _prevEmiEnergy = BitConverter.ToUInt64(meas, chosen * EmiMeasurementEntrySize);
                                _prevEmiTime = BitConverter.ToUInt64(meas, chosen * EmiMeasurementEntrySize + 8);
                                break;
                            }
                        }

                        CloseHandle(h);
                    }
                    finally
                    {
                        Marshal.FreeHGlobal(detailBuf);
                    }
                }
            }
            finally
            {
                SetupDiDestroyDeviceInfoList(devInfo);
            }
        }
        catch { }
    }

    private void SampleCpuPower()
    {
        if (_emiHandle == IntPtr.Zero || _emiBuf == null || _emiPkgChannel < 0) return;
        try
        {
            if (DeviceIoControl(_emiHandle, IOCTL_EMI_GET_MEASUREMENT, IntPtr.Zero, 0, _emiBuf, (uint)_emiBuf.Length, out _, IntPtr.Zero))
            {
                int off = _emiPkgChannel * EmiMeasurementEntrySize;
                ulong energy = BitConverter.ToUInt64(_emiBuf, off);
                ulong time = BitConverter.ToUInt64(_emiBuf, off + 8);

                // Guard against counter reset/wrap (e.g. sleep/hibernate) or long pause gap (>10s)
                if (time <= _prevEmiTime || energy < _prevEmiEnergy)
                {
                    _prevEmiEnergy = energy;
                    _prevEmiTime = time;
                    return;
                }

                ulong dT = time - _prevEmiTime;
                if (dT > 100_000_000) // > 10 seconds gap (e.g. returning from Hidden/Compact mode)
                {
                    _prevEmiEnergy = energy;
                    _prevEmiTime = time;
                    return;
                }

                if (dT >= 100_000) // >= 10 ms (100ns ticks)
                {
                    ulong dE = energy - _prevEmiEnergy;
                    double dtSec = dT / 10_000_000.0;
                    double watts = (dE * 3.6e-9) / dtSec; // 1 pWh = 3.6e-9 J
                    if (watts >= 0.0 && watts < 350.0)
                    {
                        _lastCpuPowerW = watts;
                        _hasCpuPower = true;
                    }
                    _prevEmiEnergy = energy;
                    _prevEmiTime = time;
                }
            }
        }
        catch { }
    }

    private void InitNvidiaDeviceNode()
    {
        try
        {
            Guid displayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");
            IntPtr devInfo = SetupDiGetClassDevs(ref displayClass, "PCI", IntPtr.Zero, DIGCF_PRESENT);
            if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return;
            try
            {
                var devData = new SP_DEVINFO_DATA { cbSize = Marshal.SizeOf<SP_DEVINFO_DATA>() };
                char[] idBuf = new char[512];
                for (uint i = 0; SetupDiEnumDeviceInfo(devInfo, i, ref devData); i++)
                {
                    if (CM_Get_Device_IDW(devData.DevInst, idBuf, idBuf.Length, 0) == 0)
                    {
                        string id = new string(idBuf).TrimEnd('\0');
                        if (id.Contains("VEN_10DE", StringComparison.OrdinalIgnoreCase))
                        {
                            _nvidiaDevInst = devData.DevInst;
                            _hasNvidiaDevInst = true;
                            break;
                        }
                    }
                }
            }
            finally { SetupDiDestroyDeviceInfoList(devInfo); }
        }
        catch { }

        // Detect whether primary display runs on iGPU (hybrid/Optimus) or directly on NVIDIA
        _isOptimusHybrid = DetectOptimusHybrid();
    }

    private static bool DetectOptimusHybrid()
    {
        try
        {
            var dd = new DISPLAY_DEVICE { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
            for (uint i = 0; EnumDisplayDevicesW(null, i, ref dd, 0); i++)
            {
                if ((dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0)
                {
                    // If NVIDIA drives the primary display directly, D3 sleep handling is not needed
                    return !dd.DeviceString.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase);
                }
            }
        }
        catch { }
        return false;
    }

    private void InitNvml()
    {
        try
        {
            if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out _nvmlDevice) == 0)
                _nvmlInitialized = true;
        }
        catch { _nvmlInitialized = false; }
    }

    private bool IsNvidiaGpuSleepingD3()
    {
        if (!_hasNvidiaDevInst) return false;
        try
        {
            DEVPROPKEY key = DEVPKEY_Device_PowerData;
            uint propType = 0;
            uint bufSize = 64;
            byte[] buf = new byte[bufSize];
            int cr = CM_Get_DevNode_PropertyW(_nvidiaDevInst, ref key, out propType, buf, ref bufSize, 0);
            if (cr == 0 && bufSize >= 8)
                return BitConverter.ToInt32(buf, 4) >= 2; // CM_POWER_DATA.PD_MostRecentPowerState: D1..D3 >= 2
        }
        catch { }
        return false;
    }

    public void SetPaused(bool paused) => _msrReader.SetPaused(paused);

    public SystemTelemetry Sample(bool optimusSleepSafe, bool detailedMode)
    {
        double cpuUtil = 0, cpuClockGhz = _cpuBaseMhz / 1000.0, cpuTempC = 0, acpiTempC = 0;
        bool hasCpuTemp = false;

        if (_pdhQuery != IntPtr.Zero && PdhCollectQueryData(_pdhQuery) == 0)
        {
            if (_cpuUtilCounter != IntPtr.Zero &&
                PdhGetFormattedCounterValue(_cpuUtilCounter, PDH_FMT_DOUBLE, out _, out var vUtil) == 0 && vUtil.CStatus == 0)
                cpuUtil = Math.Clamp(vUtil.doubleValue, 0.0, 100.0);
            else
                cpuUtil = SampleCpuFallback();

            if (detailedMode && _cpuPerfCounter != IntPtr.Zero &&
                PdhGetFormattedCounterValue(_cpuPerfCounter, PDH_FMT_DOUBLE, out _, out var vPerf) == 0 && vPerf.CStatus == 0 && vPerf.doubleValue > 1.0)
                cpuClockGhz = (_cpuBaseMhz * (vPerf.doubleValue / 100.0)) / 1000.0;

            if (_hasCpuTempCounter && _cpuTempCounter != IntPtr.Zero &&
                PdhGetFormattedCounterValue(_cpuTempCounter, PDH_FMT_DOUBLE, out _, out var vTemp) == 0 && vTemp.CStatus == 0 && vTemp.doubleValue > 2000)
            {
                acpiTempC = (vTemp.doubleValue / 10.0) - 273.15;
            }
        }
        else
        {
            cpuUtil = SampleCpuFallback();
        }

        // Cached P-core average temperature from background MSR thread
        if (_msrReader.IsAvailable && _msrReader.TryGetCachedTemp(out double msrTemp))
        {
            cpuTempC = msrTemp;
            hasCpuTemp = true;
        }
        else if (acpiTempC is > 10 and < 120)
        {
            cpuTempC = acpiTempC;
            hasCpuTemp = true;
        }

        SampleCpuPower();

        double ramUsedGb = 0, ramTotalGb = 0, ramPct = 0;
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            ramTotalGb = mem.ullTotalPhys / 1073741824.0;
            ramUsedGb = (mem.ullTotalPhys - mem.ullAvailPhys) / 1073741824.0;
            ramPct = mem.dwMemoryLoad;
        }

        bool hasGpu = _hasNvidiaDevInst || _nvmlInitialized;
        bool gpuSleeping = false;
        double gpuUtil = 0, gpuTemp = 0, gpuPowerW = 0, vramUsed = 0, vramTotal = 0;
        uint gpuClock = 0;

        bool useOptimusSleep = optimusSleepSafe && _isOptimusHybrid && _hasNvidiaDevInst;

        if (useOptimusSleep && IsNvidiaGpuSleepingD3())
        {
            hasGpu = true;
            gpuSleeping = true;
            _consecutiveIdleGpuTicks = 0;
            _nvmlPauseUntilTicks = 0;
        }
        else if (useOptimusSleep && Environment.TickCount64 < _nvmlPauseUntilTicks)
        {
            // Wait for the driver's idle timer so the dGPU can enter D3
            hasGpu = true;
            gpuSleeping = true;
        }
        else
        {
            if (!_nvmlInitAttempted)
            {
                _nvmlInitAttempted = true;
                InitNvml();
            }
            hasGpu = _nvmlInitialized;
            if (_nvmlInitialized)
            {
                if (nvmlDeviceGetUtilizationRates(_nvmlDevice, out var u) == 0) gpuUtil = u.gpu;
                if (nvmlDeviceGetTemperature(_nvmlDevice, 0, out uint t) == 0) gpuTemp = t;

                // Throttle NVML power queries to ~1.8s intervals
                long nowTicks = Environment.TickCount64;
                if (_lastGpuPowerPollTicks == 0 || nowTicks - _lastGpuPowerPollTicks >= 1800)
                {
                    if (nvmlDeviceGetPowerUsage(_nvmlDevice, out uint mw) == 0)
                        _cachedGpuPowerW = mw / 1000.0;
                    _lastGpuPowerPollTicks = nowTicks;
                }
                gpuPowerW = _cachedGpuPowerW;

                // Query clocks/VRAM only in Detailed mode or when checking Optimus idle state
                if (detailedMode)
                {
                    if (nvmlDeviceGetClockInfo(_nvmlDevice, 0, out uint clk) == 0) gpuClock = clk;
                }
                if (detailedMode || (useOptimusSleep && gpuUtil == 0))
                {
                    if (nvmlDeviceGetMemoryInfo(_nvmlDevice, out var mi) == 0)
                    {
                        vramUsed = mi.used / 1073741824.0;
                        vramTotal = mi.total / 1073741824.0;
                    }
                }

                // On hybrid laptops, pause NVML briefly when dGPU is idle so it can enter D3
                if (useOptimusSleep && gpuUtil == 0 && vramUsed < 0.30)
                {
                    _consecutiveIdleGpuTicks++;
                    if (_consecutiveIdleGpuTicks >= 3)
                    {
                        _consecutiveIdleGpuTicks = 0;
                        _nvmlPauseUntilTicks = Environment.TickCount64 + 10_000;
                    }
                }
                else
                {
                    _consecutiveIdleGpuTicks = 0;
                }
            }
        }

        return new SystemTelemetry(cpuUtil, cpuClockGhz, cpuTempC, hasCpuTemp,
            _lastCpuPowerW, _hasCpuPower,
            ramUsedGb, ramTotalGb, ramPct,
            hasGpu, gpuSleeping, gpuUtil, gpuTemp, gpuPowerW, gpuClock, vramUsed, vramTotal);
    }

    private double SampleCpuFallback()
    {
        if (!GetSystemTimes(out ulong idle, out ulong kernel, out ulong user)) return 0;
        if (_prevKernel == 0) { _prevIdle = idle; _prevKernel = kernel; _prevUser = user; return 0; }
        ulong dIdle = idle - _prevIdle;
        ulong dTotal = (kernel - _prevKernel) + (user - _prevUser);
        _prevIdle = idle; _prevKernel = kernel; _prevUser = user;
        return dTotal == 0 ? 0 : Math.Clamp((1.0 - (double)dIdle / dTotal) * 100.0, 0.0, 100.0);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _msrReader.Dispose();
        if (_pdhQuery != IntPtr.Zero) { PdhCloseQuery(_pdhQuery); _pdhQuery = IntPtr.Zero; }
        if (_emiHandle != IntPtr.Zero) { CloseHandle(_emiHandle); _emiHandle = IntPtr.Zero; }
        if (_nvmlInitialized) { try { nvmlShutdown(); } catch { } _nvmlInitialized = false; }
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct PDH_FMT_COUNTERVALUE
    {
        [FieldOffset(0)] public uint CStatus;
        [FieldOffset(8)] public double doubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NVML_UTIL
    {
        public uint gpu;
        public uint memory;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NVML_MEM
    {
        public ulong total;
        public ulong free;
        public ulong used;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVINFO_DATA
    {
        public int cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SP_DEVICE_INTERFACE_DATA
    {
        public uint cbSize;
        public Guid InterfaceClassGuid;
        public uint Flags;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DEVPROPKEY
    {
        public Guid fmtid;
        public uint pid;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(string? src, IntPtr userData, out IntPtr query);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);

    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);

    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PDH_FMT_COUNTERVALUE value);

    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out ulong idleTime, out ulong kernelTime, out ulong userTime);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(IntPtr h, uint code, IntPtr inB, uint inS, byte[] outB, uint outS, out uint ret, IntPtr ov);

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr h);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevs(ref Guid classGuid, string? enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SP_DEVINFO_DATA deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInterfaces(
        IntPtr deviceInfoSet,
        IntPtr deviceInfoData,
        ref Guid interfaceClassGuid,
        uint memberIndex,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(
        IntPtr deviceInfoSet,
        ref SP_DEVICE_INTERFACE_DATA deviceInterfaceData,
        IntPtr detail,
        uint detailSize,
        out uint requiredSize,
        IntPtr deviceInfoData);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_IDW(uint dnDevInst, [Out] char[] buffer, int bufferLen, uint ulFlags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_DevNode_PropertyW(
        uint dnDevInst,
        ref DEVPROPKEY propertyKey,
        out uint propertyType,
        [Out] byte[] propertyBuffer,
        ref uint propertyBufferSize,
        uint ulFlags);

    [DllImport("nvml.dll")]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll")]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint idx, out IntPtr dev);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetTemperature(IntPtr dev, uint sensor, out uint temp);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetPowerUsage(IntPtr dev, out uint mw);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetClockInfo(IntPtr dev, uint type, out uint mhz);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetUtilizationRates(IntPtr dev, out NVML_UTIL util);

    [DllImport("nvml.dll")]
    private static extern int nvmlDeviceGetMemoryInfo(IntPtr dev, out NVML_MEM mem);
}
