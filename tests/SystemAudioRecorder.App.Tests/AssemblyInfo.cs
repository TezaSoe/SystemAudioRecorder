using Xunit;

// Real-time audio tests in different test assemblies must not run concurrently: plain
// `dotnet test` builds and runs test projects in parallel, which starves their timing windows.
[assembly: AssemblyFixture(typeof(TezaSoe.SystemAudioRecording.TestSupport.TestProcessLock))]
