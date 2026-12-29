using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace EmberHUD;

public readonly record struct FrameMetrics(
    bool HasActiveFrames,
    double Fps,
    double OnePercentLowFps,
    double AvgFrameTimeMs,
    string ActiveProcessName,
    double[] RecentFrameTimesMs,
    bool IsEtwActive,
    string? ErrorMessage);

/// <summary>
/// Tracks FPS, 1% low, and frame times via Windows ETW
/// (Microsoft-Windows-DXGI and Microsoft-Windows-DxgKrnl Present events).
/// </summary>
public sealed unsafe class EtwFrameTracker : IDisposable
{
    private const string SessionName = "EmberHUD_ETW_FrameSession";
    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid DxgKrnlProviderGuid = new("802EC45A-1E99-4B83-9920-87C98277BA9D");

    private const ushort DxgiPresentStartId = 42;
    private const ushort DxgKrnlPresentStartId = 184;

    private const uint EVENT_TRACE_REAL_TIME_MODE = 0x00000100;
    private const uint PROCESS_TRACE_MODE_REAL_TIME = 0x00000100;
    private const uint PROCESS_TRACE_MODE_EVENT_RECORD = 0x10000000;
    private const uint WNODE_FLAG_TRACED_GUID = 0x00020000;
    private const uint EVENT_TRACE_CONTROL_STOP = 1;
    private const uint EVENT_CONTROL_CODE_ENABLE_PROVIDER = 1;
    private const byte TRACE_LEVEL_INFORMATION = 4;
    private const uint ENABLE_TRACE_PARAMETERS_VERSION_2 = 2;
    private const uint EVENT_FILTER_TYPE_EVENT_ID = 0x80000200;

