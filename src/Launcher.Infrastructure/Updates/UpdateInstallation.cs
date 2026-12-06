using System.Security.Cryptography;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Launcher.Core.Services;
using Launcher.Infrastructure.Installation;
using Launcher.Infrastructure.Persistence;
using Velopack;
using Velopack.Locators;
using Velopack.Logging;

namespace Launcher.Infrastructure.Updates;

// Read-only installation authority. Never infer an App from a data directory or SDK discovery.
internal sealed class UpdateInstallation
{
    private readonly string _localData;
    private readonly IProcessImpl _process;
    private readonly Func<InstallationRegistration?> _registration;
    private Identity? _identity;

    internal UpdateInstallation(string localData, IProcessImpl process,
        Func<InstallationRegistration?> registration)
    {
        _localData = StoragePathPolicy.NormalizeDirectory(localData);
        _process = process;
        _registration = registration;
    }

    internal static UpdateInstallation Current() => new(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        new DefaultProcessImpl(new NullVelopackLogger()),
        () => InstallationRegistration.Read(WindowsInstallationBackend.PackId));

    internal bool IsInstalled
    {
        get
        {
            try { ReadIdentity(); return true; }
            catch (LauncherUpdateException) { return false; }
        }
    }

    internal bool IsPortable
    {
        get
        {
            try
            {
                string? content = Path.GetDirectoryName(Normalize(_process.GetCurrentProcessPath()));
                string? root = Path.GetDirectoryName(content);
                if (root is null || !string.Equals(Path.GetFileName(content), "current", StringComparison.OrdinalIgnoreCase)) return false;
                string marker = Path.Combine(root, ".portable");
                StoragePathPolicy.EnsureNoReparsePoints(marker);
                return File.Exists(marker);
            }
            catch (LauncherUpdateException) { return false; }
            catch (Exception exception) when (IsPathFailure(exception)) { return false; }
        }
    }

    internal IDisposable Acquire(out IVelopackLocator locator, bool ownedInstallHook = false)
    {
        Identity identity = ReadIdentity(ownedInstallHook); // BEFORE creating a lease, directory or probe.
        UpdatePathLease paths = new();
        try
        {
            foreach (string directory in new[] { identity.Root, identity.Content, identity.Packages, _localData })
                paths.PinDirectory(directory);
            if (Directory.Exists(identity.Control)) paths.PinDirectory(identity.Control);
            if (!ownedInstallHook)
                paths.Add(new StorageRootResolver(_localData, identity.Root).AcquireStartupLease());
            paths.PinDirectory(identity.Control);
            ReadIdentity(ownedInstallHook); // Recheck records and pending intent under the existing Control lease.
            paths.PinFile(Path.Combine(identity.Root, "Update.exe"));
            paths.PinFile(Path.Combine(identity.Content, WindowsInstallationBackend.MainExe));
            paths.PinFile(Path.Combine(identity.Content, "sq.version"));
            paths.Add(SafeLeafFile.OpenRead(Path.Combine(identity.Content, "sq.version")));
            ValidatePackageLeaves(identity.Packages);
            Probe(identity.Root);
            Probe(identity.Packages);
            string temporary = Path.Combine(identity.Packages, "VelopackTemp");
            StoragePathPolicy.EnsureNoReparsePoints(temporary);
            Directory.CreateDirectory(temporary);
            paths.PinDirectory(temporary);
            Probe(temporary);
            locator = new FixedLocator(identity, _process);
            return paths;
        }
        catch (Exception exception) when (IsPathFailure(exception))
        {
            paths.Dispose();
            throw Unsafe(exception);
        }
        catch
        {
            paths.Dispose();
            throw;
        }
    }

    internal static bool TryRunStartup(string[] args) => TryRunStartup(args, Current(), locator =>
        VelopackApp.Build().SetLocator(locator).SetArgs(args).SetAutoApplyOnStartup(false).Run());

    internal static bool TryRunStartup(string[] args, UpdateInstallation installation, Action<IVelopackLocator> run)
    {
        if (!TryAcquireStartup(args, installation, out IVelopackLocator? locator, out IDisposable? lease)) return false;
        using (lease) run(locator!); // SDK errors propagate; leases always release.
        return true;
    }

    internal static bool TryAcquireStartup(string[] args, UpdateInstallation installation,
        out IVelopackLocator? locator, out IDisposable? lease)
    {
        locator = null;
        lease = null;
        bool installHook = args.Length == 2 && args[0] == "--veloapp-install";
        try { installation.ReadIdentity(installHook); }
        catch (LauncherUpdateException) { return false; }
        StorageRootResolver resolver = new(installation._localData, Path.GetDirectoryName(installation._process.GetCurrentProcessPath())!);
        if (!InstallationStartupGuard.TryAcquireVelopackStartup(args, resolver, out IDisposable? startupLease)) return false;
        UpdatePathLease held = new();
        if (startupLease is not null) held.Add(startupLease);
        try
        {
            held.Add(installation.Acquire(out IVelopackLocator acquired, installHook));
            locator = acquired;
            lease = held;
            return true;
        }
        catch (LauncherUpdateException) { held.Dispose(); return false; }
        catch { held.Dispose(); throw; }
    }

