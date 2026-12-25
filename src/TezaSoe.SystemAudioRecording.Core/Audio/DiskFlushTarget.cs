using Microsoft.Win32.SafeHandles;

namespace TezaSoe.SystemAudioRecording.Core.Audio;

public sealed record DiskFlushTarget(string Path, SafeFileHandle Handle);
