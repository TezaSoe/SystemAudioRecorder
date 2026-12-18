using Xunit;

// Real-audio and fake-audio integration tests share process-wide state (default PulseAudio sink
// and loaded modules), so they must not run concurrently.
[assembly: CollectionBehavior(DisableTestParallelization = true)]