    internal static void ValidateAsset(VelopackAsset asset)
    {
        if (asset.PackageId != WindowsInstallationBackend.PackId || string.IsNullOrWhiteSpace(asset.FileName) ||
            asset.FileName != Path.GetFileName(asset.FileName) || asset.FileName.Contains('\\') ||
            asset.FileName.Contains('/') || asset.FileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            !asset.FileName.EndsWith(".nupkg", StringComparison.OrdinalIgnoreCase) ||
            asset.FileName.EndsWith(' ') || asset.FileName.EndsWith('.'))
            throw Unsafe();
        try { StoragePathPolicy.NormalizeDirectory(Path.Combine(Path.GetPathRoot(Environment.SystemDirectory)!, asset.FileName)); }
        catch (StorageRootException exception) { throw Unsafe(exception); }
    }

    internal void EnsureNativePathsSafe()
    {
        Identity identity = ReadIdentity();
        // Native 1.2.161 re-runs discovery even with --rootDir/--packageDir. It has no
        // no-fallback switch. Preflight cannot freeze ACLs, device availability or free space.
        // Until that contract is fixed, permit native execution only when its fallback is
        // EXACTLY the already-authoritative App (legacy default). Never silently relocate.
        if (!Same(identity.Root, Path.Combine(_localData, WindowsInstallationBackend.PackId)))
            throw new LauncherUpdateException(LauncherUpdateError.UnsafeInstallation,
                "Безопасное применение обновления в выбранном каталоге не поддерживается этой сборкой. Launcher и игровые данные сохранены.",
                "Native Velopack fallback cannot be disabled for this custom App. Apply/delta execution is blocked before SDK dispatch.");
    }

    private Identity ReadIdentity(bool ownedInstallHook = false)
    {
        try
        {
            string executable = Normalize(_process.GetCurrentProcessPath());
            string content = Path.GetDirectoryName(executable)!;
            string root = Path.GetDirectoryName(content) ?? throw Unsafe();
            if (!Path.GetFileName(content).Equals("current", StringComparison.OrdinalIgnoreCase) ||
                !Path.GetFileName(executable).Equals(WindowsInstallationBackend.MainExe, StringComparison.OrdinalIgnoreCase))
                throw Unsafe();
            string packages = Path.Combine(root, "packages");
            StorageRootResolver resolver = new(_localData, root);
            foreach (string path in new[] { executable, root, packages, resolver.ControlDirectory,
                         Path.Combine(root, "Update.exe"), Path.Combine(root, ".portable") })
                StoragePathPolicy.EnsureNoReparsePoints(path);
            if (!File.Exists(executable) || !File.Exists(Path.Combine(root, "Update.exe")) ||
                !Directory.Exists(packages) || File.Exists(Path.Combine(root, ".portable"))) throw Unsafe();
            using IDisposable executablePin = UpdatePathLease.OpenFile(executable);
            using IDisposable updaterPin = UpdatePathLease.OpenFile(Path.Combine(root, "Update.exe"));

            string manifestPath = Path.Combine(content, "sq.version");
            using IDisposable manifestPin = UpdatePathLease.OpenFile(manifestPath);
            using FileStream manifest = SafeLeafFile.OpenRead(manifestPath);
            if (manifest.Length is 0 or > 65536) throw Unsafe();
            string manifestHash = Convert.ToHexString(SHA256.HashData(manifest));
            manifest.Position = 0;
            using XmlReader reader = XmlReader.Create(manifest, new XmlReaderSettings
            { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null });
            XElement metadata = XDocument.Load(reader).Descendants().Single(e => e.Name.LocalName == "metadata");
            string Value(string name) => metadata.Elements().SingleOrDefault(e => e.Name.LocalName == name)?.Value ?? "";
            if (Value("id") != WindowsInstallationBackend.PackId || Value("mainExe") != WindowsInstallationBackend.MainExe ||
                Value("channel") is not ("stable" or "dev") || Value("machineArchitecture") != "x64" ||
                !SemanticVersion.TryParse(Value("version"), out SemanticVersion? version)) throw Unsafe();

            InstallationIntent? pending = InstallationIntentStore.Read(resolver.ControlDirectory);
            InstallationIntent? receipt = InstallationIntentStore.Read(Path.Combine(resolver.ControlDirectory, "installation-record"));
            InstallationIntent? completion = InstallationIntentStore.Read(Path.Combine(resolver.ControlDirectory, "installation-completion"));
            string? game = resolver.InspectConfiguredRoot();
            if (ownedInstallHook)
            {
                // The caller already authenticated the current process in the owner's installation Job.
                if (pending is null || pending != receipt || !Same(pending.AppDirectory, root) ||
                    game is null || !Same(pending.GameDataDirectory, game)) throw Unsafe();
            }
            else
            {
                if (pending is not null) throw Unsafe();
                if (receipt is not null || completion is not null)
                {
                    if (receipt is null || receipt != completion || !Same(receipt.AppDirectory, root) ||
                        game is null || !Same(receipt.GameDataDirectory, game)) throw Unsafe();
                }
                else
                {
                    // Narrow v0.6.0 compatibility: the original default App, not arbitrary App adoption.
                    // Do not create records or migrate data. A custom App without records remains blocked.
                    if (!Same(root, Path.Combine(_localData, WindowsInstallationBackend.PackId)) || game is not null ||
                        version < SemanticVersion.Parse("0.6.0")) throw Unsafe();
                }
                InstallationRegistration? registration = _registration();
                if (registration is null || !registration.Matches(WindowsInstallationBackend.PackId, root,
                    WindowsInstallationBackend.MainExe, Value("version"), Value("title"), Value("authors"))) throw Unsafe();
            }
            if (game is not null)
            {
                string data = Normalize(game);
                StoragePathPolicy.EnsureNoReparsePoints(data);
                if (!Directory.Exists(data) || StoragePathPolicy.IsWithinOrEqual(data, root) ||
                    StoragePathPolicy.IsWithinOrEqual(root, data) ||
                    StoragePathPolicy.IsWithinOrEqual(data, resolver.ControlDirectory) ||
                    StoragePathPolicy.IsWithinOrEqual(resolver.ControlDirectory, data)) throw Unsafe();
            }
            Identity identity = new(root, content, packages, resolver.ControlDirectory, version, Value("channel"),
                manifestHash, receipt, completion, game);
            ValidatePackageLeaves(packages);
            if (_identity is not null && _identity != identity) throw Unsafe();
            _identity = identity;
            return identity;
        }
        catch (Exception exception) when (IsPathFailure(exception)) { throw Unsafe(exception); }
    }

