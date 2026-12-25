using Microsoft.Win32.SafeHandles;

namespace SystemAudioRecording.Core.Audio;

public sealed record DiskFlushTarget(string Path, SafeFileHandle Handle, bool IsManifest = false);
