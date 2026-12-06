using System.IO.Compression;
using System.Security.Cryptography;
using System.Xml;
using System.Xml.Linq;
using Launcher.Infrastructure.Installation;
using Velopack;
using Velopack.Locators;
using Velopack.Sources;

namespace Launcher.Infrastructure.Updates;

// Keep SDK/package formats unchanged. Deny SDK's optional updater overwrite for the whole
// download (including native delta execution), then independently validate the resulting full.
// A failed or malicious download can never replace the executable used for the next dispatch.
internal sealed class StrictUpdateManager : UpdateManager
{
    internal StrictUpdateManager(IUpdateSource source, IVelopackLocator locator) : base(source, locator: locator) { }
    private DerivedPackage? _derived;

    // Native reconstruction need not reproduce the full ZIP's compression bytes. Admit that
    // different container only through this invocation of SDK's checksum-verified delta chain,
    // with a verified base and independently verified updater/manifest. Bind its actual digest
    // for subsequent cache/Apply checks; never infer this provenance from a cached file alone.
    protected override async Task DownloadAndApplyDeltaUpdates(UpdateInfo updates, string targetFile,
        Action<int> progress, CancellationToken cancelToken)
    {
        _derived = null;
        using FileStream basis = OpenPackage(updates.BaseRelease ?? throw new InvalidDataException("Missing delta base."));
        await base.DownloadAndApplyDeltaUpdates(updates, targetFile, progress, cancelToken).ConfigureAwait(false);
        using FileStream rebuilt = OpenPackageAt(targetFile, updates.TargetFullRelease, fromVerifiedDelta: true);
        _derived = new(updates.TargetFullRelease with { }, Convert.ToHexString(SHA256.HashData(rebuilt)), rebuilt.Length);
    }
    public override async Task DownloadUpdatesAsync(UpdateInfo updates, Action<int>? progress = null,
        CancellationToken cancelToken = default)
    {
        using FileStream updater = OpenUpdater();
        string target = PackagePath(updates.TargetFullRelease);
        using FileStream? cached = File.Exists(target) ? OpenPackage(updates.TargetFullRelease) : null;
        await base.DownloadUpdatesAsync(updates, progress, cancelToken).ConfigureAwait(false);
        using FileStream completed = OpenPackage(updates.TargetFullRelease);
    }

    internal IDisposable AcquireApplyLease(VelopackAsset asset)
    {
        UpdatePathLease lease = new();
        try
        {
            lease.Add(OpenUpdater());
            lease.Add(OpenPackage(asset));
            return lease;
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal FileStream OpenUpdater()
    {
        FileStream file = UpdatePathLease.OpenLockedRead(Locator.UpdateExePath!);
        try
        {
            VerifyUpdater(file);
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    internal static void VerifyUpdater(Stream stream)
    {
        if (StrictUpdaterIdentity.Sha256.Length != 64 || stream.Length != StrictUpdaterIdentity.Length ||
            !Convert.ToHexString(SHA256.HashData(stream)).Equals(StrictUpdaterIdentity.Sha256, StringComparison.Ordinal))
            throw new InvalidDataException("Strict updater identity is unverified; stock bootstrap and native dispatch are blocked.");
        stream.Position = 0;
    }

    internal FileStream OpenPackage(VelopackAsset asset)
        => OpenPackageAt(PackagePath(asset), asset);

    private FileStream OpenPackageAt(string path, VelopackAsset asset, bool fromVerifiedDelta = false)
    {
        UpdateInstallation.ValidateAsset(asset);
        if (asset.Type != VelopackAssetType.Full || asset.SHA256?.Length != 64)
            throw new InvalidDataException("A full package with SHA-256 is required.");
        FileStream file = UpdatePathLease.OpenLockedRead(path);
        try
        {
            string hash = Convert.ToHexString(SHA256.HashData(file));
            bool feedMatches = file.Length == asset.Size && hash.Equals(asset.SHA256, StringComparison.OrdinalIgnoreCase);
            bool derivedMatches = _derived is not null && _derived.Asset == asset && _derived.Size == file.Length && _derived.Hash == hash;
            if (!fromVerifiedDelta && !feedMatches && !derivedMatches)
                throw new InvalidDataException("Full package checksum mismatch.");
            file.Position = 0;
            using ZipArchive zip = new(file, ZipArchiveMode.Read, leaveOpen: true);
            HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                string name = entry.FullName.Replace('\\', '/').TrimEnd('/');
                if (name.Length == 0 || !names.Add(name) || name.Split('/').Any(p =>
                    p.Length == 0 || p is "." or ".." || p.Contains(':') || p.EndsWith('.') || p.EndsWith(' ')) ||
                    name.EndsWith(".__symlink", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("Unsafe or ambiguous Windows package entry.");
            }
            ZipArchiveEntry[] updaters = zip.Entries.Where(e => e.FullName.EndsWith("Squirrel.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (updaters.Length != 1 || updaters[0].FullName != "lib/app/Squirrel.exe" || updaters[0].Length != StrictUpdaterIdentity.Length)
                throw new InvalidDataException("Full package updater entry is missing or ambiguous.");
            using (Stream embedded = updaters[0].Open())
            {
                if (!Convert.ToHexString(SHA256.HashData(embedded)).Equals(StrictUpdaterIdentity.Sha256, StringComparison.Ordinal))
                    throw new InvalidDataException("Full package would replace the strict updater.");
            }
            ZipArchiveEntry[] manifests = zip.Entries.Where(e => e.FullName.EndsWith(".nuspec", StringComparison.OrdinalIgnoreCase)).ToArray();
            if (manifests.Length != 1) throw new InvalidDataException("Ambiguous package manifest.");
            using Stream manifest = manifests[0].Open();
            using XmlReader reader = XmlReader.Create(manifest, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 65536 });
            XElement metadata = XDocument.Load(reader).Descendants().Single(e => e.Name.LocalName == "metadata");
            string Value(string name) => metadata.Elements().Single(e => e.Name.LocalName == name).Value;
            if (Value("id") != Locator.AppId || Value("version") != asset.Version.ToString() ||
                Value("mainExe") != WindowsInstallationBackend.MainExe || Value("machineArchitecture") != "x64" ||
                Value("channel") != Locator.Channel)
                throw new InvalidDataException("Full package identity differs from the installation/feed.");
            file.Position = 0;
            return file;
        }
        catch { file.Dispose(); throw; }
    }

    private string PackagePath(VelopackAsset asset)
    {
        UpdateInstallation.ValidateAsset(asset);
        return Path.Combine(Locator.PackagesDir!, asset.FileName);
    }

    private sealed record DerivedPackage(VelopackAsset Asset, string Hash, long Size);
}