    private static string Normalize(string path)
    {
        string canonical = StoragePathPolicy.NormalizeDirectory(path);
        if (!path.TrimEnd('\\').Equals(canonical, StringComparison.OrdinalIgnoreCase)) throw Unsafe();
        return canonical;
    }

    private static bool Same(string first, string second) => Normalize(first).Equals(Normalize(second), StringComparison.OrdinalIgnoreCase);

    private static void ValidatePackageLeaves(string directory, int depth = 0)
    {
        if (depth > 32) throw Unsafe();
        foreach (string file in Directory.EnumerateFileSystemEntries(directory))
        {
            StoragePathPolicy.EnsureNoReparsePoints(file);
            if (Directory.Exists(file))
            {
                if (depth == 0 && !Path.GetFileName(file).Equals("VelopackTemp", StringComparison.OrdinalIgnoreCase)) throw Unsafe();
                ValidatePackageLeaves(file, depth + 1);
            }
            else
            {
                using IDisposable attributes = UpdatePathLease.OpenFile(file);
            }
        }
    }

    private static void Probe(string directory)
    {
        using FileStream probe = new(Path.Combine(directory, $"update-probe-{Guid.NewGuid():N}.tmp"),
            FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose);
        probe.WriteByte(0);
        probe.Flush(true);
    }

    private static bool IsPathFailure(Exception e) => e is IOException or InvalidDataException or UnauthorizedAccessException or
        ArgumentException or InvalidOperationException or XmlException or JsonException or StorageRootException;

    internal static LauncherUpdateException Unsafe(Exception? inner = null) => new(
        LauncherUpdateError.UnsafeInstallation,
        "Не удалось подтвердить каталог установленного Launcher или доступ к нему. Обновление остановлено; другой каталог не выбран.",
        "Authoritative installation identity or update paths could not be verified; SDK fallback is not permitted.", inner);

    private sealed record Identity(string Root, string Content, string Packages, string Control, SemanticVersion Version,
        string Channel, string ManifestHash, InstallationIntent? Receipt, InstallationIntent? Completion, string? GameData);

    private sealed class FixedLocator(Identity identity, IProcessImpl process) : VelopackLocator
    {
        public override string AppId => WindowsInstallationBackend.PackId;
        public override string RootAppDir => identity.Root;
        public override string AppContentDir => identity.Content;
        public override string PackagesDir => identity.Packages;
        public override string AppTempDir => Path.Combine(identity.Packages, "VelopackTemp");
        public override string UpdateExePath => Path.Combine(identity.Root, "Update.exe");
        public override string ThisExeRelativePath => WindowsInstallationBackend.MainExe;
        public override SemanticVersion CurrentlyInstalledVersion => identity.Version;
        public override string Channel => identity.Channel;
        public override IProcessImpl Process => process;
    }
}
