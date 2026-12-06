using System.IO.Compression;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Launcher.Core.Models;
using Launcher.Core.Services;
using Launcher.Infrastructure.Installation;
using Launcher.Infrastructure.Logging;
using Launcher.Infrastructure.Persistence;
using Launcher.Infrastructure.Updates;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

namespace Launcher.Core.Tests;

public sealed class UpdatePathSafetyTests
{
    [Theory]
    [InlineData("Install")]
    [InlineData("Игры с пробелами")]
    public async Task RealSdk_CheckDownload_UsesApp_AndUnsafeCustomApplyIsBlocked(string name)
    {
        using Fixture f = new(name);
        f.Source.BeforeWrite = () =>
        {
            Assert.Throws<IOException>(() => Directory.Move(f.Packages, f.Packages + "-swap"));
            Assert.Equal(StorageRootError.Busy, Assert.Throws<StorageRootException>(() => f.Resolver.ConfigureNewRoot(f.Game)).Error);
        };
        f.Process.BeforeStart = () => Assert.Throws<IOException>(() => Directory.Move(f.App, f.App + "-swap"));
        VelopackLauncherUpdateService service = f.Service();
        Assert.True(service.IsInstalled);
        Assert.Equal(0, f.FactoryCalls); // IsInstalled must not initialize a default SDK locator.
        LauncherUpdateInfo update = (await service.CheckForUpdatesAsync(CancellationToken.None))!;
        await service.DownloadUpdateAsync(update, null, CancellationToken.None);
        LauncherUpdateException apply = Assert.Throws<LauncherUpdateException>(() => service.ApplyUpdateAndRestart(update));
        Assert.Equal(LauncherUpdateError.UnsafeInstallation, apply.Error);
        Assert.Contains("не поддерживается", apply.UserMessage);

        Assert.Equal(1, f.FactoryCalls);
        Assert.Equal(1, f.Source.CheckCalls);
        Assert.Equal(1, f.Source.DownloadCalls);
        Assert.Equal(Path.Combine(f.Packages, f.Source.Asset.FileName + ".partial"), f.Source.DownloadPath);
        Assert.Equal(f.App, f.Locator!.RootAppDir);
        Assert.Equal(f.Packages, f.Locator.PackagesDir);
        Assert.Equal(Path.Combine(f.Packages, "VelopackTemp"), f.Locator.AppTempDir);
        Assert.Null(f.Process.StartedExe);
        Assert.Null(f.Process.ExitCode);
        Assert.Equal("world-sentinel", File.ReadAllText(Path.Combine(f.Game, "level.dat")));
        Assert.False(Directory.Exists(Path.Combine(f.Local, WindowsInstallationBackend.PackId)));
        Assert.False(Directory.Exists(Path.Combine(f.Local, "velopack")));
        Assert.Empty(Directory.GetFiles(f.Root, "update-probe-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("missing-locator")]
    [InlineData("corrupt-locator")]
    [InlineData("contradictory-locator")]
    [InlineData("missing-receipt")]
    [InlineData("contradictory-completion")]
    [InlineData("foreign-app")]
    [InlineData("prefix-app")]
    [InlineData("traversal")]
    [InlineData("missing-registration")]
    [InlineData("foreign-registration")]
    [InlineData("wrong-pack")]
    [InlineData("pending")]
    [InlineData("portable")]
    [InlineData("missing-volume")]
    public async Task InvalidIdentity_BlocksEverySdkBoundary_WithoutWrites(string failure)
    {
        using Fixture f = new();
        switch (failure)
        {
            case "missing-locator": File.Delete(f.Resolver.ConfigurationFile); break;
            case "corrupt-locator": File.WriteAllText(f.Resolver.ConfigurationFile, "{"); break;
            case "contradictory-locator":
                File.WriteAllText(f.Resolver.ConfigurationFile,
                    JsonSerializer.Serialize(new { schemaVersion = 1, gameDataRoot = Path.Combine(f.Root, "foreign-data") })); break;
            case "missing-receipt": File.Delete(InstallationIntentStore.PathFor(Path.Combine(f.Control, "installation-record"))); break;
            case "contradictory-completion": f.WriteRecord("installation-completion", f.Record with { Token = Guid.NewGuid().ToString("N") }); break;
            case "foreign-app": f.CopyForeignApp(Path.Combine(f.Root, "foreign")); break;
            case "prefix-app": f.CopyForeignApp(f.App + "-other"); break;
            case "traversal": f.Process.Path = Path.Combine(f.App, "current", "..", "current", WindowsInstallationBackend.MainExe); break;
            case "missing-registration": f.Registration = null; break;
            case "foreign-registration": f.Values["InstallLocation"] = f.App + "-other"; break;
            case "wrong-pack": File.WriteAllText(f.Manifest, f.ManifestXml("foreign.product")); break;
            case "pending": InstallationIntentStore.Write(f.Control, f.Record); break;
            case "portable": File.WriteAllText(Path.Combine(f.App, ".portable"), ""); break;
            case "missing-volume": f.Process.Path = @"D:\R01-nonexistent\App\current\MinecraftLauncher.exe"; break;
        }
        Dictionary<string, string> before = f.Snapshot();
        VelopackLauncherUpdateService service = f.Service();
        Assert.False(service.IsInstalled);
        Assert.Equal(failure == "portable", service.IsPortable);
        int startupCalls = 0;
        Assert.False(UpdateInstallation.TryRunStartup([], f.Installation(), _ => startupCalls++));
        Assert.Equal(0, startupCalls);
        Assert.Equal(LauncherUpdateError.UnsafeInstallation, (await Assert.ThrowsAsync<LauncherUpdateException>(() =>
            service.CheckForUpdatesAsync(CancellationToken.None))).Error);
        Assert.Equal(LauncherUpdateError.UnsafeInstallation, (await Assert.ThrowsAsync<LauncherUpdateException>(() =>
            service.DownloadUpdateAsync(new("0.6.1"), null, CancellationToken.None))).Error);
        Assert.Equal(LauncherUpdateError.UnsafeInstallation, Assert.Throws<LauncherUpdateException>(() =>
            service.ApplyUpdateAndRestart(new("0.6.1"))).Error);
        Assert.Equal(0, f.FactoryCalls);
        Assert.Equal(0, f.Source.CheckCalls);
        Assert.Equal(0, f.Source.DownloadCalls);
        Assert.Null(f.Process.StartedExe);
        Assert.Equal(before, f.Snapshot());
    }

    [Theory]
    [InlineData("locator")]
    [InlineData("completion")]
    [InlineData("registration")]
    [InlineData("manifest")]
    public async Task MutationAfterCheck_BlocksRealDownloadAndApply(string mutation)
    {
        using Fixture f = new();
        VelopackLauncherUpdateService service = f.Service();
        LauncherUpdateInfo update = (await service.CheckForUpdatesAsync(CancellationToken.None))!;
        await service.DownloadUpdateAsync(update, null, CancellationToken.None);
        switch (mutation)
        {
            case "locator": File.Delete(f.Resolver.ConfigurationFile); break;
            case "completion": f.WriteRecord("installation-completion", f.Record with { OwnerId = 12345 }); break;
            case "registration": f.Values["InstallLocation"] = f.App + "-other"; break;
            case "manifest": File.WriteAllText(f.Manifest, f.ManifestXml().Replace("<version>0.6.0", "<version>0.5.0")); break;
        }
        Dictionary<string, string> before = f.Snapshot();
        await Assert.ThrowsAsync<LauncherUpdateException>(() => service.DownloadUpdateAsync(update, null, CancellationToken.None));
        Assert.Throws<LauncherUpdateException>(() => service.ApplyUpdateAndRestart(update));
        Assert.Equal(1, f.Source.DownloadCalls);
        Assert.Null(f.Process.StartedExe);
        Assert.Equal(before, f.Snapshot());
    }

    [Theory]
    [InlineData("current")]
    [InlineData("packages")]
    [InlineData("VelopackTemp")]
    public Task Junction_NeverReachesSdk(string leaf) => ReparseObject_NeverReachesSdk(leaf);

    [FileSymlinkTheory]
    [InlineData("Update.exe")]
    [InlineData("sq.version")]
    public Task FileSymlink_NeverReachesSdk(string leaf) => ReparseObject_NeverReachesSdk(leaf);

    private static async Task ReparseObject_NeverReachesSdk(string leaf)
    {
        using Fixture f = new();
        string target = Path.Combine(f.Root, "outside");
        Directory.CreateDirectory(target);
        string link = leaf switch
        {
            "current" => Path.GetDirectoryName(f.Manifest)!,
            "packages" => f.Packages,
            "VelopackTemp" => Path.Combine(f.Packages, leaf),
            "sq.version" => f.Manifest,
            _ => Path.Combine(f.App, leaf),
        };
        bool directory = leaf is "current" or "packages" or "VelopackTemp";
        if (directory)
        {
            if (Directory.Exists(link)) Directory.Move(link, target + "-original");
            using Process junction = Process.Start(new ProcessStartInfo("cmd.exe")
            {
                Arguments = $"/d /c mklink /J \"{link}\" \"{target}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            })!;
            junction.WaitForExit();
            Assert.Equal(0, junction.ExitCode);
        }
        else
        {
            File.Move(link, Path.Combine(target, leaf));
            File.CreateSymbolicLink(link, Path.Combine(target, leaf));
        }
        try
        {
            await Assert.ThrowsAsync<LauncherUpdateException>(() => f.Service().CheckForUpdatesAsync(CancellationToken.None));
            Assert.Equal(0, f.FactoryCalls);
            Assert.DoesNotContain(Directory.GetFiles(target), path => Path.GetFileName(path).StartsWith("update-probe-"));
        }
        finally
        {
            if (directory) Directory.Delete(link); else File.Delete(link);
        }
    }

    [Fact]
    public void DirectorySwap_IsDeniedDuringSdkCall_AndHandlesAreReleased()
    {
        using Fixture f = new();
        using (f.Installation().Acquire(out _))
            Assert.Throws<IOException>(() => Directory.Move(f.Packages, f.Packages + "-old"));
        Directory.Move(f.Packages, f.Packages + "-old");
        Directory.Move(f.Packages + "-old", f.Packages);
        using FileStream writable = new(f.Manifest, FileMode.Open, FileAccess.Write, FileShare.None);
    }

    [Fact]
    public async Task ExistingSdkTempSubdirectory_DoesNotDisableValidCheck()
    {
        using Fixture f = new();
        string temporary = Path.Combine(f.Packages, "VelopackTemp", "tmp_fixture");
        Directory.CreateDirectory(temporary);
        string retained = Path.Combine(temporary, "retained.tmp");
        File.WriteAllText(retained, "existing SDK temporary bytes");
        Assert.NotNull(await f.Service().CheckForUpdatesAsync(CancellationToken.None));
        Assert.Equal("existing SDK temporary bytes", File.ReadAllText(retained));
    }

    [Theory]
    [InlineData("Update.exe")]
    [InlineData("sq.version")]
    [InlineData("cached-full.nupkg")]
    public async Task HardlinkAlias_IsRejectedBeforeSdk(string leaf)
    {
        using Fixture f = new();
        string file = leaf == "sq.version" ? f.Manifest : leaf.EndsWith(".nupkg", StringComparison.Ordinal)
            ? Path.Combine(f.Packages, leaf) : Path.Combine(f.App, leaf);
        if (!File.Exists(file)) File.WriteAllText(file, "fixture");
        Assert.True(CreateHardLink(Path.Combine(f.Root, "alias"), file, IntPtr.Zero));
        Dictionary<string, string> before = f.Snapshot();
        await Assert.ThrowsAsync<LauncherUpdateException>(() => f.Service().CheckForUpdatesAsync(CancellationToken.None));
        Assert.Equal(0, f.FactoryCalls);
        Assert.Equal(before, f.Snapshot());
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateHardLinkW", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CreateHardLink(string link, string existing, IntPtr security);

    [Fact]
    public async Task ReadOnlyApp_BlocksBeforeSdk_WithoutFallback()
    {
        if (!OperatingSystem.IsWindows()) return;
        using Fixture f = new();
        DirectoryInfo app = new(f.App);
        DirectorySecurity original = app.GetAccessControl();
        DirectorySecurity restricted = app.GetAccessControl();
        restricted.AddAccessRule(new FileSystemAccessRule(WindowsIdentity.GetCurrent().User!,
            FileSystemRights.CreateFiles, AccessControlType.Deny));
        app.SetAccessControl(restricted);
        try
        {
            await Assert.ThrowsAsync<LauncherUpdateException>(() => f.Service().CheckForUpdatesAsync(CancellationToken.None));
            Assert.Equal(0, f.FactoryCalls);
            Assert.False(Directory.Exists(Path.Combine(f.Local, WindowsInstallationBackend.PackId)));
        }
        finally { app.SetAccessControl(original); }
        Directory.Move(f.App, f.App + "-released");
        Directory.Move(f.App + "-released", f.App);
    }

    [Fact]
    public async Task Legacy060_DefaultApp_UsesExplicitLocatorWithoutAdoptionOrDataMigration()
    {
        using Fixture f = new(legacy: true);
        Directory.Delete(f.Control, recursive: true); // v0.6.0 predates the Control directory.
        Dictionary<string, string> before = f.Snapshot();
        Assert.True(UpdateInstallation.TryRunStartup([], f.Installation(), locator =>
        {
            Assert.Equal(f.App, locator.RootAppDir);
            Assert.Equal(f.Packages, locator.PackagesDir);
        }));
        VelopackLauncherUpdateService service = f.Service();
        LauncherUpdateInfo update = (await service.CheckForUpdatesAsync(CancellationToken.None))!;
        Assert.Equal("0.6.1", update.Version);
        await service.DownloadUpdateAsync(update, null, CancellationToken.None);
        f.Process.BeforeStart = () => Assert.Throws<IOException>(() => Directory.Move(f.App, f.App + "-swap"));
        service.ApplyUpdateAndRestart(update);
        Assert.Equal(Path.Combine(f.App, "Update.exe"), f.Process.StartedExe);
        Assert.Equal(f.App, f.Process.WorkingDirectory);
        Assert.Contains("--rootDir", f.Process.Arguments);
        Assert.Contains("--packageDir", f.Process.Arguments);
        Assert.Contains(f.App, f.Process.Arguments);
        Assert.Contains(f.Packages, f.Process.Arguments);
        Assert.Equal(0, f.Process.ExitCode); // Intercepted IProcessImpl.Exit; test host never exits.
        Assert.False(File.Exists(f.Resolver.ConfigurationFile));
        Assert.False(Directory.Exists(Path.Combine(f.Control, "installation-record")));
        Assert.All(before, entry => Assert.Equal(entry.Value, f.Snapshot()[entry.Key]));
    }

    [Theory]
    [InlineData("../outside.nupkg")]
    [InlineData("..\\outside.nupkg")]
    [InlineData("C:\\outside.nupkg")]
    [InlineData("file:stream.nupkg")]
    [InlineData("CON.nupkg")]
    [InlineData("LPT1.nupkg")]
    public async Task UnsafeFeedFilename_IsRejectedBeforeDownload(string filename)
    {
        using Fixture f = new();
        f.Source.Asset.FileName = filename;
        await Assert.ThrowsAsync<LauncherUpdateException>(() => f.Service().CheckForUpdatesAsync(CancellationToken.None));
        Assert.Equal(0, f.Source.DownloadCalls);
        Assert.Null(f.Process.StartedExe);
    }

    [Fact]
    public async Task SdkFactoryFailure_ReleasesLeaseAndPinnedDirectories()
    {
        using Fixture f = new();
        VelopackLauncherUpdateService service = new(f.Installation(), _ => throw new IOException("factory failure"), NullAppLogger.Instance);
        await Assert.ThrowsAsync<LauncherUpdateException>(() => service.CheckForUpdatesAsync(CancellationToken.None));
        using FileStream exclusive = new(Path.Combine(f.Control, "storage-root.lock"), FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        Directory.Move(f.Packages, f.Packages + "-released");
    }

    [Fact]
    public async Task NativeDeltaCandidate_CustomApp_IsRejectedBeforeSdkDownloadOrPatch()
    {
        using Fixture f = new();
        VelopackLauncherUpdateService service = new(f.Installation(),
            locator => new DeltaCandidateManager(f.Source, locator), NullAppLogger.Instance);
        LauncherUpdateInfo update = (await service.CheckForUpdatesAsync(CancellationToken.None))!;
        Dictionary<string, string> before = f.Snapshot();
        LauncherUpdateException exception = await Assert.ThrowsAsync<LauncherUpdateException>(() =>
            service.DownloadUpdateAsync(update, null, CancellationToken.None));
        Assert.Contains("Native Velopack fallback", exception.Message);
        Assert.Equal(1, f.Source.CheckCalls);
        Assert.Equal(0, f.Source.DownloadCalls);
        Assert.Null(f.Process.StartedExe);
        Assert.Equal(before, f.Snapshot());
    }

    public static IEnumerable<object[]> CorruptRecordCases()
    {
        foreach (string record in new[] { "intent", "receipt", "completion" })
            foreach (string damage in new[] { "empty", "oversize", "null", "malformed", "schema", "contract", "token", "unknown-field" })
                yield return [record, damage];
    }

    [Theory]
    [MemberData(nameof(CorruptRecordCases))]
    public async Task CorruptRecords_FailClosedAtEveryBoundary_WithoutWrites(string record, string damage)
    {
        using Fixture f = new();
        string control = record switch
        {
            "receipt" => Path.Combine(f.Control, "installation-record"),
            "completion" => Path.Combine(f.Control, "installation-completion"),
            _ => f.Control,
        };
        string valid = JsonSerializer.Serialize(f.Record, new JsonSerializerOptions(JsonSerializerDefaults.Web));
        string corrupt = damage switch
        {
            "empty" => "",
            "oversize" => new string(' ', 16385),
            "null" => "null",
            "malformed" => "{",
            "schema" => valid.Replace("\"schemaVersion\":1", "\"schemaVersion\":999"),
            "contract" => valid.Replace("\"jobContractVersion\":1", "\"jobContractVersion\":999"),
            "token" => valid.Replace(f.Record.Token, "not-a-token"),
            _ => valid[..^1] + ",\"unsupported\":true}",
        };
        File.WriteAllText(InstallationIntentStore.PathFor(control), corrupt);
        Exception raw = Assert.ThrowsAny<Exception>(() => InstallationIntentStore.Read(control));
        if (damage is "malformed" or "unknown-field") Assert.IsType<JsonException>(raw);
        else Assert.IsType<InvalidDataException>(raw);
        Dictionary<string, string> before = f.Snapshot();
        string[] paths = Directory.GetFileSystemEntries(f.Root, "*", SearchOption.AllDirectories).Order().ToArray();
        VelopackLauncherUpdateService service = f.Service();
        Assert.False(service.IsInstalled);
        int callbacks = 0;
        Assert.False(UpdateInstallation.TryRunStartup([], f.Installation(), _ => callbacks++));
        Assert.False(UpdateInstallation.TryRunStartup(["--veloapp-install", "0.6.0"], f.Installation(), _ => callbacks++));
        LauncherUpdateException acquire = Assert.Throws<LauncherUpdateException>(() => f.Installation().Acquire(out _));
        Assert.Equal(LauncherUpdateError.UnsafeInstallation, acquire.Error);
        Assert.IsType(raw.GetType(), acquire.InnerException);
        Assert.Equal(LauncherUpdateError.UnsafeInstallation, (await Assert.ThrowsAsync<LauncherUpdateException>(() =>
            service.CheckForUpdatesAsync(CancellationToken.None))).Error);
        Assert.Equal(LauncherUpdateError.UnsafeInstallation, (await Assert.ThrowsAsync<LauncherUpdateException>(() =>
            service.DownloadUpdateAsync(new("0.6.1"), null, CancellationToken.None))).Error);
        Assert.Equal(LauncherUpdateError.UnsafeInstallation, Assert.Throws<LauncherUpdateException>(() =>
            service.ApplyUpdateAndRestart(new("0.6.1"))).Error);
        Assert.Equal(0, callbacks);
        Assert.Equal(0, f.FactoryCalls);
        Assert.Equal(0, f.Source.CheckCalls);
        Assert.Equal(0, f.Source.DownloadCalls);
        Assert.Null(f.Process.StartedExe);
        AssertStartupResourcesReleased(f);
        Assert.Equal(before, f.Snapshot());
        Assert.Equal(paths, Directory.GetFileSystemEntries(f.Root, "*", SearchOption.AllDirectories).Order().ToArray());
    }

    [Theory]
    [InlineData("invalid-data")]
    [InlineData("io")]
    [InlineData("invalid-operation")]
    public void StartupCallbackErrors_AreNotMisclassified_AndReleaseResources(string failure)
    {
        using Fixture f = new();
        Exception injected = failure switch
        {
            "invalid-data" => new InvalidDataException("SDK callback invalid data"),
            "io" => new IOException("SDK callback IO error"),
            _ => new InvalidOperationException("SDK callback failure"),
        };
        Dictionary<string, string> before = f.Snapshot();
        int calls = 0;
        Exception actual = Assert.ThrowsAny<Exception>(() => UpdateInstallation.TryRunStartup([], f.Installation(), _ =>
        {
            calls++;
            Assert.Throws<IOException>(() => Directory.Move(f.Packages, f.Packages + "-pinned"));
            Assert.Throws<IOException>(() => new FileStream(Path.Combine(f.Control, "storage-root.lock"),
                FileMode.Open, FileAccess.ReadWrite, FileShare.None));
            throw injected;
        }));
        Assert.Same(injected, actual);
        Assert.Equal(1, calls);
        AssertStartupResourcesReleased(f);
        Assert.Equal(before, f.Snapshot());
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("foreign-job")]
    [InlineData("missing-pending")]
    [InlineData("contradictory-pending")]
    [InlineData("ordinary-pending")]
    [InlineData("callback-error")]
    public async Task InstallHook_UsesRealOwnerJob_WithoutEarlyRegistrationOrCompletion(string scenario)
    {
        using Fixture f = new();
        using Process owner = Process.GetCurrentProcess();
        f.Record = f.Record with { OwnerId = owner.Id, OwnerStartTicks = owner.StartTime.ToUniversalTime().Ticks };
        f.WriteRecord("installation-record", f.Record);
        File.Delete(InstallationIntentStore.PathFor(Path.Combine(f.Control, "installation-completion")));
        if (scenario != "missing-pending")
            InstallationIntentStore.Write(f.Control, scenario == "contradictory-pending"
                ? f.Record with { OwnerId = f.Record.OwnerId + 1 } : f.Record);
        Dictionary<string, string> before = f.Snapshot();
        using IDisposable lease = f.Resolver.AcquireInstallationLease();
        string marker = Path.Combine(f.Root, "hook-result.json");
        using WindowsInstallationJob expected = new(f.Record.Token);
        using WindowsInstallationJob foreign = new(Guid.NewGuid().ToString("N"));
        string host = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
            (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator)
                .Select(directory => Path.Combine(directory, "dotnet.exe")).First(File.Exists);
        ProcessStartInfo start = new(Path.GetFullPath(host))
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = f.Root,
        };
        foreach (string argument in new[] { Path.Combine(AppContext.BaseDirectory, "Launcher.Guardian.TestHost.dll"),
                     "update-install-hook", f.Local, f.Process.Path, marker, scenario, f.Record.Token })
            start.ArgumentList.Add(argument);
        using WindowsInstallationProcess child = (scenario == "foreign-job" ? foreign : expected).Start(start);
        using CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
        await child.WaitForExitAsync(deadline.Token);
        Assert.Equal(0, child.ExitCode);
        using JsonDocument result = JsonDocument.Parse(File.ReadAllText(marker));
        JsonElement value = result.RootElement;
        Assert.Equal(scenario != "foreign-job", value.GetProperty("InExpectedJob").GetBoolean());
        bool callback = scenario is "owner" or "callback-error";
        Assert.Equal(callback ? 1 : 0, value.GetProperty("CallbackCalls").GetInt32());
        Assert.Equal(scenario == "owner", value.GetProperty("Allowed").GetBoolean());
        Assert.False(value.GetProperty("CompletionPresent").GetBoolean());
        Assert.Equal(0, value.GetProperty("RegistrationReads").GetInt32());
        Assert.Equal(0, value.GetProperty("NativeStartAttempts").GetInt32());
        Assert.True(value.GetProperty("HandlesReleased").GetBoolean());
        if (callback) Assert.True(value.GetProperty("OwnerLeaseProtected").GetBoolean());
        if (scenario == "owner") Assert.Equal(0, value.GetProperty("SdkExitCode").GetInt32());
        if (scenario == "callback-error") Assert.Equal(nameof(InvalidDataException), value.GetProperty("ErrorType").GetString());
        else Assert.Equal(JsonValueKind.Null, value.GetProperty("ErrorType").ValueKind);
        Assert.Throws<IOException>(() => new FileStream(Path.Combine(f.Control, "storage-root.lock"),
            FileMode.Open, FileAccess.ReadWrite, FileShare.None)); // The parent's exclusive lease is still held.
        lease.Dispose();
        Assert.Equal(before, f.Snapshot().Where(pair => pair.Key != "hook-result.json").ToDictionary());
    }

    private static void AssertStartupResourcesReleased(Fixture f)
    {
        foreach (string file in new[] { Path.Combine(f.Control, "storage-root.lock"), f.Manifest,
                     Path.Combine(f.App, "Update.exe"), f.Process.Path })
        {
            using FileStream exclusive = new(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
        }
        Directory.Move(f.Packages, f.Packages + "-released");
        Directory.Move(f.Packages + "-released", f.Packages);
    }

    private sealed class DeltaCandidateManager(Source source, IVelopackLocator locator) : UpdateManager(source, locator: locator)
    {
        protected override UpdateInfo CreateDeltaUpdateStrategy(VelopackAsset[] feed, VelopackAsset? local, VelopackAsset target) =>
            new(target, false, target, [new VelopackAsset
            {
                PackageId = WindowsInstallationBackend.PackId,
                Version = target.Version,
                Type = VelopackAssetType.Delta,
                FileName = "lDiestrol.MinecraftLauncher-0.6.1-delta.nupkg",
                Size = 1,
            }]);
    }

    private sealed class Fixture : IDisposable
    {
        internal string Root { get; } = Path.Combine(AppContext.BaseDirectory, "artifacts", "r01", Guid.NewGuid().ToString("N"));
        internal string Local, App, Packages, Game, Manifest, Control;
        internal StorageRootResolver Resolver;
        internal InstallationIntent Record;
        internal Dictionary<string, object?> Values = new(StringComparer.OrdinalIgnoreCase);
        internal InstallationRegistration? Registration;
        internal FakeProcess Process;
        internal Source Source = new();
        internal IVelopackLocator? Locator;
        internal int FactoryCalls;

        internal Fixture(string name = "Install", bool legacy = false)
        {
            Local = Path.Combine(Root, "local");
            App = legacy ? Path.Combine(Local, WindowsInstallationBackend.PackId) : Path.Combine(Root, name, "App");
            Packages = Path.Combine(App, "packages");
            Game = Path.Combine(Root, "GameData");
            Manifest = Path.Combine(App, "current", "sq.version");
            Directory.CreateDirectory(Path.GetDirectoryName(Manifest)!);
            Directory.CreateDirectory(Packages);
            Directory.CreateDirectory(Game);
            Directory.CreateDirectory(Local);
            File.WriteAllText(Manifest, ManifestXml());
            File.WriteAllText(Path.Combine(App, "Update.exe"), "harmless-updater-placeholder-never-executed");
            File.WriteAllText(Path.Combine(App, "current", WindowsInstallationBackend.MainExe), "harmless-placeholder");
            File.WriteAllText(Path.Combine(Game, "level.dat"), "world-sentinel");
            Resolver = new(Local, App);
            Control = Resolver.ControlDirectory;
            Directory.CreateDirectory(Control);
            File.WriteAllText(Path.Combine(Control, "storage-root.lock"), "");
            Record = new(1, 1, Environment.ProcessId, DateTime.UtcNow.Ticks, Guid.NewGuid().ToString("N"), App, Game, new string('A', 64));
            if (!legacy)
            {
                File.WriteAllText(Resolver.ConfigurationFile, JsonSerializer.Serialize(new { schemaVersion = 1, gameDataRoot = Game }));
                WriteRecord("installation-record", Record);
                WriteRecord("installation-completion", Record);
            }
            Values["InstallLocation"] = App;
            Values["DisplayIcon"] = Path.Combine(App, "current", WindowsInstallationBackend.MainExe);
            Values["DisplayVersion"] = "0.6.0";
            Values["DisplayName"] = "Minecraft Launcher";
            Values["Publisher"] = "lDiestrol";
            Values["UninstallString"] = $"\"{Path.Combine(App, "Update.exe")}\" --uninstall";
            Values["QuietUninstallString"] = $"\"{Path.Combine(App, "Update.exe")}\" --uninstall --silent";
            Values["InstallDate"] = "20261025";
            Values["EstimatedSize"] = 1;
            Values["NoModify"] = Values["NoRepair"] = 1;
            Values["Language"] = 0x0409;
            Registration = new(WindowsInstallationBackend.PackId, Values);
            Process = new(Path.Combine(App, "current", WindowsInstallationBackend.MainExe));
        }

        internal string ManifestXml(string id = WindowsInstallationBackend.PackId) =>
            $"<package><metadata><id>{id}</id><version>0.6.0</version><title>Minecraft Launcher</title><authors>lDiestrol</authors><channel>stable</channel><mainExe>MinecraftLauncher.exe</mainExe><machineArchitecture>x64</machineArchitecture></metadata></package>";

        internal void WriteRecord(string name, InstallationIntent record)
        {
            string path = Path.Combine(Control, name);
            Directory.CreateDirectory(path);
            InstallationIntentStore.Write(path, record);
        }

        internal UpdateInstallation Installation() => new(Local, Process, () => Registration);
        internal void CopyForeignApp(string app)
        {
            Directory.CreateDirectory(Path.Combine(app, "current"));
            Directory.CreateDirectory(Path.Combine(app, "packages"));
            File.Copy(Path.Combine(App, "Update.exe"), Path.Combine(app, "Update.exe"));
            File.Copy(Manifest, Path.Combine(app, "current", "sq.version"));
            string exe = Path.Combine(app, "current", WindowsInstallationBackend.MainExe);
            File.Copy(Process.Path, exe);
            Process.Path = exe;
        }
        internal VelopackLauncherUpdateService Service() => new(Installation(), locator =>
        {
            FactoryCalls++;
            Locator = locator;
            return new UpdateManager(Source, locator: locator); // Real SDK, not an UpdateManager mock.
        }, NullAppLogger.Instance);

        internal Dictionary<string, string> Snapshot() => Directory.GetFiles(Root, "*", SearchOption.AllDirectories)
            .ToDictionary(path => Path.GetRelativePath(Root, path), path => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));

        public void Dispose() => Directory.Delete(Root, recursive: true); // Only this fresh fixture, never a user installation.
    }

    private sealed class FakeProcess(string path) : IProcessImpl
    {
        internal string Path = path;
        internal string? StartedExe, WorkingDirectory;
        internal string[] Arguments = [];
        internal int? ExitCode;
        internal Action? BeforeStart;
        public string GetCurrentProcessPath() => Path;
        public uint GetCurrentProcessId() => (uint)Environment.ProcessId;
        public void StartProcess(string exePath, IEnumerable<string> args, string workDir, bool showWindow)
        {
            BeforeStart?.Invoke();
            Assert.Null(StartedExe);
            StartedExe = exePath;
            Arguments = args.ToArray();
            WorkingDirectory = workDir;
        }
        public void Exit(int exitCode) => ExitCode = exitCode;
    }

    private sealed class Source : IUpdateSource
    {
        internal int CheckCalls, DownloadCalls;
        internal string? DownloadPath;
        internal Action? BeforeWrite;
        internal byte[] Bytes;
        internal VelopackAsset Asset;

        internal Source()
        {
            using MemoryStream bytes = new();
            using (ZipArchive zip = new(bytes, ZipArchiveMode.Create, leaveOpen: true))
            {
                using StreamWriter writer = new(zip.CreateEntry("lDiestrol.MinecraftLauncher.nuspec").Open(), Encoding.UTF8);
                writer.Write("<package><metadata><id>lDiestrol.MinecraftLauncher</id><version>0.6.1</version><authors>lDiestrol</authors><description>fixture</description></metadata></package>");
            }
            Bytes = bytes.ToArray();
            Asset = new()
            {
                PackageId = WindowsInstallationBackend.PackId,
                Version = SemanticVersion.Parse("0.6.1"),
                Type = VelopackAssetType.Full,
                FileName = "lDiestrol.MinecraftLauncher-0.6.1-full.nupkg",
                SHA256 = Convert.ToHexString(SHA256.HashData(Bytes)),
                Size = Bytes.Length,
            };
        }

        public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string channel,
            Guid? stagingId = null, VelopackAsset? latestLocalRelease = null)
        {
            CheckCalls++;
            Assert.Equal(WindowsInstallationBackend.PackId, appId);
            Assert.Equal("stable", channel);
            return Task.FromResult(new VelopackAssetFeed { Assets = [Asset] });
        }

        public Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset releaseEntry, string localFile,
            Action<int> progress, CancellationToken cancelToken = default)
        {
            DownloadCalls++;
            DownloadPath = localFile;
            BeforeWrite?.Invoke();
            return File.WriteAllBytesAsync(localFile, Bytes, cancelToken);
        }
    }

    public sealed class FileSymlinkTheoryAttribute : TheoryAttribute
    {
        public FileSymlinkTheoryAttribute()
        {
            if (!OperatingSystem.IsWindows()) return;
            using WindowsIdentity token = WindowsIdentity.GetCurrent();
            bool administrator = new WindowsPrincipal(token).IsInRole(WindowsBuiltInRole.Administrator);
            bool developerMode = Microsoft.Win32.Registry.GetValue(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\AppModelUnlock",
                "AllowDevelopmentWithoutDevLicense", 0) is int value && value == 1;
            if (!administrator && !developerMode)
                Skip = "File symlink privilege unavailable in this ordinary Windows token; no elevation or settings changes permitted.";
        }
    }
}