    private static readonly HashSet<string> IgnoredDesktopProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "EmberHUD", "explorer", "dwm", "ShellExperienceHost", "StartMenuExperienceHost",
        "SearchHost", "TextInputHost", "ApplicationFrameHost", "LockApp", "Idle", "System"
    };

    private readonly object _sync = new();
    private readonly long _qpcFreq;
    private readonly uint _selfPid = (uint)Environment.ProcessId;

    private const int RingCapacity = 2048;
    private readonly double[] _dtRing = new double[RingCapacity];
    private readonly long[] _tsRing = new long[RingCapacity];
    private int _ringHead;
    private int _ringCount;

    private const int GraphCapacity = 60;
    private readonly double[] _graphRing = new double[GraphCapacity];
    private readonly List<double> _sampleScratch = new(512);
    private int _graphHead;
    private int _graphCount;

    private uint _trackedPid;
    private string _trackedName = "";
    private long _lastFgCheckTicks;
    private long _lastPresentQpc;
    private bool _pidUsesDxgi;

    private ulong _sessionHandle;
    private ulong _traceHandle = ulong.MaxValue;
    private Thread? _traceThread;
    private volatile bool _disposed;
    private volatile bool _paused;
    private volatile bool _etwActive;
    private string? _errorMessage;
    private EventRecordCallback? _callbackDelegate;

    public void SetPaused(bool paused) => _paused = paused;

    public EtwFrameTracker()
    {
        QueryPerformanceFrequency(out _qpcFreq);
        if (_qpcFreq <= 0) _qpcFreq = 10_000_000;
    }

    public void Start()
    {
        StopExistingSession();

        int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + (SessionName.Length + 2) * 2 + 64;
        IntPtr propsPtr = Marshal.AllocHGlobal(propsSize);
        try
        {
            ZeroMemory(propsPtr, propsSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER
                {
                    BufferSize = (uint)propsSize,
                    Flags = WNODE_FLAG_TRACED_GUID,
                    ClientContext = 1
                },
                BufferSize = 64,
                MinimumBuffers = 2,
                MaximumBuffers = 6,
                LogFileMode = EVENT_TRACE_REAL_TIME_MODE,
                FlushTimer = 1,
                LoggerNameOffset = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()
            };
            Marshal.StructureToPtr(props, propsPtr, false);

            uint status = StartTraceW(out _sessionHandle, SessionName, propsPtr);
            if (status != 0)
            {
                _errorMessage = status == 5 ? "Run as Admin for FPS" : $"ETW err {status}";
                _etwActive = false;
                return;
            }
        }
        finally
        {
            Marshal.FreeHGlobal(propsPtr);
        }

        // Filter at provider level to Present start events only (DXGI=42, DxgKrnl=184)
        // to avoid high-volume DxgKrnl event traffic during gameplay.
        EnableProviderWithEventIdFilter(_sessionHandle, DxgiProviderGuid, 0x1, DxgiPresentStartId);
        EnableProviderWithEventIdFilter(_sessionHandle, DxgKrnlProviderGuid, 0x1, DxgKrnlPresentStartId);

        _callbackDelegate = OnEventRecord;
        var logFile = new EVENT_TRACE_LOGFILEW
        {
            LoggerName = SessionName,
            ProcessTraceMode = PROCESS_TRACE_MODE_REAL_TIME | PROCESS_TRACE_MODE_EVENT_RECORD,
            EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_callbackDelegate)
        };

        _traceHandle = OpenTraceW(ref logFile);
        if (_traceHandle == ulong.MaxValue || _traceHandle == 0)
        {
            _errorMessage = $"OpenTrace err {Marshal.GetLastWin32Error()}";
            StopExistingSession();
            return;
        }

        _etwActive = true;
        _traceThread = new Thread(TraceWorker)
        {
            Name = "EmberHUD-ETW",
            IsBackground = true,
            Priority = ThreadPriority.BelowNormal
        };
        _traceThread.Start();
    }

    private void TraceWorker()
    {
        try
        {
            ulong h = _traceHandle;
            ProcessTrace(&h, 1, IntPtr.Zero, IntPtr.Zero);
        }
        catch { }
        finally { _etwActive = false; }
    }

    private void OnEventRecord(EVENT_RECORD* record)
    {
        if (_disposed || _paused || record == null) return;

        ushort id = record->EventHeader.EventDescriptor.Id;
        Guid provider = record->EventHeader.ProviderId;

        bool isDxgi = id == DxgiPresentStartId && provider == DxgiProviderGuid;
        bool isDxgKrnl = id == DxgKrnlPresentStartId && provider == DxgKrnlProviderGuid;
        if (!isDxgi && !isDxgKrnl) return;

        uint pid = record->EventHeader.ProcessId;
        if (pid == 0 || pid == _selfPid) return;

        uint fgPid = Volatile.Read(ref _trackedPid);
        if (fgPid == 0 || pid != fgPid) return;

        long ts = record->EventHeader.TimeStamp;

        lock (_sync)
        {
            if (pid != _trackedPid) return;

            if (isDxgi) _pidUsesDxgi = true;
            else if (_pidUsesDxgi) return;

            if (_lastPresentQpc > 0)
            {
                double dtMs = (ts - _lastPresentQpc) * 1000.0 / _qpcFreq;
                if (dtMs < 0.8) return;
                if (dtMs <= 500.0)
                {
                    _dtRing[_ringHead] = dtMs;
                    _tsRing[_ringHead] = ts;
                    _ringHead = (_ringHead + 1) % RingCapacity;
                    if (_ringCount < RingCapacity) _ringCount++;

                    _graphRing[_graphHead] = dtMs;
                    _graphHead = (_graphHead + 1) % GraphCapacity;
                    if (_graphCount < GraphCapacity) _graphCount++;
                }
            }
            _lastPresentQpc = ts;
        }
    }

    public FrameMetrics Sample(bool includeGraph = false)
    {
        RefreshForegroundProcess();

        QueryPerformanceCounter(out long nowQpc);
        long window1s = _qpcFreq;
        long window25s = (long)(_qpcFreq * 2.5);

        _sampleScratch.Clear();
        double sum1s = 0;
        int count1s = 0;
        double[] graphCopy = [];
        string procName;

        lock (_sync)
        {
            procName = _trackedName;
            for (int i = 0; i < _ringCount; i++)
            {
                int idx = (_ringHead - 1 - i + RingCapacity) % RingCapacity;
                long age = nowQpc - _tsRing[idx];
                if (age > window25s) break;

                double dt = _dtRing[idx];
                _sampleScratch.Add(dt);
                if (age <= window1s)
                {
                    sum1s += dt;
                    count1s++;
                }
            }

            if (includeGraph && _graphCount >= 2)
            {
                graphCopy = new double[_graphCount];
                for (int i = 0; i < _graphCount; i++)
                {
                    int idx = (_graphHead - _graphCount + i + GraphCapacity) % GraphCapacity;
                    graphCopy[i] = _graphRing[idx];
                }
            }
        }

        if (count1s < 3 || _sampleScratch.Count < 3)
            return new FrameMetrics(false, 0, 0, 0, procName, [], _etwActive, _errorMessage);

        double avgDt = sum1s / count1s;
        double fps = avgDt > 0.01 ? 1000.0 / avgDt : 0;

        _sampleScratch.Sort((a, b) => b.CompareTo(a));
        int worstCount = Math.Max(1, (int)Math.Ceiling(_sampleScratch.Count * 0.01));
        double worstSum = 0;
        for (int i = 0; i < worstCount; i++) worstSum += _sampleScratch[i];
        double worstAvgDt = worstSum / worstCount;
        double onePctLow = worstAvgDt > 0.01 ? Math.Min(fps, 1000.0 / worstAvgDt) : fps;

        return new FrameMetrics(true, fps, onePctLow, avgDt, procName, graphCopy, _etwActive, _errorMessage);
    }

    private void RefreshForegroundProcess()
    {
        long now = Environment.TickCount64;
        if (now - _lastFgCheckTicks < 250) return;
        _lastFgCheckTicks = now;

        IntPtr fgHwnd = GetForegroundWindow();
        if (fgHwnd == IntPtr.Zero) return;

        GetWindowThreadProcessId(fgHwnd, out uint fgPid);
        if (fgPid == 0 || fgPid == _selfPid || fgPid == _trackedPid) return;

        string name = "";
        try { using var p = Process.GetProcessById((int)fgPid); name = p.ProcessName; } catch { }

        // Resolve UWP / Microsoft Store / Xbox Game Pass games hosted inside ApplicationFrameHost
        if (string.Equals(name, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
        {
            IntPtr coreHwnd = FindWindowExW(fgHwnd, IntPtr.Zero, "Windows.UI.Core.CoreWindow", null);
            if (coreHwnd != IntPtr.Zero)
            {
                GetWindowThreadProcessId(coreHwnd, out uint childPid);
                if (childPid != 0 && childPid != fgPid && childPid != _selfPid)
                {
                    if (childPid == _trackedPid) return;
                    fgPid = childPid;
                    name = "";
                    try { using var p = Process.GetProcessById((int)fgPid); name = p.ProcessName; } catch { }
                }
            }
        }

        if (IgnoredDesktopProcesses.Contains(name))
        {
            lock (_sync)
            {
                ResetTrackedProcessLocked(0, "");
            }
            return;
        }

        lock (_sync)
        {
            ResetTrackedProcessLocked(fgPid, name);
        }
    }

    private void ResetTrackedProcessLocked(uint pid, string name)
    {
        _trackedPid = pid;
        _trackedName = name;
        _ringHead = 0;
        _ringCount = 0;
        _graphHead = 0;
        _graphCount = 0;
        _lastPresentQpc = 0;
        _pidUsesDxgi = false;
    }

    private static void StopExistingSession()
    {
        int propsSize = Marshal.SizeOf<EVENT_TRACE_PROPERTIES>() + (SessionName.Length + 2) * 2 + 64;
        IntPtr propsPtr = Marshal.AllocHGlobal(propsSize);
        try
        {
            ZeroMemory(propsPtr, propsSize);
            var props = new EVENT_TRACE_PROPERTIES
            {
                Wnode = new WNODE_HEADER { BufferSize = (uint)propsSize },
                LoggerNameOffset = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>()
            };
            Marshal.StructureToPtr(props, propsPtr, false);
            ControlTraceW(0, SessionName, propsPtr, EVENT_TRACE_CONTROL_STOP);
        }
        finally { Marshal.FreeHGlobal(propsPtr); }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopExistingSession();
        if (_traceHandle != ulong.MaxValue && _traceHandle != 0)
        {
            CloseTrace(_traceHandle);
            _traceHandle = ulong.MaxValue;
        }
        _traceThread?.Join(500);
        GC.KeepAlive(_callbackDelegate);
    }

    private static void EnableProviderWithEventIdFilter(ulong sessionHandle, Guid providerGuid, ulong keyword, ushort eventId)
    {
        var filterEventId = new EVENT_FILTER_EVENT_ID
        {
            FilterIn = 1,
            Reserved = 0,
            Count = 1,
            EventId = eventId
        };

        int idSize = Marshal.SizeOf<EVENT_FILTER_EVENT_ID>();
        int descSize = Marshal.SizeOf<EVENT_FILTER_DESCRIPTOR>();
        int paramSize = Marshal.SizeOf<ENABLE_TRACE_PARAMETERS>();

        IntPtr idPtr = Marshal.AllocHGlobal(idSize);
        IntPtr descPtr = Marshal.AllocHGlobal(descSize);
        IntPtr paramPtr = Marshal.AllocHGlobal(paramSize);
        try
        {
            Marshal.StructureToPtr(filterEventId, idPtr, false);
            var desc = new EVENT_FILTER_DESCRIPTOR
            {
                Ptr = (ulong)idPtr.ToInt64(),
                Size = (uint)idSize,
                Type = EVENT_FILTER_TYPE_EVENT_ID
            };
            Marshal.StructureToPtr(desc, descPtr, false);

            var enableParams = new ENABLE_TRACE_PARAMETERS
            {
                Version = ENABLE_TRACE_PARAMETERS_VERSION_2,
                EnableProperty = 0,
                ControlFlags = 0,
                SourceId = Guid.Empty,
                EnableFilterDesc = descPtr,
                FilterDescCount = 1
            };
            Marshal.StructureToPtr(enableParams, paramPtr, false);

            uint st = EnableTraceEx2(sessionHandle, ref providerGuid, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                TRACE_LEVEL_INFORMATION, keyword, 0, 0, paramPtr);

            // Fall back to unfiltered subscription only for DXGI
            if (st != 0 && providerGuid == DxgiProviderGuid)
            {
                EnableTraceEx2(sessionHandle, ref providerGuid, EVENT_CONTROL_CODE_ENABLE_PROVIDER,
                    TRACE_LEVEL_INFORMATION, keyword, 0, 0, IntPtr.Zero);
            }
        }
        finally
        {
            Marshal.FreeHGlobal(paramPtr);
            Marshal.FreeHGlobal(descPtr);
            Marshal.FreeHGlobal(idPtr);
        }
    }

    private static void ZeroMemory(IntPtr ptr, int size)
    {
        NativeMemory.Clear((void*)ptr, (nuint)size);
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void EventRecordCallback(EVENT_RECORD* eventRecord);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public IntPtr LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TIME_ZONE_INFORMATION
    {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string StandardName;
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DaylightName;
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public IntPtr LoggerName;
        public IntPtr LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public IntPtr MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        public string? LogFileName;
        public string? LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public IntPtr BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public IntPtr EventRecordCallback;
        public uint IsKernelTrace;
        public IntPtr Context;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public ulong ProcessorTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ETW_BUFFER_CONTEXT
    {
        public byte ProcessorNumber;
        public byte Alignment;
        public ushort LoggerId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_RECORD
    {
        public EVENT_HEADER EventHeader;
        public ETW_BUFFER_CONTEXT BufferContext;
        public ushort ExtendedDataCount;
        public ushort UserDataLength;
        public IntPtr ExtendedData;
        public IntPtr UserData;
        public IntPtr UserContext;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct EVENT_FILTER_EVENT_ID
    {
        public byte FilterIn;
        public byte Reserved;
        public ushort Count;
        public ushort EventId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_FILTER_DESCRIPTOR
    {
        public ulong Ptr;
        public uint Size;
        public uint Type;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ENABLE_TRACE_PARAMETERS
    {
        public uint Version;
        public uint EnableProperty;
        public uint ControlFlags;
        public Guid SourceId;
        public IntPtr EnableFilterDesc;
        public uint FilterDescCount;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong sessionHandle, string instanceName, IntPtr properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong sessionHandle, string instanceName, IntPtr properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        IntPtr enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logfile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(ulong* handleArray, uint handleCount, IntPtr startTime, IntPtr endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceCounter(out long lpPerformanceCount);

    [DllImport("kernel32.dll")]
    private static extern bool QueryPerformanceFrequency(out long lpFrequency);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowExW(IntPtr hwndParent, IntPtr hwndChildAfter, string? lpszClass, string? lpszWindow);
}
