using Launcher.App.ViewModels;
using Launcher.Core.Models;
using Launcher.Core.Services;

namespace Launcher.App.Tests;

public sealed partial class MainViewModelStartupTests
{
    [Fact]
    public async Task SwitchWithPersistenceFailure_DoesNotMixConfirmedServerWithOldProfile()
    {
        LauncherSettings initial = SavedSettings();
        initial.SelectedProfileId = "default";
        RecordingSettingsStore store = new(initial);
        SwitchingServer server = new();
        LauncherOperationCoordinator operations = new(new UnusedPackSyncService(), new UnusedGameLaunchService(), new NoOpProfileOperationLock());
        MainViewModel vm = new(server, store, new StubMemoryProvider(), operations,
            new LauncherUpdateCoordinator(new StubUpdateService(), operations), new StubProfileFileManager(),
            new StubRemovalConfirmation(), new StubLogger());
        await vm.InitializeAsync();
        await vm.AutoConnectAsync();
        Assert.Equal("default", vm.SelectedProfile?.Id);

        vm.OpenSettingsCommand.Execute(null);
        vm.ServerUrl = SwitchingServer.NewServer.AbsoluteUri;
        store.FailWrites = true;
        await vm.AutoConnectAsync();
        Assert.Equal(LauncherScreen.Settings, vm.Screen);
        Assert.Contains("Не удалось сохранить", vm.ErrorText);
        Assert.Equal("default", store.Saved.SelectedProfileId);
        Assert.Equal(BootstrapUri.AbsoluteUri, store.Saved.ServerUrl);

        store.FailWrites = false;
        vm.Nickname = "AfterFailedSwitch";
        Assert.True(await vm.FlushSettingsAsync());
        Assert.Equal("AfterFailedSwitch", store.Saved.Nickname);
        Assert.Equal(BootstrapUri.AbsoluteUri, store.Saved.ServerUrl);
        Assert.Equal("default", store.Saved.SelectedProfileId);

        vm.ServerUrl = SwitchingServer.NewServer.AbsoluteUri;
        await vm.AutoConnectAsync();
        Assert.Equal(LauncherScreen.Main, vm.Screen);
        Assert.Equal(SwitchingServer.NewServer.AbsoluteUri, store.Saved.ServerUrl);
        Assert.Equal("new-profile", store.Saved.SelectedProfileId);
    }

    private sealed class SwitchingServer : ILauncherServerClient
    {
        public static readonly Uri NewServer = new("https://new.example/bootstrap.json");

        public Task<BootstrapConfiguration> GetBootstrapAsync(Uri bootstrapUri, CancellationToken cancellationToken) =>
            Task.FromResult(bootstrapUri == NewServer
                ? new BootstrapConfiguration(1, "New", NewServer, new Uri(NewServer, "profiles.json"), "new-profile")
                : Bootstrap());

        public Task<IReadOnlyList<GameProfile>> GetProfilesAsync(BootstrapConfiguration bootstrap, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<GameProfile>>(bootstrap.BootstrapUri == NewServer ? [Profile() with { Id = "new-profile" }] : [Profile()]);
    }
}
