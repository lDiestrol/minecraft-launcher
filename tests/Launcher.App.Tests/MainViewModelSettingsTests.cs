using System.IO;
using System.Windows.Threading;
using Launcher.App.ViewModels;
using Launcher.Core.Models;
using Launcher.Core.Services;
using Launcher.Infrastructure.Logging;
using Launcher.Infrastructure.Persistence;

namespace Launcher.App.Tests;

public sealed partial class MainViewModelStartupTests
{
    [Fact]
    public async Task OfflineSettings_DoneAndRestartUseSelectedUnicodeGameDataRoot()
    {
        string root = Path.Combine(Path.GetTempPath(), "SettingsRegression", Guid.NewGuid().ToString("N"), "Миры с пробелами");
        try
        {
            JsonSettingsStore store = new(new LauncherDataPaths(root), new NullAppLogger());
            StubServerClient server = new();
            MainViewModel vm = CreateViewModel(new(), server, settingsStore: store);
            await vm.InitializeAsync();
            vm.OpenSettingsCommand.Execute(null);
            vm.Nickname = "TestPlayer061";
            vm.RamMb = 2048;
            vm.ServerUrl = "https://unconfirmed.example/bootstrap.json";

            await vm.FinishSettingsAsync();

            Assert.Equal(LauncherScreen.Onboarding, vm.Screen);
            Assert.True(File.Exists(Path.Combine(root, "settings.json")));
            MainViewModel restarted = CreateViewModel(new(), server, settingsStore: store);
            await restarted.InitializeAsync();
            Assert.Equal("TestPlayer061", restarted.Nickname);
            Assert.Equal(2048, restarted.RamMb);
            Assert.Equal(string.Empty, restarted.ServerUrl);
            Assert.Equal(0, server.BootstrapCalls);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task OfflineEdits_PreserveConfirmedServerAndProfile_WithoutNetwork()
    {
        LauncherSettings saved = SavedSettings();
        saved.SelectedProfileId = "retained-profile";
        RecordingSettingsStore store = new(saved);
        MainViewModel vm = CreateViewModel(saved, new(), settingsStore: store);
        await vm.InitializeAsync();
        vm.ServerUrl = "https://unconfirmed.example/bootstrap.json";
        vm.Nickname = "LocalPlayer";
        vm.RamMb = 2048;

        Assert.True(await vm.FlushSettingsAsync());

        Assert.Equal(BootstrapUri.AbsoluteUri, store.Saved.ServerUrl);
        Assert.Equal("retained-profile", store.Saved.SelectedProfileId);
        Assert.Equal("LocalPlayer", store.Saved.Nickname);
        Assert.Equal(2048, store.Saved.RamMb);
    }

    [Fact]
    public async Task RapidEdits_SerializeWrites_AndFlushWaitsForLatestChange()
    {
        RecordingSettingsStore store = new(new()) { BlockNextWrite = true };
        MainViewModel vm = CreateViewModel(new(), new(), settingsStore: store);
        await vm.InitializeAsync();
        vm.Nickname = "first";
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        for (int i = 0; i < 100; i++)
        {
            vm.Nickname = $"Player{i}";
            vm.RamMb = i % 2 == 0 ? 2048 : 3072;
        }

        Task<bool> flush = vm.FlushSettingsAsync();
        Assert.False(flush.IsCompleted);
        vm.Nickname = "LastAfterFlush";
        store.Release.TrySetResult();
        Assert.True(await flush.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal("LastAfterFlush", store.Saved.Nickname);
        Assert.Equal(3072, store.Saved.RamMb);
        Assert.Equal(1, store.MaxConcurrentWrites);
    }

    [Fact]
    public async Task DoneCommand_DoesNotLeaveSettingsUntilWriteCompletes()
    {
        RecordingSettingsStore store = new(new()) { BlockNextWrite = true };
        MainViewModel vm = CreateViewModel(new(), new(), settingsStore: store);
        await vm.InitializeAsync();
        vm.OpenSettingsCommand.Execute(null);
        vm.Nickname = "Pending";
        vm.CancelSettingsCommand.Execute(null);
        Assert.Equal(LauncherScreen.Settings, vm.Screen);
        Assert.False(vm.CancelSettingsCommand.CanExecute(null));
        store.Release.TrySetResult();
        Assert.True(await vm.FlushSettingsAsync());
        // FinishSettingsAsync is also the actual command delegate; explicit await
        // makes screen completion deterministic in this test's non-UI context.
        await vm.FinishSettingsAsync();
        Assert.Equal(LauncherScreen.Onboarding, vm.Screen);
    }

    [Fact]
    public async Task SaveFailure_BlocksDone_ShowsError_AndCanRetry()
    {
        RecordingSettingsStore store = new(SavedSettings()) { FailWrites = true };
        MainViewModel vm = CreateViewModel(new(), new(), settingsStore: store);
        await vm.InitializeAsync();
        vm.OpenSettingsCommand.Execute(null);
        vm.Nickname = "Unsaved";
        await vm.FinishSettingsAsync();
        Assert.Equal(LauncherScreen.Settings, vm.Screen);
        Assert.Contains("Не удалось сохранить", vm.ErrorText);
        Assert.Equal("Player", store.Saved.Nickname);

        store.FailWrites = false;
        await vm.FinishSettingsAsync();
        Assert.Equal(LauncherScreen.Onboarding, vm.Screen);
        Assert.Equal("Unsaved", store.Saved.Nickname);
    }

    [Fact]
    public async Task FailedConnection_DoesNotPersistDraftServer()
    {
        RecordingSettingsStore store = new(SavedSettings());
        StubServerClient server = new()
        {
            BootstrapTask = Task.FromException<BootstrapConfiguration>(new ServerConnectionException("Unavailable", "fixture")),
        };
        MainViewModel vm = CreateViewModel(new(), server, settingsStore: store);
        await vm.InitializeAsync();
        vm.ServerUrl = "https://unconfirmed.example/bootstrap.json";
        await vm.AutoConnectAsync();
        vm.Nickname = "LocalEdit";
        Assert.True(await vm.FlushSettingsAsync());
        Assert.Equal(BootstrapUri.AbsoluteUri, store.Saved.ServerUrl);
    }

    [Fact]
    public async Task SuccessfulConnection_AndConcurrentLocalEditsShareSaveQueue()
    {
        RecordingSettingsStore store = new(SavedSettings()) { BlockNextWrite = true };
        StubServerClient server = new() { BootstrapResult = Bootstrap(), ProfilesResult = [Profile()] };
        MainViewModel vm = CreateViewModel(new(), server, settingsStore: store);
        await vm.InitializeAsync();
        vm.ServerUrl = BootstrapUri.AbsoluteUri;
        Task connect = vm.AutoConnectAsync();
        await store.Started.Task.WaitAsync(TimeSpan.FromSeconds(10));
        vm.Nickname = "EditedDuringConnect";
        vm.RamMb = 2048;
        store.Release.TrySetResult();
        await connect;
        Assert.True(await vm.FlushSettingsAsync());
        Assert.Equal(BootstrapUri.AbsoluteUri, store.Saved.ServerUrl);
        Assert.Equal(Profile().Id, store.Saved.SelectedProfileId);
        Assert.Equal("EditedDuringConnect", store.Saved.Nickname);
        Assert.Equal(1, store.MaxConcurrentWrites);
    }

    [Fact]
    public async Task Initialization_DoesNotOverwriteLoadedSettings()
    {
        RecordingSettingsStore store = new(SavedSettings());
        MainViewModel vm = CreateViewModel(new(), new(), settingsStore: store);
        await vm.InitializeAsync();
        Assert.Equal(0, store.Writes);
        Assert.Equal("Player", vm.Nickname);
    }

    [Fact]
    public async Task DiskAndLoggerFailure_DoNotFaultSaveQueue_AndRetryClearsError()
    {
        RecordingSettingsStore store = new(new()) { FailWrites = true };
        MainViewModel vm = CreateViewModel(new(), new(), logger: new FailingLogger(), settingsStore: store);
        await vm.InitializeAsync();
        vm.Nickname = "RetryPlayer";
        Assert.False(await vm.FlushSettingsAsync());
        Assert.NotNull(vm.ErrorText);
        store.FailWrites = false;
        Assert.True(await vm.FlushSettingsAsync());
        Assert.Null(vm.ErrorText);
        Assert.Equal("RetryPlayer", store.Saved.Nickname);
    }

    internal static async Task AssertWindowSaveLifecycleAsync()
    {
        RecordingSettingsStore store = new(new()) { BlockNextWrite = true };
        MainViewModel vm = CreateViewModel(new(), new(), settingsStore: store);
        await vm.InitializeAsync();
        MainWindow window = new() { DataContext = vm };
        TaskCompletionSource closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        window.Closed += (_, _) => closed.TrySetResult();
        vm.Nickname = "ClosePlayer";
        window.Close();
        Assert.False(closed.Task.IsCompleted);
        Assert.False(window.IsEnabled);
        store.Release.TrySetResult();
        await closed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("ClosePlayer", store.Saved.Nickname);

        RecordingSettingsStore failing = new(new()) { FailWrites = true };
        MainViewModel failedVm = CreateViewModel(new(), new(), settingsStore: failing);
        await failedVm.InitializeAsync();
        MainWindow failedWindow = new() { DataContext = failedVm };
        TaskCompletionSource failedClosed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        failedWindow.Closed += (_, _) => failedClosed.TrySetResult();
        failedWindow.Close();
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        Assert.False(failedClosed.Task.IsCompleted);
        Assert.True(failedWindow.IsEnabled);
        Assert.Contains("Не удалось сохранить", failedVm.ErrorText);
        failing.FailWrites = false;
        failedWindow.Close();
        await failedClosed.Task.WaitAsync(TimeSpan.FromSeconds(10));
    }

    private sealed class RecordingSettingsStore(LauncherSettings initial) : ISettingsStore
    {
        private int _activeWrites;
        public LauncherSettings Saved { get; private set; } = initial;
        public bool BlockNextWrite { get; set; }
        public bool FailWrites { get; set; }
        public int Writes { get; private set; }
        public int MaxConcurrentWrites { get; private set; }
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<LauncherSettings> LoadAsync(CancellationToken cancellationToken = default) => Task.FromResult(Saved);
        public async Task SaveAsync(LauncherSettings settings, CancellationToken cancellationToken = default)
        {
            Writes++;
            MaxConcurrentWrites = Math.Max(MaxConcurrentWrites, Interlocked.Increment(ref _activeWrites));
            try
            {
                if (BlockNextWrite)
                {
                    BlockNextWrite = false;
                    Started.TrySetResult();
                    await Release.Task.WaitAsync(cancellationToken);
                }

                if (FailWrites)
                {
                    throw new IOException("Synthetic disk failure");
                }

                Saved = settings;
            }
            finally
            {
                Interlocked.Decrement(ref _activeWrites);
            }
        }
    }

    private sealed class FailingLogger : IAppLogger
    {
        public void Info(string message) { }
        public void Error(string message, Exception? exception = null) => throw new IOException("Log disk unavailable");
    }
}
