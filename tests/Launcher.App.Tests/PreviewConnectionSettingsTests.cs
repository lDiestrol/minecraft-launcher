using System.IO;
using Launcher.App.ViewModels;
using Launcher.Core.Models;
using Launcher.Core.Services;
using Launcher.Infrastructure.Logging;
using Launcher.Infrastructure.Persistence;

namespace Launcher.App.Tests;

public sealed partial class MainViewModelStartupTests
{
    [Fact]
    public async Task ConnectWithDeniedWrite_LeavesExistingJsonAndSupportsRetry()
    {
        string gameData = Path.Combine(Path.GetTempPath(), "PreviewConnectSettings", Guid.NewGuid().ToString("N"));
        try
        {
            JsonSettingsStore store = new(new LauncherDataPaths(gameData), new NullAppLogger());
            LauncherSettings initial = SavedSettings();
            initial.SelectedProfileId = "previous-profile";
            await store.SaveAsync(initial);
            string path = Path.Combine(gameData, "settings.json");
            byte[] baseline = await File.ReadAllBytesAsync(path);
            StubServerClient server = new() { BootstrapResult = Bootstrap(), ProfilesResult = [Profile()] };
            MainViewModel vm = CreateViewModel(initial, server, settingsStore: store);
            await vm.InitializeAsync();
            using (FileStream pinned = new(path, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                await vm.AutoConnectAsync();
                Assert.Equal(LauncherScreen.Onboarding, vm.Screen);
                Assert.Empty(vm.Profiles);
                Assert.False(vm.IsBusy);
                Assert.Contains("Не удалось сохранить", vm.ErrorText);
                Assert.Equal(baseline, await File.ReadAllBytesAsync(path));
            }

            vm.Nickname = "RetryPlayer";
            vm.RamMb = 2048;
            await vm.AutoConnectAsync();
            Assert.True(await vm.FlushSettingsAsync());
            Assert.Equal(LauncherScreen.Main, vm.Screen);
            Assert.Null(vm.ErrorText);
            Assert.Equal(2, server.BootstrapCalls);
            LauncherSettings persisted = await store.LoadAsync();
            Assert.Equal(BootstrapUri.AbsoluteUri, persisted.ServerUrl);
            Assert.Equal(Profile().Id, persisted.SelectedProfileId);
            Assert.Equal("RetryPlayer", persisted.Nickname);
            Assert.Equal(2048, persisted.RamMb);
        }
        finally
        {
            if (Directory.Exists(gameData))
            {
                Directory.Delete(gameData, recursive: true);
            }
        }
    }

    [Fact]
    public async Task ConnectSaveFailure_ThenLocalSaveDoesNotPromoteUnconfirmedUrl()
    {
        LauncherSettings initial = SavedSettings();
        initial.SelectedProfileId = "previous-profile";
        RecordingSettingsStore store = new(initial) { FailWrites = true };
        StubServerClient server = new()
        {
            BootstrapTask = Task.FromException<BootstrapConfiguration>(new ServerConnectionException("Unavailable", "fixture")),
        };
        MainViewModel vm = CreateViewModel(initial, server, settingsStore: store);
        await vm.InitializeAsync();
        vm.ServerUrl = "https://unconfirmed.example/bootstrap.json";
        await vm.AutoConnectAsync();
        vm.Nickname = "OfflinePlayer";
        Assert.False(await vm.FlushSettingsAsync());

        store.FailWrites = false;
        Assert.True(await vm.FlushSettingsAsync());
        Assert.Equal(initial.ServerUrl, store.Saved.ServerUrl);
        Assert.Equal(initial.SelectedProfileId, store.Saved.SelectedProfileId);
        Assert.Equal("OfflinePlayer", store.Saved.Nickname);
    }
}
