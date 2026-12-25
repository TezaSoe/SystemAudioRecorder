using System.IO;
using TezaSoe.SystemAudioRecording.Core.Recording;
using Xunit;

namespace TezaSoe.SystemAudioRecording.Core.Tests;

public class DiskSpaceProviderTests
{
    [Fact]
    public void MissingFolder_ReturnsUnknown()
    {
        string missing = Path.Combine(Path.GetTempPath(), "missing-folder-" + Guid.NewGuid().ToString("N"));
        Assert.Equal(long.MaxValue, new DriveInfoDiskSpaceProvider().GetAvailableBytes(missing));
    }

    [Fact]
    public void FolderSubPathOnOtherMount_UsesThatMount()
    {
        if (!OperatingSystem.IsLinux() || !Directory.Exists("/dev/shm"))
            return;

        string sub = Path.Combine("/dev/shm", "disk-space-test-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(sub);
        try
        {
            long expected = new DriveInfo("/dev/shm").AvailableFreeSpace;
            long actual = new DriveInfoDiskSpaceProvider().GetAvailableBytes(sub);
            Assert.NotEqual(long.MaxValue, actual);
            Assert.InRange(actual, expected - 16L * 1024 * 1024, expected + 16L * 1024 * 1024);
        }
        finally
        {
            Directory.Delete(sub);
        }
    }
}
