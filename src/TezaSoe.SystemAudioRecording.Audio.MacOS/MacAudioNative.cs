using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;

namespace TezaSoe.SystemAudioRecording.Audio.MacOS;

/// <summary>
/// P/Invoke surface of libsystemaudiorecording_macos.dylib (built from native/macos by
/// build-macos-helper.sh). The library is loaded lazily so the desktop app still starts, and
/// reports "not supported" instead of crashing, on macOS versions without the tap API.
/// </summary>
public static unsafe class MacAudioNative
{
    internal const string LibraryName = "libsystemaudiorecording_macos.dylib";
    public const int MaxBlockFrames = 4096;
    private const int ErrorBufferSize = 512;

    private static readonly object LoadGate = new();
    private static bool _loaded;
    private static string? _loadError;
    private static string? _resolvedPath;

    static MacAudioNative()
    {
        NativeLibrary.SetDllImportResolver(typeof(MacAudioNative).Assembly, Resolve);
    }

    public static bool IsLoaded
    {
        get { lock (LoadGate) return _loaded; }
    }

    public static string? ResolvedPath
    {
        get { lock (LoadGate) return _resolvedPath; }
    }

    public static bool TryLoad(out string? error)
    {
        lock (LoadGate)
        {
            if (_loaded)
            {
                error = null;
                return true;
            }
            if (!OperatingSystem.IsMacOS())
            {
                _loadError = "the macOS audio helper can only be loaded on macOS";
                error = _loadError;
                return false;
            }
            string? path = FindLibraryPath();
            if (path is null)
            {
                _loadError = $"native helper {LibraryName} was not found for this architecture (looked next to the app, in runtimes/{RuntimeIdentifier()}/native, and in build/native/{RuntimeIdentifier()})";
                error = _loadError;
                return false;
            }
            if (!NativeLibrary.TryLoad(path, typeof(MacAudioNative).Assembly, null, out _))
            {
                _loadError = $"native helper {path} could not be loaded";
                error = _loadError;
                return false;
            }
            try
            {
                _ = SarAudioProcessCount();
            }
            catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
            {
                _loadError = $"native helper {path} is missing required entry points: {ex.Message}";
                error = _loadError;
                return false;
            }
            _resolvedPath = path;
            _loaded = true;
            _loadError = null;
            error = null;
            return true;
        }
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!string.Equals(libraryName, LibraryName, StringComparison.Ordinal))
            return IntPtr.Zero;
        string? path = FindLibraryPath();
        if (path is null)
            return IntPtr.Zero;
        return NativeLibrary.TryLoad(path, out IntPtr handle) ? handle : IntPtr.Zero;
    }

    private static string RuntimeIdentifier()
    {
        string arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => "arm64",
            Architecture.X64 => "x64",
            _ => RuntimeInformation.ProcessArchitecture.ToString().ToLowerInvariant(),
        };
        return $"osx-{arch}";
    }

    internal static string? FindLibraryPath()
    {
        var candidates = new List<string>();
        string? overridePath = Environment.GetEnvironmentVariable("SAR_MACOS_AUDIO_LIBRARY");
        if (!string.IsNullOrWhiteSpace(overridePath))
            candidates.Add(overridePath);

        string rid = RuntimeIdentifier();
        string baseDir = AppContext.BaseDirectory;
        candidates.Add(Path.Combine(baseDir, "runtimes", rid, "native", LibraryName));
        candidates.Add(Path.Combine(baseDir, LibraryName));

        // Development and test runs: walk up to the repository root where build/native/<rid> lives.
        DirectoryInfo? dir = new(baseDir);
        for (int depth = 0; depth < 8 && dir is not null; depth++, dir = dir.Parent)
            candidates.Add(Path.Combine(dir.FullName, "build", "native", rid, LibraryName));

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return candidate;
        }
        return null;
    }

    // ---------------------------------------------------------------------------------------
    // Native structs (layout must match SarMacAudio.h)
    // ---------------------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeAudioProcessInfo
    {
        public int Pid;
        public int ParentPid;
        public uint AudioObjectId;
        public int IsRunningOutput;
        public int IsRunningInput;
        public int IsRunning;
        public fixed byte BundleId[256];
        public fixed byte Name[256];
        public fixed byte ExecutablePath[1024];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRunningAppInfo
    {
        public int Pid;
        public fixed byte BundleId[256];
        public fixed byte Name[256];
        public fixed byte BundlePath[1024];
    }

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeAudioDeviceInfo
    {
        public uint DeviceId;
        public int IsDefault;
        public int InputChannels;
        public double SampleRate;
        public fixed byte Uid[256];
        public fixed byte Name[256];
    }

    // ---------------------------------------------------------------------------------------
    // Raw imports
    // ---------------------------------------------------------------------------------------

    [DllImport(LibraryName, EntryPoint = "sar_audio_process_count", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarAudioProcessCount();

    [DllImport(LibraryName, EntryPoint = "sar_list_audio_processes", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarListAudioProcesses(IntPtr buffer, int maxCount);

    [DllImport(LibraryName, EntryPoint = "sar_running_app_count", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarRunningAppCount();

    [DllImport(LibraryName, EntryPoint = "sar_list_running_apps", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarListRunningApps(IntPtr buffer, int maxCount);

    [DllImport(LibraryName, EntryPoint = "sar_list_input_devices", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarListInputDevices(IntPtr buffer, int maxCount);

    [DllImport(LibraryName, EntryPoint = "sar_device_transport_type", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarDeviceTransportType(uint deviceId);

    [DllImport(LibraryName, EntryPoint = "sar_default_output_uid", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarDefaultOutputUid(IntPtr buffer, nuint bufferSize);

    [DllImport(LibraryName, EntryPoint = "sar_tap_supported", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarTapSupported();

    [DllImport(LibraryName, EntryPoint = "sar_audio_capture_preflight", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarAudioCapturePreflight();

    [DllImport(LibraryName, EntryPoint = "sar_microphone_authorization_status", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarMicrophoneAuthorizationStatus();

    [DllImport(LibraryName, EntryPoint = "sar_tap_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SarTapCreate(int mode, IntPtr objectIds, int objectIdCount, IntPtr errorBuffer, nuint errorBufferSize);

    [DllImport(LibraryName, EntryPoint = "sar_tap_start", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarTapStart(IntPtr session, IntPtr errorBuffer, nuint errorBufferSize);

    [DllImport(LibraryName, EntryPoint = "sar_tap_stop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SarTapStop(IntPtr session);

    [DllImport(LibraryName, EntryPoint = "sar_tap_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SarTapDestroy(IntPtr session);

    [DllImport(LibraryName, EntryPoint = "sar_tap_format", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarTapFormat(IntPtr session, out int sampleRate, out int channels);

    [DllImport(LibraryName, EntryPoint = "sar_tap_read", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarTapRead(IntPtr session, float* destination, int maxFrames, out ulong firstHostTime, out uint flags);

    [DllImport(LibraryName, EntryPoint = "sar_tap_dropped_frames", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SarTapDroppedFrames(IntPtr session);

    [DllImport(LibraryName, EntryPoint = "sar_now_host_time", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SarNowHostTime();

    [DllImport(LibraryName, EntryPoint = "sar_mach_time_info", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SarMachTimeInfo(out uint numer, out uint denom);

    [DllImport(LibraryName, EntryPoint = "sar_mic_create", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr SarMicCreate(uint deviceId, IntPtr errorBuffer, nuint errorBufferSize);

    [DllImport(LibraryName, EntryPoint = "sar_mic_start", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarMicStart(IntPtr session, IntPtr errorBuffer, nuint errorBufferSize);

    [DllImport(LibraryName, EntryPoint = "sar_mic_stop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SarMicStop(IntPtr session);

    [DllImport(LibraryName, EntryPoint = "sar_mic_destroy", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SarMicDestroy(IntPtr session);

    [DllImport(LibraryName, EntryPoint = "sar_mic_format", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarMicFormat(IntPtr session, out int sampleRate, out int channels);

    [DllImport(LibraryName, EntryPoint = "sar_mic_read", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarMicRead(IntPtr session, float* destination, int maxFrames, out ulong firstHostTime, out uint flags);

    [DllImport(LibraryName, EntryPoint = "sar_mic_dropped_frames", CallingConvention = CallingConvention.Cdecl)]
    private static extern ulong SarMicDroppedFrames(IntPtr session);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void NativeDeviceObserverCallback(IntPtr context);

    [DllImport(LibraryName, EntryPoint = "sar_device_observer_start", CallingConvention = CallingConvention.Cdecl)]
    private static extern int SarDeviceObserverStart(NativeDeviceObserverCallback callback, IntPtr context);

    [DllImport(LibraryName, EntryPoint = "sar_device_observer_stop", CallingConvention = CallingConvention.Cdecl)]
    private static extern void SarDeviceObserverStop();

    // ---------------------------------------------------------------------------------------
    // Managed-friendly wrappers
    // ---------------------------------------------------------------------------------------

    internal static bool TapSupported() => SarTapSupported() != 0;

    internal static MacCapturePermission AudioCapturePreflight() =>
        (MacCapturePermission)SarAudioCapturePreflight();

    internal static MacCapturePermission MicrophoneAuthorization() =>
        (MacCapturePermission)SarMicrophoneAuthorizationStatus();

    internal static ulong NowHostTime() => SarNowHostTime();

    internal static (uint Numer, uint Denom) GetMachTimebase()
    {
        SarMachTimeInfo(out uint numer, out uint denom);
        return (numer, denom);
    }

    internal static IReadOnlyList<RawAudioProcess> ListAudioProcesses()
    {
        int count = SarAudioProcessCount();
        if (count <= 0)
            return [];
        var native = new NativeAudioProcessInfo[count];
        int written;
        fixed (NativeAudioProcessInfo* pointer = native)
            written = SarListAudioProcesses((IntPtr)pointer, count);
        if (written < 0)
            throw new InvalidOperationException("Core Audio did not return its audio process list.");
        if (written > count)
            written = count;
        var result = new List<RawAudioProcess>(written);
        for (int i = 0; i < written; i++)
        {
            ref NativeAudioProcessInfo item = ref native[i];
            fixed (NativeAudioProcessInfo* p = &item)
            {
                result.Add(new RawAudioProcess(
                    item.Pid,
                    item.ParentPid,
                    item.AudioObjectId,
                    ReadCString(p->BundleId, 256),
                    ReadCString(p->Name, 256),
                    ReadCString(p->ExecutablePath, 1024),
                    item.IsRunningOutput != 0,
                    item.IsRunningInput != 0,
                    item.IsRunning != 0));
            }
        }
        return result;
    }

    internal static IReadOnlyList<RunningAppInfo> ListRunningApps()
    {
        int count = SarRunningAppCount();
        if (count <= 0)
            return [];
        var native = new NativeRunningAppInfo[count];
        int written;
        fixed (NativeRunningAppInfo* pointer = native)
            written = SarListRunningApps((IntPtr)pointer, count);
        if (written <= 0)
            return [];
        if (written > count)
            written = count;
        var result = new List<RunningAppInfo>(written);
        for (int i = 0; i < written; i++)
        {
            ref NativeRunningAppInfo item = ref native[i];
            fixed (NativeRunningAppInfo* p = &item)
            {
                result.Add(new RunningAppInfo(
                    item.Pid,
                    ReadCString(p->BundleId, 256),
                    ReadCString(p->Name, 256),
                    ReadCString(p->BundlePath, 1024)));
            }
        }
        return result;
    }

    internal static IReadOnlyList<InputDeviceInfo> ListInputDevices()
    {
        int capacity = 32;
        for (int attempt = 0; attempt < 4; attempt++)
        {
            var native = new NativeAudioDeviceInfo[capacity];
            int written;
            fixed (NativeAudioDeviceInfo* pointer = native)
                written = SarListInputDevices((IntPtr)pointer, capacity);
            if (written < 0)
                throw new InvalidOperationException("Core Audio did not return its input device list.");
            if (written > capacity)
            {
                capacity = written;
                continue;
            }
            var result = new List<InputDeviceInfo>(written);
            for (int i = 0; i < written; i++)
            {
                ref NativeAudioDeviceInfo item = ref native[i];
                fixed (NativeAudioDeviceInfo* p = &item)
                {
                    result.Add(new InputDeviceInfo(
                        item.DeviceId,
                        ReadCString(p->Uid, 256),
                        ReadCString(p->Name, 256),
                        item.IsDefault != 0,
                        item.InputChannels,
                        item.SampleRate,
                        DeviceTransportType(item.DeviceId)));
                }
            }
            return result;
        }
        return [];
    }

    private const int BuiltInTransportType = 0x626C746E; // 'bltn'
    private static volatile bool _transportTypeSupported = true;

    /// <summary>True for built-in audio, false for other transports, null when unknown or the export is missing.</summary>
    internal static bool? DeviceTransportType(uint deviceId)
    {
        if (deviceId == 0 || !_transportTypeSupported)
            return null;
        int transport;
        try
        {
            transport = SarDeviceTransportType(deviceId);
        }
        catch (EntryPointNotFoundException)
        {
            _transportTypeSupported = false;
            return null;
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException)
        {
            return null;
        }
        if (transport == 0)
            return null;
        return transport == BuiltInTransportType;
    }

    internal static string? DefaultOutputUid()
    {
        byte[] buffer = new byte[256];
        int status;
        fixed (byte* pointer = buffer)
            status = SarDefaultOutputUid((IntPtr)pointer, (nuint)buffer.Length);
        return status == 0 ? ReadCString(buffer) : null;
    }

    internal static IntPtr TapCreate(int mode, ReadOnlySpan<uint> objectIds, out string error)
    {
        byte[] errorBuffer = new byte[ErrorBufferSize];
        IntPtr session;
        fixed (byte* errorPointer = errorBuffer)
        fixed (uint* idsPointer = objectIds)
        {
            session = SarTapCreate(mode, (IntPtr)idsPointer, objectIds.Length, (IntPtr)errorPointer, (nuint)errorBuffer.Length);
        }
        error = ReadCString(errorBuffer);
        return session;
    }

    internal static bool TapStart(IntPtr session, out string error)
    {
        byte[] errorBuffer = new byte[ErrorBufferSize];
        int status;
        fixed (byte* errorPointer = errorBuffer)
            status = SarTapStart(session, (IntPtr)errorPointer, (nuint)errorBuffer.Length);
        error = ReadCString(errorBuffer);
        return status == 0;
    }

    internal static void TapStop(IntPtr session) => SarTapStop(session);

    internal static void TapDestroy(IntPtr session) => SarTapDestroy(session);

    internal static (int SampleRate, int Channels) TapFormat(IntPtr session)
    {
        SarTapFormat(session, out int rate, out int channels);
        return (rate, channels);
    }

    internal static int TapRead(IntPtr session, Span<float> destination, int maxFrames, out ulong firstHostTime, out uint flags)
    {
        fixed (float* pointer = destination)
            return SarTapRead(session, pointer, maxFrames, out firstHostTime, out flags);
    }

    internal static ulong TapDroppedFrames(IntPtr session) => SarTapDroppedFrames(session);

    internal static IntPtr MicCreate(uint deviceId, out string error)
    {
        byte[] errorBuffer = new byte[ErrorBufferSize];
        IntPtr session;
        fixed (byte* errorPointer = errorBuffer)
            session = SarMicCreate(deviceId, (IntPtr)errorPointer, (nuint)errorBuffer.Length);
        error = ReadCString(errorBuffer);
        return session;
    }

    internal static bool MicStart(IntPtr session, out string error)
    {
        byte[] errorBuffer = new byte[ErrorBufferSize];
        int status;
        fixed (byte* errorPointer = errorBuffer)
            status = SarMicStart(session, (IntPtr)errorPointer, (nuint)errorBuffer.Length);
        error = ReadCString(errorBuffer);
        return status == 0;
    }

    internal static void MicStop(IntPtr session) => SarMicStop(session);

    internal static bool StartDeviceObserver(NativeDeviceObserverCallback callback, IntPtr context) =>
        SarDeviceObserverStart(callback, context) == 0;

    internal static void StopDeviceObserver() => SarDeviceObserverStop();

    internal static void MicDestroy(IntPtr session) => SarMicDestroy(session);

    internal static (int SampleRate, int Channels) MicFormat(IntPtr session)
    {
        SarMicFormat(session, out int rate, out int channels);
        return (rate, channels);
    }

    internal static int MicRead(IntPtr session, Span<float> destination, int maxFrames, out ulong firstHostTime, out uint flags)
    {
        fixed (float* pointer = destination)
            return SarMicRead(session, pointer, maxFrames, out firstHostTime, out flags);
    }

    internal static ulong MicDroppedFrames(IntPtr session) => SarMicDroppedFrames(session);

    private static string ReadCString(byte[] buffer)
    {
        int length = Array.IndexOf(buffer, (byte)0);
        if (length < 0)
            length = buffer.Length;
        return Encoding.UTF8.GetString(buffer, 0, length);
    }

    private static string ReadCString(byte* pointer, int maxLength)
    {
        int length = 0;
        while (length < maxLength && pointer[length] != 0)
            length++;
        return length == 0 ? string.Empty : Encoding.UTF8.GetString(pointer, length);
    }
}
