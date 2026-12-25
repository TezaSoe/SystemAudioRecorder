using Xunit;

// Real-time audio tests in this assembly must not run concurrently: the other test classes
// starve their timing windows on slow CI runners, so run them one at a time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

// Real-time audio tests in different test assemblies must not run concurrently: plain
// `dotnet test` builds and runs test projects in parallel, which starves their timing windows.
[assembly: AssemblyFixture(typeof(TezaSoe.SystemAudioRecording.TestSupport.TestProcessLock))]
