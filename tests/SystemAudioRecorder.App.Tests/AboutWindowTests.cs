using System.IO;
using System.Net;
using System.Reflection;
using System.Text;
using System.Xml.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SystemAudioRecorder.App.Services;
using SystemAudioRecorder.App.ViewModels;
using TezaSoe.SystemAudioRecording.Core;
using TezaSoe.SystemAudioRecording.Core.Models;
using TezaSoe.SystemAudioRecording.Core.Recording;
using TezaSoe.SystemAudioRecording.Core.Settings;
using Xunit;

namespace SystemAudioRecorder.App.Tests;

public class AboutWindowTests
{
    private sealed class StubUpdateCheckService : IUpdateCheckService
    {
        public int Calls { get; private set; }
        public UpdateCheckResult Result { get; set; } = new(UpdateCheckOutcome.UpToDate);
        public TaskCompletionSource<UpdateCheckResult>? Gate { get; set; }
        public CancellationToken LastToken { get; private set; }

        public async Task<UpdateCheckResult> CheckLatestAsync(CancellationToken cancellationToken)
        {
            Calls++;
            LastToken = cancellationToken;
            if (Gate is not null)
                return await Gate.Task.WaitAsync(cancellationToken);
            return Result;
        }
    }

    private sealed class FakeHttpHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> _handler;

