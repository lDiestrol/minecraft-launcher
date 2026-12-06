using System.IO.Compression;
using System.Security.Cryptography;
using Launcher.Infrastructure.Installation;
using Launcher.Infrastructure.Updates;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;
using Velopack.Sources;

namespace Launcher.Core.Tests;

public sealed class StrictUpdaterTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RealSdkDelta_UsesActualNative_AndRejectsEncodedStockReplacement(bool stock)
    {
        using Fixture f = new(stock ? "stock" : "trusted");
        f.UseDelta(stock);
        if (stock) await Assert.ThrowsAsync<InvalidDataException>(() => f.Manager.DownloadUpdatesAsync(f.Update));
        else
        {
            await f.Manager.DownloadUpdatesAsync(f.Update);
            using IDisposable admitted = f.Manager.AcquireApplyLease(f.Source.Asset);
            Assert.Contains(f.Log.Messages, x => x.Contains("Package moved to:"));
        }
        Assert.Equal(stock ? 2 : 1, f.Source.Calls); // SDK also attempts its full fallback for the rejected delta.
        Assert.Contains(f.Log.Messages, x => x.Contains("Successfully applied 1 delta patches"));
        Assert.Equal(StrictUpdaterIdentity.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.Updater))));
    }

    [Theory]
    [InlineData("trusted")]
    [InlineData("stock")]
    [InlineData("duplicate")]
    [InlineData("alias")]
    [InlineData("traversal")]
    [InlineData("foreign-id")]
    [InlineData("foreign-main-exe")]
    [InlineData("foreign-architecture")]
    [InlineData("bad-sha")]
    public async Task RealSdkDownload_CannotReplacePinnedNative(string kind)
    {
        using Fixture f = new(kind);
        f.Source.BeforeWrite = () =>
        {
            Assert.Throws<IOException>(() => File.Open(f.Updater, FileMode.Open, FileAccess.Write));
            Assert.Throws<IOException>(() => File.Move(f.Updater, f.Updater + ".renamed"));
        };
        if (kind == "trusted") await f.Manager.DownloadUpdatesAsync(f.Update);
        else await Assert.ThrowsAnyAsync<Exception>(() => f.Manager.DownloadUpdatesAsync(f.Update));
        Assert.Equal(1, f.Source.Calls);
        Assert.Equal(StrictUpdaterIdentity.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(f.Updater))));
        // SDK really reached the attempted extraction, rather than a mock bypassing it.
        if (kind is not "bad-sha") Assert.Contains(f.Log.Messages, x => x.Contains("Failed to extract new Update.exe"));
        using FileStream released = File.Open(f.Updater, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task StockNative_IsRejectedBeforeSdkDownload()
    {
        using Fixture f = new("trusted");
        File.Copy(StockPath(), f.Updater, true);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Manager.DownloadUpdatesAsync(f.Update));
        Assert.Equal(0, f.Source.Calls);
        using FileStream released = File.Open(f.Updater, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task CachedStockPackage_IsRejectedBeforeSdkEarlyReturn()
    {
        using Fixture f = new("stock");
        File.WriteAllBytes(Path.Combine(f.Packages, f.Source.Asset.FileName), f.Source.Bytes);
        await Assert.ThrowsAsync<InvalidDataException>(() => f.Manager.DownloadUpdatesAsync(f.Update));
        Assert.Equal(0, f.Source.Calls);
    }

    [Fact]
    public async Task RealSdkDispatch_HoldsVerifiedNativeAndPackageUntilProcessCreation()
    {
        using Fixture f = new("trusted");
        await f.Manager.DownloadUpdatesAsync(f.Update);
        f.Process.BeforeStart = () =>
        {
            Assert.Throws<IOException>(() => File.Open(f.Updater, FileMode.Open, FileAccess.Write));
            Assert.Throws<IOException>(() => File.Move(Path.Combine(f.Packages, f.Source.Asset.FileName), Path.Combine(f.Packages, "swap")));
        };
        using (f.Manager.AcquireApplyLease(f.Source.Asset))
            f.Manager.WaitExitThenApplyUpdates(f.Source.Asset, silent: true, restart: false);
        Assert.Equal(1, f.Process.Starts);
        Assert.Equal(f.Updater, f.Process.Path);
        using FileStream released = File.Open(f.Updater, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task ReplacementAfterDownload_IsRejectedBeforeDispatch()
    {
        using Fixture f = new("trusted");
        await f.Manager.DownloadUpdatesAsync(f.Update);
        File.Copy(StockPath(), f.Updater, true);
        Assert.Throws<InvalidDataException>(() => f.Manager.AcquireApplyLease(f.Source.Asset));
        Assert.Equal(0, f.Process.Starts);
    }

    [Fact]
    public async Task PackageChangeAfterDownload_IsRejectedAndAllHandlesReleased()
    {
        using Fixture f = new("trusted");
        await f.Manager.DownloadUpdatesAsync(f.Update);
        File.AppendAllText(Path.Combine(f.Packages, f.Source.Asset.FileName), "tamper");
        Assert.Throws<InvalidDataException>(() => f.Manager.AcquireApplyLease(f.Source.Asset));
        Assert.Equal(0, f.Process.Starts);
        using FileStream released = File.Open(f.Updater, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    [Fact]
    public async Task CallbackFailure_ReleasesNativeHandle()
    {
        using Fixture f = new("trusted");
        f.Source.BeforeWrite = () => throw new IOException("injected download failure");
        await Assert.ThrowsAsync<IOException>(() => f.Manager.DownloadUpdatesAsync(f.Update));
        using FileStream released = File.Open(f.Updater, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
    }

    private static string Workspace()
    {
        string value = Environment.GetEnvironmentVariable("LAUNCHER_STRICT_TEST_WORKSPACE")
            ?? throw new DirectoryNotFoundException("Explicit Native Strict test workspace required.");
        string canonical = Path.GetFullPath(value).TrimEnd(Path.DirectorySeparatorChar);
        if (!Path.IsPathFullyQualified(value) || !canonical.Equals(value.TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase) || !Directory.Exists(canonical))
            throw new DirectoryNotFoundException("Invalid explicit Native Strict test workspace.");
        string temporary = Path.GetFullPath(Path.GetTempPath());
        string relative = Path.GetRelativePath(temporary, canonical);
        if (Path.IsPathFullyQualified(relative) || relative == ".." || relative.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new DirectoryNotFoundException("Strict fixtures must remain within the runner's private temporary root.");
        for (DirectoryInfo? d = new(canonical); d is not null; d = d.Parent)
            if ((d.Attributes & FileAttributes.ReparsePoint) != 0) throw new IOException("Reparse test workspace.");
        string? flag = Environment.GetEnvironmentVariable("R012_ISOLATION_FLAG");
        if (flag is not null && File.Exists(flag)) throw new IOException("External write/gap blocked further native tests.");
        return canonical;
    }
    private static string StockPath() => Path.Combine(Workspace(), "tools", "stock-update_x64.exe");

    private sealed class Fixture : IDisposable
    {
        internal string Root = Path.Combine(Workspace(), "sdk-tests", "managed", Guid.NewGuid().ToString("N"), "Игры с пробелами");
        internal string Updater, Packages;
        internal Source Source;
        internal ProcessStub Process = new();
        internal LogCollector Log = new();
        internal StrictUpdateManager Manager;
        internal UpdateInfo Update;
        internal Fixture(string kind)
        {
            Directory.CreateDirectory(Root);
            Packages = Directory.CreateDirectory(Path.Combine(Root, "packages")).FullName;
            Updater = Path.Combine(Root, "Update.exe");
            // Missing binaries are a test failure, never a skipped/mock success.
            string actual = Path.Combine(Workspace(), "native-output", "Update.exe");
            File.Copy(actual, Updater);
            Assert.Equal(StrictUpdaterIdentity.Sha256, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(actual))));
            using MemoryStream bytes = new();
            using (ZipArchive zip = new(bytes, ZipArchiveMode.Create, true))
            {
                string id = kind == "foreign-id" ? "Foreign" : WindowsInstallationBackend.PackId;
                string main = kind == "foreign-main-exe" ? "../Foreign.exe" : "MinecraftLauncher.exe";
                string arch = kind == "foreign-architecture" ? "arm64" : "x64";
                Write(zip, "app.nuspec", System.Text.Encoding.UTF8.GetBytes($"<package><metadata><id>{id}</id><version>0.6.2</version><mainExe>{main}</mainExe><machineArchitecture>{arch}</machineArchitecture><channel>stable</channel></metadata></package>"));
                byte[] updater = File.ReadAllBytes(kind == "stock" ? StockPath() : actual);
                Write(zip, kind == "alias" ? "other/Squirrel.exe" : "lib/app/Squirrel.exe", updater);
                if (kind == "duplicate") Write(zip, "other/Squirrel.exe", updater);
                if (kind == "traversal") Write(zip, "lib/app/../../escape.txt", [1]);
            }
            Source = new(bytes.ToArray());
            if (kind == "bad-sha") Source.Asset = Source.Asset with { SHA256 = new string('0', 64), SHA1 = new string('0', 40) };
            Manager = new StrictUpdateManager(Source, new Locator(Root, Packages, Updater, Process, Log));
            Update = new UpdateInfo(Source.Asset, false);
        }
        private static void Write(ZipArchive zip, string name, byte[] value)
        {
            using Stream entry = zip.CreateEntry(name).Open(); entry.Write(value);
        }
        internal void UseDelta(bool stock)
        {
            byte[] strict = File.ReadAllBytes(Updater);
            byte[] oldManifest = System.Text.Encoding.UTF8.GetBytes($"<package><metadata><id>{WindowsInstallationBackend.PackId}</id><version>0.6.1</version><mainExe>MinecraftLauncher.exe</mainExe><machineArchitecture>x64</machineArchitecture><channel>stable</channel></metadata></package>");
            using MemoryStream basis = new();
            using (ZipArchive zip = new(basis, ZipArchiveMode.Create, true))
            {
                Write(zip, "app.nuspec", oldManifest);
                Write(zip, "lib/app/Squirrel.exe", strict);
            }
            byte[] baseBytes = basis.ToArray();
            string oldName = "launcher-0.6.1-full.nupkg";
            File.WriteAllBytes(Path.Combine(Packages, oldName), baseBytes);
            Directory.CreateDirectory(Path.Combine(Root, "current"));
            File.WriteAllBytes(Path.Combine(Root, "current", "sq.version"), oldManifest);
            VelopackAsset baseAsset = Source.Asset with
            {
                FileName = oldName,
                Version = SemanticVersion.Parse("0.6.1"),
                Size = baseBytes.Length,
                SHA256 = Convert.ToHexString(SHA256.HashData(baseBytes)),
                SHA1 = Convert.ToHexString(SHA1.HashData(baseBytes))
            };
            using MemoryStream delta = new();
            using (ZipArchive zip = new(delta, ZipArchiveMode.Create, true))
            {
                using ZipArchive target = new(new MemoryStream(Source.Bytes));
                using MemoryStream manifest = new();
                using (Stream entry = target.GetEntry("app.nuspec")!.Open()) entry.CopyTo(manifest);
                Write(zip, "app.nuspec", manifest.ToArray());
                Write(zip, stock ? "lib/app/Squirrel.exe.zsdiff" : "lib/app/Squirrel.exe.diff",
                    stock ? File.ReadAllBytes(Path.Combine(Workspace(), "artifacts", "stock-updater.zsdiff")) : []);
            }
            Source.DeltaBytes = delta.ToArray();
            VelopackAsset deltaAsset = Source.Asset with
            {
                FileName = "launcher-0.6.2-delta.nupkg",
                Type = VelopackAssetType.Delta,
                Size = Source.DeltaBytes.Length,
                SHA256 = Convert.ToHexString(SHA256.HashData(Source.DeltaBytes)),
                SHA1 = Convert.ToHexString(SHA1.HashData(Source.DeltaBytes))
            };
            Update = new UpdateInfo(Source.Asset, false, baseAsset, [deltaAsset]);
        }
        public void Dispose()
        {
            // Preserve native stdout/stderr captured by the real SDK in the current sandbox.
            File.WriteAllLines(Path.Combine(Root, "sdk.log"), Log.Messages);
        }
    }
    private sealed class Locator(string root, string packages, string updater, ProcessStub process, LogCollector log) : VelopackLocator
    {
        public override string AppId => WindowsInstallationBackend.PackId;
        public override string RootAppDir => root;
        public override string PackagesDir => packages;
        public override string UpdateExePath => updater;
        public override string AppContentDir => root;
        public override string Channel => "stable";
        public override string ThisExeRelativePath => "MinecraftLauncher.exe";
        public override SemanticVersion CurrentlyInstalledVersion => SemanticVersion.Parse("0.6.1");
        public override IProcessImpl Process => process;
        public override IVelopackLogger Log => log;
    }
    private sealed class Source(byte[] bytes) : IUpdateSource
    {
        internal byte[] Bytes = bytes;
        internal byte[]? DeltaBytes;
        internal int Calls;
        internal Action? BeforeWrite;
        internal VelopackAsset Asset = new()
        {
            PackageId = WindowsInstallationBackend.PackId,
            FileName = "launcher-0.6.2-full.nupkg",
            Version = SemanticVersion.Parse("0.6.2"),
            Type = VelopackAssetType.Full,
            Size = bytes.Length,
            SHA256 = Convert.ToHexString(SHA256.HashData(bytes)),
            SHA1 = Convert.ToHexString(SHA1.HashData(bytes))
        };
        public Task<VelopackAssetFeed> GetReleaseFeed(IVelopackLogger logger, string? appId, string? channel, Guid? stagingId = null, VelopackAsset? latestLocalRelease = null) => Task.FromResult(new VelopackAssetFeed { Assets = [Asset] });
        public Task DownloadReleaseEntry(IVelopackLogger logger, VelopackAsset entry, string path, Action<int> progress, CancellationToken cancelToken = default)
        {
            Calls++; BeforeWrite?.Invoke(); File.WriteAllBytes(path, entry.Type == VelopackAssetType.Delta ? DeltaBytes! : Bytes); return Task.CompletedTask;
        }
    }
    private sealed class LogCollector : IVelopackLogger
    {
        internal System.Collections.Concurrent.ConcurrentQueue<string> Messages = new();
        public void Log(VelopackLogLevel level, string? message, Exception? exception) => Messages.Enqueue(message ?? "");
    }
    private sealed class ProcessStub : IProcessImpl
    {
        internal int Starts;
        internal string? Path;
        internal Action? BeforeStart;
        public string GetCurrentProcessPath() => "unused";
        public uint GetCurrentProcessId() => 0;
        public void StartProcess(string path, IEnumerable<string> args, string workDir, bool showWindow) { BeforeStart?.Invoke(); Starts++; Path = path; }
        public void Exit(int code) => throw new InvalidOperationException("Test must not exit.");
    }
}
