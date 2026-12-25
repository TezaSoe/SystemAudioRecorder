using Xunit;

// Real-audio and fake-audio integration tests share process-wide state (default PulseAudio sink
// and loaded modules), so they must not run concurrently.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

// Real-time audio tests in different test assemblies must not run concurrently either: plain
// `dotnet test` builds and runs test projects in parallel, which starves their timing windows.
[assembly: AssemblyFixture(typeof(TezaSoe.SystemAudioRecording.TestSupport.TestProcessLock))]
