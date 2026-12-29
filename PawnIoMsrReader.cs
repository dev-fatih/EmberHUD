using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using Microsoft.Win32;

namespace EmberHUD;

/// <summary>
/// Reads Intel core DTS temperature (MSR 0x19C) via PawnIO on a lowest-priority 1 Hz thread.
/// </summary>
public sealed class PawnIoMsrReader : IDisposable
{
    private const uint MSR_IA32_TEMPERATURE_TARGET = 0x1A2;
    private const uint MSR_IA32_PACKAGE_THERM_STATUS = 0x1B1;
    private const uint MSR_IA32_THERM_STATUS = 0x19C;
    private const uint SC_MANAGER_CONNECT = 0x0001;
    private const uint SERVICE_START = 0x0010;

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PawnIoOpenDelegate(out IntPtr handle);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PawnIoLoadDelegate(IntPtr handle, byte[] blob, UIntPtr size);

    [UnmanagedFunctionPointer(CallingConvention.StdCall, CharSet = CharSet.Ansi)]
    private delegate int PawnIoExecuteDelegate(
        IntPtr handle,
        string name,
        ulong[] inBuf,
        UIntPtr inSize,
        ulong[] outBuf,
        UIntPtr outSize,
        out UIntPtr retSize);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int PawnIoCloseDelegate(IntPtr handle);

    private IntPtr _libHandle;
    private IntPtr _pawnHandle;
    private PawnIoExecuteDelegate? _execute;
    private PawnIoCloseDelegate? _close;

    private readonly ulong[] _inBuf = new ulong[1];
    private readonly ulong[] _outBuf = new ulong[1];
    private readonly ulong[] _physicalCoreMasks;
    private int _tjMax = 100;

    private readonly ManualResetEventSlim _stopEvent = new(false);
    private Thread? _workerThread;
    private double _cachedTempC;
    private volatile bool _hasTemp;
    private volatile bool _paused;
    private volatile bool _disposed;

    public bool IsAvailable => _pawnHandle != IntPtr.Zero && _execute != null;
    public int TjMax => _tjMax;
    public int PhysicalCoreCount => _physicalCoreMasks.Length;

    public PawnIoMsrReader()
    {
        if (!IsIntelCpu())
        {
            _physicalCoreMasks = [];
            return;
        }

        _physicalCoreMasks = EnumeratePhysicalCoreMasks();
        TryInit();
        if (IsAvailable)
        {
            // Initial read so the first HUD frame has a temperature value
            SampleOnce();
            _workerThread = new Thread(PollLoop)
            {
                Name = "EmberHUD-MSR",
                IsBackground = true,
                Priority = ThreadPriority.Lowest
            };
            _workerThread.Start();
        }
    }