        public FakeHttpHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> handler) => _handler = handler;

        public int Requests { get; private set; }
        public HttpRequestMessage? LastRequest { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests++;
            LastRequest = request;
            return _handler(request, cancellationToken);
        }
    }

    private static HttpResponseMessage Json(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static AppSettings Settings() => new()
    {
        ConsentAcknowledged = true,
        Format = RecordingFormat.Wav,
        OutputMode = OutputMode.Separate,
        MicrophoneEnabled = true,
        SpeakerCaptureMode = SpeakerCaptureMode.SystemAudio,
    };

    private static (MainWindow Window, MainWindowViewModel Vm, VmHarness Harness, AppWindowController Controller) OpenMainWindow(ITrayIndicator? tray = null)
    {
        var harness = new VmHarness(settings: new InMemorySettingsService(Settings()), tray: tray);
        var vm = new MainWindowViewModel(harness.Backend, harness.Settings, harness.Shell, harness.Probe, new AvaloniaUiDispatcher(), harness.Engine, tray);
        var window = new MainWindow(vm);
        var controller = new AppWindowController(window, vm);
        window.Show();
        Dispatcher.UIThread.RunJobs();
        return (window, vm, harness, controller);
    }

    private static List<string> VisibleTexts(Visual root) =>
        root.GetVisualDescendants().OfType<TextBlock>()
            .Where(t => t.IsEffectivelyVisible)
            .Select(t => t.Text ?? string.Empty)
            .ToList();

    [Fact]
    public void AppConstantsVersion_MatchesDirectoryBuildProps()
    {
        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Directory.Build.props")))
            dir = dir.Parent;
        Assert.NotNull(dir);
        XDocument props = XDocument.Load(Path.Combine(dir!.FullName, "Directory.Build.props"));
        string? version = props.Descendants("Version").SingleOrDefault()?.Value;
        Assert.Equal(AppConstants.Version, version);
    }

    [Theory]
    [InlineData("2026-12-24", "abc1234", "Built 2026-12-24 · commit abc1234")]
    [InlineData("2026-12-24", null, "Built 2026-12-24")]
    [InlineData(null, "abc1234", "Built commit abc1234")]
    [InlineData(null, null, null)]
    public void BuildText_OmitsMissingParts(string? date, string? commit, string? expected)
    {
        Assert.Equal(expected, BuildInfo.FormatBuildText(date, commit));
    }

    [Theory]
    [InlineData("fatal: not a git repository (or any of the parent directories): .git")]
    [InlineData("/bin/sh: git: not found")]
    [InlineData("git: not found")]
    [InlineData("abc123")]
    [InlineData("ABCDEF1234567")]
    [InlineData("fatal: detected dubious ownership in repository at '/x'")]
    public void BuildText_IgnoresNonHashCommitText(string text)
    {
        Assert.Null(BuildInfo.NormalizeCommit(text));
        Assert.Equal("Built 2026-12-24", BuildInfo.FormatBuildText("2026-12-24", text));
        Assert.Null(BuildInfo.FormatBuildText(null, text));
    }

    [Theory]
    [InlineData("abc1234")]
    [InlineData("0123456789abcdef0123456789abcdef01234567")]
    public void BuildText_KeepsHashCommit(string hash)
    {
        Assert.Equal(hash, BuildInfo.NormalizeCommit(hash));
        Assert.Equal($"Built 2026-12-24 · commit {hash}", BuildInfo.FormatBuildText("2026-12-24", hash));
        Assert.Equal($"Built commit {hash}", BuildInfo.FormatBuildText(null, hash));
    }

    private static Button RepositoryLinkButton(Window window) =>
        window.GetVisualDescendants().OfType<Button>()
            .Single(b => b.GetVisualDescendants().OfType<TextBlock>().Any(t => t.Text == AppConstants.RepositoryUrl));

    private static void AssertFitsWithoutScrolling(AboutWindow window)
    {
        ScrollViewer scroller = window.GetVisualDescendants().OfType<ScrollViewer>().Single();
        Assert.True(scroller.Extent.Height <= scroller.Viewport.Height + 0.5,
            $"content height {scroller.Extent.Height} exceeds viewport {scroller.Viewport.Height}");
        Assert.Equal(0, scroller.ScrollBarMaximum.Y);

        Button link = RepositoryLinkButton(window);
        Assert.True(link.IsEffectivelyVisible);
        Point? topLeft = link.TranslatePoint(new Point(0, 0), window);
        Point? bottomRight = link.TranslatePoint(new Point(link.Bounds.Width, link.Bounds.Height), window);
        Assert.NotNull(topLeft);
        Assert.NotNull(bottomRight);
        Assert.True(topLeft!.Value.Y >= -0.5, $"link top {topLeft.Value.Y} is above the window");
        Assert.True(bottomRight!.Value.Y <= window.ClientSize.Height + 0.5,
            $"link bottom {bottomRight.Value.Y} is below window height {window.ClientSize.Height}");
        Assert.True(bottomRight.Value.X <= window.ClientSize.Width + 0.5,
            $"link right {bottomRight.Value.X} is beyond window width {window.ClientSize.Width}");
    }

    [AvaloniaFact]
    public void AboutWindow_HasFixedSize_ShowsContent_AndClosesWithEscape()
    {
        var update = new StubUpdateCheckService();
        var shell = new RecordingShell();
        using var controller = new AboutWindowController(update, shell);
        AboutWindow window = controller.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            Assert.Equal(600, window.Width);
            Assert.Equal(SizeToContent.Height, window.SizeToContent);
            Assert.False(window.CanResize);
            AssertFitsWithoutScrolling(window);
            Assert.True(window.IsVisible);
            Assert.Null(window.Owner);

            List<string> texts = VisibleTexts(window);
            Assert.Contains(AppConstants.Name, texts);
            Assert.Contains($"Version {AppConstants.Version}", texts);
            Assert.Contains(texts, t => t.StartsWith("Built ", StringComparison.Ordinal));
            Assert.Contains(texts, t => t.StartsWith(".NET ", StringComparison.Ordinal) && t.Contains("Avalonia"));
            Assert.Contains("License: MIT", texts);
            Assert.Contains("Updates", texts);
            Assert.Contains("Check GitHub for a newer release.", texts);
            Assert.Contains("Check now", window.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()));
            Assert.Contains("Open release page", window.GetVisualDescendants().OfType<Button>().Select(b => b.Content?.ToString()));
            Assert.Contains(texts, t => t.Contains("Everything stays on this computer."));
            Assert.Contains(texts, t => t.Contains("never downloads or installs an update"));
            Assert.Contains(AppConstants.RepositoryUrl, texts);
            Assert.Equal(0, update.Calls);

            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            Dispatcher.UIThread.RunJobs();
            Assert.False(window.IsVisible);
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public void AboutWindow_ContentFitsWithoutScrolling_WithLongestStatus()
    {
        var update = new StubUpdateCheckService();
        var shell = new RecordingShell();
        using var controller = new AboutWindowController(update, shell);
        AboutWindow window = controller.Show();
        Dispatcher.UIThread.RunJobs();
        try
        {
            AssertFitsWithoutScrolling(window);
            var viewModel = Assert.IsType<AboutWindowViewModel>(window.DataContext);
            viewModel.UpdateStatus = "Could not check for updates. Check your connection and try again.";
            Dispatcher.UIThread.RunJobs();
            AssertFitsWithoutScrolling(window);
        }
        finally
        {
            if (window.IsVisible)
                window.Close();
        }
    }

    [AvaloniaFact]
    public void CheckNow_RunsOncePerClick_AndShowsEachResult()
    {
        var update = new StubUpdateCheckService();
        var shell = new RecordingShell();
        var vm = new AboutWindowViewModel(update, shell);
        Assert.Equal(0, update.Calls);
        Assert.False(vm.HasUpdateStatus);

        var cases = new (UpdateCheckResult Result, string Expected)[]
        {
            (new UpdateCheckResult(UpdateCheckOutcome.NewerVersionAvailable, "1.10.0"), "1.10.0"),
            (new UpdateCheckResult(UpdateCheckOutcome.UpToDate), "latest"),
            (new UpdateCheckResult(UpdateCheckOutcome.NoReleaseYet), "No release"),
            (new UpdateCheckResult(UpdateCheckOutcome.Failed), "Could not check"),
        };
        foreach ((UpdateCheckResult result, string expected) in cases)
        {
            update.Result = result;
            vm.CheckNowCommand.Execute(null);
            Wait.UntilAsync(() => !vm.IsCheckingUpdates).GetAwaiter().GetResult();
            Assert.Contains(expected, vm.UpdateStatus);
            Assert.True(vm.CheckNowCommand.CanExecute(null));
        }
        Assert.Equal(cases.Length, update.Calls);
    }

    [AvaloniaFact]
    public void CheckNow_NewerVersionStatusEndsWithFullStop()
    {
        var update = new StubUpdateCheckService
        {
            Result = new UpdateCheckResult(UpdateCheckOutcome.NewerVersionAvailable, "1.10.0"),
        };
        var vm = new AboutWindowViewModel(update, new RecordingShell());
        vm.CheckNowCommand.Execute(null);
        Wait.UntilAsync(() => !vm.IsCheckingUpdates).GetAwaiter().GetResult();
        Assert.Equal("Newer version available: 1.10.0.", vm.UpdateStatus);
    }

    [AvaloniaFact]
    public void CheckNow_DisablesWhileRunning_AndWindowCloseCancels()
    {
        var update = new StubUpdateCheckService { Gate = new TaskCompletionSource<UpdateCheckResult>() };
        var shell = new RecordingShell();
        using var controller = new AboutWindowController(update, shell);
        AboutWindow window = controller.Show();
        Dispatcher.UIThread.RunJobs();
        AboutWindowViewModel vm = (AboutWindowViewModel)window.DataContext!;

        vm.CheckNowCommand.Execute(null);
        Assert.True(vm.IsCheckingUpdates);
        Assert.False(vm.CheckNowCommand.CanExecute(null));
        Assert.Equal(1, update.Calls);

        window.Close();
        Dispatcher.UIThread.RunJobs();
        Assert.True(update.LastToken.IsCancellationRequested);
    }

    [Fact]
    public void GitHubUpdateCheck_NewerVersion_AcceptsLeadingV_AndComparesNumbers()
    {
        FakeHttpHandler handler = new((_, _) => Task.FromResult(Json(HttpStatusCode.OK, "{\"tag_name\":\"v1.10.0\"}")));
        using var service = new GitHubUpdateCheckService(handler);
        UpdateCheckResult result = service.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult();
        Assert.Equal(UpdateCheckOutcome.NewerVersionAvailable, result.Outcome);
        Assert.Equal("1.10.0", result.LatestVersion);
        Assert.Equal(1, handler.Requests);
        Assert.Equal(HttpMethod.Get, handler.LastRequest!.Method);
        Assert.Equal(AppConstants.LatestReleaseApiUrl, handler.LastRequest.RequestUri!.ToString());
        Assert.NotNull(handler.LastRequest.Headers.UserAgent);
        Assert.NotEmpty(handler.LastRequest.Headers.UserAgent);
        Assert.Null(handler.LastRequest.Headers.Authorization);
    }

    [Theory]
    [InlineData("1.0.0", UpdateCheckOutcome.UpToDate)]
    [InlineData("v1.0.0", UpdateCheckOutcome.UpToDate)]
    [InlineData("v0.9.0", UpdateCheckOutcome.UpToDate)]
    public void GitHubUpdateCheck_UpToDate(string tag, UpdateCheckOutcome expected)
    {
        FakeHttpHandler handler = new((_, _) => Task.FromResult(Json(HttpStatusCode.OK, $"{{\"tag_name\":\"{tag}\"}}")));
        using var service = new GitHubUpdateCheckService(handler);
        Assert.Equal(expected, service.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult().Outcome);
    }

    [Fact]
    public void GitHubUpdateCheck_404_MeansNoReleaseYet()
    {
        FakeHttpHandler handler = new((_, _) => Task.FromResult(Json(HttpStatusCode.NotFound, "{}")));
        using var service = new GitHubUpdateCheckService(handler);
        Assert.Equal(UpdateCheckOutcome.NoReleaseYet, service.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult().Outcome);
    }

    [Theory]
    [InlineData(HttpStatusCode.InternalServerError, "{}")]
    [InlineData(HttpStatusCode.Forbidden, "{}")]
    [InlineData(HttpStatusCode.OK, "not json")]
    [InlineData(HttpStatusCode.OK, "{\"tag_name\":\"not-a-version\"}")]
    [InlineData(HttpStatusCode.OK, "{}")]
    public void GitHubUpdateCheck_Failures(HttpStatusCode status, string body)
    {
        FakeHttpHandler handler = new((_, _) => Task.FromResult(Json(status, body)));
        using var service = new GitHubUpdateCheckService(handler);
        Assert.Equal(UpdateCheckOutcome.Failed, service.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult().Outcome);
    }

    [Fact]
    public void GitHubUpdateCheck_Offline_AndTimeout_AreFailed()
    {
        FakeHttpHandler offline = new((_, _) => Task.FromException<HttpResponseMessage>(new HttpRequestException("offline")));
        using (var service = new GitHubUpdateCheckService(offline))
            Assert.Equal(UpdateCheckOutcome.Failed, service.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult().Outcome);

        FakeHttpHandler timeout = new(async (_, cancellationToken) =>
        {
            await Task.Delay(Timeout.Infinite, cancellationToken);
            return Json(HttpStatusCode.OK, "{\"tag_name\":\"v9.0.0\"}");
        });
        using (var service = new GitHubUpdateCheckService(timeout, TimeSpan.FromMilliseconds(50)))
            Assert.Equal(UpdateCheckOutcome.Failed, service.CheckLatestAsync(CancellationToken.None).GetAwaiter().GetResult().Outcome);
    }

    [Fact]
    public void OpenPages_UseFixedAddresses()
    {
        var update = new StubUpdateCheckService();
        var shell = new RecordingShell();
        var vm = new AboutWindowViewModel(update, shell);
        vm.OpenReleasePageCommand.Execute(null);
        vm.OpenRepositoryCommand.Execute(null);
        Assert.Equal([AppConstants.ReleasesPageUrl, AppConstants.RepositoryUrl], shell.OpenedUrls);
    }

    [AvaloniaFact]
    public async Task About_OpensWindow_LeavesMainPageUnchanged_AndIsSingleInstance()
    {
        (MainWindow main, MainWindowViewModel vm, VmHarness harness, AppWindowController mainController) = OpenMainWindow(new FakeTrayIndicator());
        var update = new StubUpdateCheckService();
        using var aboutController = new AboutWindowController(update, harness.Shell);
        vm.ShowAboutRequested += () => aboutController.Show();
        AboutWindow? about = null;
        try
        {
            Assert.Equal(AppSection.Record, vm.SelectedSection);
            vm.ShowAbout();
            Dispatcher.UIThread.RunJobs();
            about = aboutController.Window;
            Assert.NotNull(about);
            Assert.True(about!.IsVisible);
            Assert.Equal(AppSection.Record, vm.SelectedSection);
            Assert.False(vm.IsSettingsPage);

            vm.ShowAbout();
            Dispatcher.UIThread.RunJobs();
            Assert.Same(about, aboutController.Window);
            Assert.Equal(0, update.Calls);
        }
        finally
        {
            aboutController.Close();
            mainController.Dispose();
            main.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task About_OpensWhileRecording_WithoutTouchingRecording()
    {
        (MainWindow main, MainWindowViewModel vm, VmHarness harness, AppWindowController mainController) = OpenMainWindow(new FakeTrayIndicator());
        using var aboutController = new AboutWindowController(new StubUpdateCheckService(), harness.Shell);
        vm.ShowAboutRequested += () => aboutController.Show();
        try
        {
            vm.SelectedSection = AppSection.Record;
            await vm.StartCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start");

            vm.ShowAbout();
            Dispatcher.UIThread.RunJobs();
            Assert.NotNull(aboutController.Window);
            Assert.True(aboutController.Window!.IsVisible);
            Assert.Equal(AppSection.Record, vm.SelectedSection);
            Assert.Equal(RecordingState.Recording, vm.State);

            aboutController.Window.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(aboutController.Window);
            Assert.Equal(RecordingState.Recording, vm.State);
            await vm.StopAsync();
        }
        finally
        {
            aboutController.Close();
            mainController.Dispose();
            main.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task About_WhenMainWindowHiddenAndRecording_ClosesWithoutQuittingOrShowingMain()
    {
        (MainWindow main, MainWindowViewModel vm, VmHarness harness, AppWindowController mainController) = OpenMainWindow(new FakeTrayIndicator());
        using var aboutController = new AboutWindowController(new StubUpdateCheckService(), harness.Shell);
        vm.ShowAboutRequested += () => aboutController.Show();
        aboutController.FollowMainWindow(mainController);
        int showRequests = 0;
        vm.ShowMainWindowRequested += () => showRequests++;
        try
        {
            await vm.StartCommand.ExecuteAsync(null);
            await Wait.UntilAsync(() => vm.State == RecordingState.Recording, what: "recording to start");
            main.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(main.IsVisible);
            Assert.False(vm.IsWindowVisible);

            vm.ShowAbout();
            Dispatcher.UIThread.RunJobs();
            AboutWindow about = aboutController.Window!;
            Assert.True(about.IsVisible);
            Assert.Equal(0, showRequests);

            about.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.Null(aboutController.Window);
            Assert.False(main.IsVisible);
            Assert.False(vm.IsWindowVisible);
            Assert.Equal(RecordingState.Recording, vm.State);
            await vm.StopAsync();
        }
        finally
        {
            aboutController.Close();
            mainController.Dispose();
            if (main.IsVisible)
                main.Close();
            await harness.DisposeAsync();
        }
    }

    [AvaloniaFact]
    public async Task About_MainWindowClosedWhileIdle_ClosesAboutAndEndsLifetime()
    {
        using var lifetime = new ClassicDesktopStyleApplicationLifetime();
        Type setup = typeof(ClassicDesktopStyleApplicationLifetime).GetInterfaces().Single(i => i.Name == "ISetupApplicationLifetime");
        setup.GetMethod("BeforeAppInit")!.Invoke(lifetime, null);
        setup.GetMethod("AfterAppInit")!.Invoke(lifetime, null);
        App.ConfigureDesktopLifetime(lifetime);
        Assert.Equal(ShutdownMode.OnMainWindowClose, lifetime.ShutdownMode);

        (MainWindow main, MainWindowViewModel vm, VmHarness harness, AppWindowController mainController) = OpenMainWindow(new FakeTrayIndicator());
        using var aboutController = new AboutWindowController(new StubUpdateCheckService(), harness.Shell);
        aboutController.FollowMainWindow(mainController);
        AboutWindow about = aboutController.Show();
        Dispatcher.UIThread.RunJobs();
        lifetime.MainWindow = main;
        bool exited = false;
        lifetime.Exit += (_, _) => exited = true;
        try
        {
            Assert.Contains(main, lifetime.Windows);
            Assert.Contains(about, lifetime.Windows);
            main.Close();
            Dispatcher.UIThread.RunJobs();
            Assert.False(main.IsVisible);
            Assert.False(about.IsVisible);
            Assert.True(exited);
        }
        finally
        {
            aboutController.Dispose();
            mainController.Dispose();
            if (main.IsVisible)
                main.Close();
            await harness.DisposeAsync();
        }
    }
}
