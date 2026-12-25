using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;

namespace TezaSoe.SystemAudioRecording.Core.Conversion;

/// <summary>P/Invoke surface for libmp3lame. The LGPL library is loaded as a replaceable dynamic library.</summary>
public static unsafe class LameNative
{
    private const string LibraryName = "libmp3lame";
    private static readonly object Sync = new();

    [ModuleInitializer]
    internal static void InitializeResolver()
    {
        NativeLibrary.SetDllImportResolver(typeof(LameNative).Assembly, Resolve);
    }

    private static IntPtr Resolve(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (libraryName != LibraryName)
            return IntPtr.Zero;

        string[] candidates = OperatingSystem.IsWindows()
            ? ["libmp3lame.dll", "mp3lame.dll"]
            : OperatingSystem.IsMacOS()
                ? ["libmp3lame.dylib", "libmp3lame.0.dylib"]
                : ["libmp3lame.so.0", "libmp3lame.so"];

        var paths = new List<string>();
        string? configured = Environment.GetEnvironmentVariable("LAME_LIBRARY_PATH");
        if (!string.IsNullOrWhiteSpace(configured))
            paths.Add(configured);

        string rid = RuntimeInformation.RuntimeIdentifier;
        string baseDirectory = AppContext.BaseDirectory;
        foreach (string candidate in candidates)
        {
            paths.Add(Path.Combine(baseDirectory, "runtimes", rid, "native", candidate));
            paths.Add(Path.Combine(baseDirectory, candidate));
        }

        foreach (string path in paths)
        {
            if (File.Exists(path) && NativeLibrary.TryLoad(path, out IntPtr handle))
                return handle;
        }

        foreach (string candidate in candidates)
        {
            if (NativeLibrary.TryLoad(candidate, assembly, searchPath, out IntPtr handle))
                return handle;
        }

        return IntPtr.Zero;
    }

    public static string GetVersion()
    {
        IntPtr pointer = lame_get_version();
        return pointer == IntPtr.Zero ? "unknown" : Marshal.PtrToStringAnsi(pointer) ?? "unknown";
    }

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "get_lame_version")]
    private static extern IntPtr lame_get_version();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_init")]
    public static extern IntPtr lame_init();

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_set_in_samplerate")]
    public static extern int lame_set_in_samplerate(IntPtr gfp, int value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_set_out_samplerate")]
    public static extern int lame_set_out_samplerate(IntPtr gfp, int value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_set_num_channels")]
    public static extern int lame_set_num_channels(IntPtr gfp, int value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_set_brate")]
    public static extern int lame_set_brate(IntPtr gfp, int value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_set_mode")]
    public static extern int lame_set_mode(IntPtr gfp, int value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_set_quality")]
    public static extern int lame_set_quality(IntPtr gfp, int value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_set_VBR")]
    public static extern int lame_set_VBR(IntPtr gfp, int value);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_init_params")]
    public static extern int lame_init_params(IntPtr gfp);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_encode_buffer_interleaved_ieee_float")]
    public static extern int lame_encode_buffer_interleaved_ieee_float(IntPtr gfp, float* pcm, int numSamplesPerChannel, byte* mp3Buffer, int mp3BufferSize);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_encode_flush")]
    public static extern int lame_encode_flush(IntPtr gfp, byte* mp3Buffer, int mp3BufferSize);

    [DllImport(LibraryName, CallingConvention = CallingConvention.Cdecl, EntryPoint = "lame_close")]
    public static extern int lame_close(IntPtr gfp);
}

public sealed unsafe class LameMp3Encoder : IAudioEncoder
{
    private IntPtr _handle;
    private readonly FileStream _stream;
    private bool _finished;
    private bool _disposed;

    public LameMp3Encoder(string tempPath, int bitrateKbps)
    {
        if (bitrateKbps is < 64 or > 320)
            throw new ArgumentOutOfRangeException(nameof(bitrateKbps));
        TempPath = Path.GetFullPath(tempPath);
        Directory.CreateDirectory(Path.GetDirectoryName(TempPath)!);

        IntPtr handle;
        try
        {
            handle = LameNative.lame_init();
        }
        catch (Exception ex) when (ex is DllNotFoundException or BadImageFormatException or EntryPointNotFoundException)
        {
            throw new InvalidOperationException("The bundled MP3 encoder (libmp3lame) could not be loaded for this platform.", ex);
        }

        if (handle == IntPtr.Zero)
            throw new InvalidOperationException("libmp3lame failed to initialize.");

        _handle = handle;
        try
        {
            LameNative.lame_set_in_samplerate(handle, AppConstants.SampleRate);
            LameNative.lame_set_out_samplerate(handle, AppConstants.SampleRate);
            LameNative.lame_set_num_channels(handle, AppConstants.Channels);
            LameNative.lame_set_brate(handle, bitrateKbps);
            LameNative.lame_set_mode(handle, 1); // joint stereo
            LameNative.lame_set_quality(handle, 2);
            LameNative.lame_set_VBR(handle, 0); // constant bitrate
            int result = LameNative.lame_init_params(handle);
            if (result < 0)
                throw new InvalidOperationException($"libmp3lame rejected its parameters ({result}).");
            _stream = new FileStream(TempPath, FileMode.CreateNew, FileAccess.Write, FileShare.Read, 64 * 1024, FileOptions.SequentialScan);
        }
        catch
        {
            LameNative.lame_close(handle);
            _handle = IntPtr.Zero;
            throw;
        }
    }

    public string TempPath { get; }

    public void WriteFrames(ReadOnlySpan<float> interleavedStereo, int frameCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished)
            throw new InvalidOperationException("The MP3 encoder has already been finalized.");
        if (frameCount <= 0)
            return;
        if (interleavedStereo.Length < frameCount * 2)
            throw new ArgumentException("Not enough stereo samples.", nameof(interleavedStereo));

        float[] input = new float[frameCount * 2];
        interleavedStereo[..(frameCount * 2)].CopyTo(input);
        byte[] output = new byte[frameCount * 5 / 4 + 7200];
        int bytes;
        fixed (float* inputPointer = input)
        fixed (byte* outputPointer = output)
        {
            bytes = LameNative.lame_encode_buffer_interleaved_ieee_float(_handle, inputPointer, frameCount, outputPointer, output.Length);
        }

        if (bytes < 0)
            throw new InvalidOperationException($"MP3 encoding failed with code {bytes}.");
        if (bytes > 0)
            _stream.Write(output, 0, bytes);
    }

    public Task FinishAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_finished)
            return Task.CompletedTask;

        byte[] output = new byte[7200];
        int bytes;
        fixed (byte* outputPointer = output)
            bytes = LameNative.lame_encode_flush(_handle, outputPointer, output.Length);
        if (bytes < 0)
            throw new InvalidOperationException($"MP3 finalization failed with code {bytes}.");
        if (bytes > 0)
            _stream.Write(output, 0, bytes);
        _stream.Flush(flushToDisk: true);
        _finished = true;
        return Task.CompletedTask;
    }

    public ValueTask DisposeAsync()
    {
        if (_disposed)
            return ValueTask.CompletedTask;
        _disposed = true;
        if (_handle != IntPtr.Zero)
        {
            LameNative.lame_close(_handle);
            _handle = IntPtr.Zero;
        }

        _stream.Dispose();
        return ValueTask.CompletedTask;
    }
}