    private static bool IsIntelCpu()
    {
        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
            string? vendor = key?.GetValue("VendorIdentifier") as string;
            return string.Equals(vendor, "GenuineIntel", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public void SetPaused(bool paused) => _paused = paused;

    public bool TryGetCachedTemp(out double tempC)
    {
        tempC = Volatile.Read(ref _cachedTempC);
        return _hasTemp && tempC is >= 10.0 and <= 120.0;
    }

    private void PollLoop()
    {
        while (!_disposed)
        {
            if (_stopEvent.Wait(1000)) break;
            if (_disposed) break;
            if (_paused) continue;
            SampleOnce();
        }
    }

    private void SampleOnce()
    {
        if (!IsAvailable) return;
        try
        {
            if (TryReadPhysicalCoreAvg(out double avg))
            {
                Volatile.Write(ref _cachedTempC, avg);
                _hasTemp = true;
                return;
            }
            if (TryReadPackageTemp(out double pkg))
            {
                Volatile.Write(ref _cachedTempC, pkg);
                _hasTemp = true;
            }
        }
        catch { }
    }

    private void TryInit()
    {
        try
        {
            string[] candidatePaths =
            {
                @"C:\Program Files\PawnIO\PawnIOLib.dll",
                Path.Combine(AppContext.BaseDirectory, "PawnIOLib.dll"),
                "PawnIOLib.dll"
            };

            foreach (string path in candidatePaths)
            {
                if (NativeLibrary.TryLoad(path, out _libHandle))
                    break;
            }
            if (_libHandle == IntPtr.Zero) return;

            var fnOpen = Marshal.GetDelegateForFunctionPointer<PawnIoOpenDelegate>(
                NativeLibrary.GetExport(_libHandle, "pawnio_open"));
            var fnLoad = Marshal.GetDelegateForFunctionPointer<PawnIoLoadDelegate>(
                NativeLibrary.GetExport(_libHandle, "pawnio_load"));
            _execute = Marshal.GetDelegateForFunctionPointer<PawnIoExecuteDelegate>(
                NativeLibrary.GetExport(_libHandle, "pawnio_execute"));
            _close = Marshal.GetDelegateForFunctionPointer<PawnIoCloseDelegate>(
                NativeLibrary.GetExport(_libHandle, "pawnio_close"));

            if (fnOpen(out _pawnHandle) < 0 || _pawnHandle == IntPtr.Zero)
            {
                TryStartPawnIoService();
                if (fnOpen(out _pawnHandle) < 0 || _pawnHandle == IntPtr.Zero)
                {
                    _pawnHandle = IntPtr.Zero;
                    return;
                }
            }

            byte[]? blob = LoadIntelMsrBlob();
            if (blob == null || blob.Length == 0 || fnLoad(_pawnHandle, blob, (UIntPtr)blob.Length) < 0)
            {
                ClosePawnHandle();
                return;
            }

            if (TryReadMsr(MSR_IA32_TEMPERATURE_TARGET, out ulong targetVal))
            {
                int tj = (int)((targetVal >> 16) & 0xFF);
                if (tj is >= 70 and <= 125)
                    _tjMax = tj;
            }
        }
        catch
        {
            ClosePawnHandle();
        }
    }

    private static ulong[] EnumeratePhysicalCoreMasks()
    {
        var allCores = new List<(ulong Mask, byte EffClass)>(16);
        byte maxEffClass = 0;
        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(0, IntPtr.Zero, ref len);
            if (len > 0 && len < 262144)
            {
                IntPtr buf = Marshal.AllocHGlobal((int)len);
                try
                {
                    if (GetLogicalProcessorInformationEx(0, buf, ref len))
                    {
                        int offset = 0;
                        while (offset + 40 <= len)
                        {
                            int rel = Marshal.ReadInt32(buf, offset);
                            int size = Marshal.ReadInt32(buf, offset + 4);
                            if (size <= 0) break;
                            if (rel == 0 && offset + 40 <= len) // RelationProcessorCore
                            {
                                // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX (x64):
                                // +8: Processor.Flags, +9: EfficiencyClass, +30: GroupCount, +32: GroupMask[0].Mask
                                byte effClass = Marshal.ReadByte(buf, offset + 9);
                                ushort groupCount = (ushort)Marshal.ReadInt16(buf, offset + 30);
                                if (groupCount >= 1)
                                {
                                    ulong groupMask = (ulong)Marshal.ReadInt64(buf, offset + 32);
                                    if (groupMask != 0)
                                    {
                                        // Pick one logical processor per physical core
                                        ulong singleBit = groupMask & (~groupMask + 1UL);
                                        allCores.Add((singleBit, effClass));
                                        if (effClass > maxEffClass) maxEffClass = effClass;
                                    }
                                }
                            }
                            offset += size;
                        }
                    }
                }
                finally
                {
                    Marshal.FreeHGlobal(buf);
                }
            }
        }
        catch { }

        // On hybrid Intel CPUs, average P-cores (highest efficiency class) so idle E-cores don't skew load temp
        var masks = new List<ulong>(16);
        foreach (var c in allCores)
        {
            if (c.EffClass == maxEffClass)
                masks.Add(c.Mask);
        }

        if (masks.Count == 0)
        {
            int count = Math.Min(Environment.ProcessorCount, 64);
            for (int i = 0; i < count; i++) masks.Add(1UL << i);
        }
        return masks.ToArray();
    }

    private bool TryReadPhysicalCoreAvg(out double avgTempC)
    {
        avgTempC = 0;
        if (_physicalCoreMasks.Length == 0) return false;

        IntPtr thread = GetCurrentThread();
        UIntPtr prevMask = UIntPtr.Zero;
        double sum = 0;
        int count = 0;

        try
        {
            for (int i = 0; i < _physicalCoreMasks.Length; i++)
            {
                UIntPtr old = SetThreadAffinityMask(thread, (UIntPtr)_physicalCoreMasks[i]);
                if (old == UIntPtr.Zero) continue;
                if (prevMask == UIntPtr.Zero) prevMask = old;

                if (TryReadMsr(MSR_IA32_THERM_STATUS, out ulong val) && ((val & (1UL << 31)) != 0))
                {
                    int delta = (int)((val >> 16) & 0x7F);
                    int t = _tjMax - delta;
                    if (t is >= 10 and <= 120)
                    {
                        sum += t;
                        count++;
                    }
                }
            }
        }
        finally
        {
            if (prevMask != UIntPtr.Zero)
                SetThreadAffinityMask(thread, prevMask);
        }

        if (count == 0) return false;
        avgTempC = sum / count;
        return true;
    }

    private bool TryReadPackageTemp(out double tempC)
    {
        tempC = 0;
        if (!TryReadMsr(MSR_IA32_PACKAGE_THERM_STATUS, out ulong val)) return false;
        int delta = (int)((val >> 16) & 0x7F);
        int t = _tjMax - delta;
        if (t is < 10 or > 120) return false;
        tempC = t;
        return true;
    }

    private bool TryReadMsr(uint msr, out ulong value)
    {
        value = 0;
        if (_pawnHandle == IntPtr.Zero || _execute == null) return false;
        _inBuf[0] = msr;
        int hr = _execute(_pawnHandle, "ioctl_read_msr", _inBuf, (UIntPtr)1, _outBuf, (UIntPtr)1, out UIntPtr ret);
        if (hr < 0 || ret == UIntPtr.Zero) return false;
        value = _outBuf[0];
        return true;
    }

    private static byte[]? LoadIntelMsrBlob()
    {
        // Check for an external IntelMSR.bin next to the executable first
        try
        {
            string externalPath = Path.Combine(AppContext.BaseDirectory, "IntelMSR.bin");
            if (File.Exists(externalPath))
                return File.ReadAllBytes(externalPath);
        }
        catch { }

        using var stream = Assembly.GetExecutingAssembly()
            .GetManifestResourceStream("EmberHUD.Assets.IntelMSR.bin");
        if (stream == null) return null;
        using var ms = new MemoryStream((int)stream.Length);
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static void TryStartPawnIoService()
    {
        IntPtr scm = OpenSCManagerW(null, null, SC_MANAGER_CONNECT);
        if (scm == IntPtr.Zero) return;
        try
        {
            IntPtr svc = OpenServiceW(scm, "PawnIO", SERVICE_START);
            if (svc == IntPtr.Zero) return;
            try
            {
                if (StartServiceW(svc, 0, IntPtr.Zero))
                    Thread.Sleep(150);
            }
            finally { CloseServiceHandle(svc); }
        }
        finally { CloseServiceHandle(scm); }
    }

    private void ClosePawnHandle()
    {
        if (_pawnHandle != IntPtr.Zero)
        {
            try { _close?.Invoke(_pawnHandle); } catch { }
            _pawnHandle = IntPtr.Zero;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _stopEvent.Set();
        _workerThread?.Join(500);
        _stopEvent.Dispose();
        ClosePawnHandle();
        if (_libHandle != IntPtr.Zero)
        {
            try { NativeLibrary.Free(_libHandle); } catch { }
            _libHandle = IntPtr.Zero;
        }
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string? machineName, string? databaseName, uint desiredAccess);
    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr scManager, string serviceName, uint desiredAccess);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool StartServiceW(IntPtr service, uint numServiceArgs, IntPtr serviceArgVectors);
    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool CloseServiceHandle(IntPtr handle);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(IntPtr hThread, UIntPtr dwThreadAffinityMask);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(int relationshipType, IntPtr buffer, ref uint returnLength);
}
