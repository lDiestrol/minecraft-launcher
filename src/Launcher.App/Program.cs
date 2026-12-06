using Velopack;
using Launcher.Infrastructure.Game;
using Launcher.Infrastructure.Persistence;
using Launcher.Infrastructure.Updates;

namespace Launcher.App;

internal static class Program
{
    [STAThread]
    private static void Main(string[] args)
    {
        if (GameProcessGuardian.TryGetRequestPath(args, out string? guardianRequestPath))
        {
            try
            {
                Environment.ExitCode = GameProcessGuardian.RunAsync(guardianRequestPath!).GetAwaiter().GetResult();
            }
            catch (StorageRootException)
            {
                // Fail closed before reading a request from an untrusted/unavailable data root.
                Environment.ExitCode = 6;
            }
            return;
        }

        bool initialized = UpdateInstallationStartup.TryAcquire(args, out Velopack.Locators.IVelopackLocator? locator, out IDisposable? startupLease);
        if (initialized)
        {
            using (startupLease)
            {
                // Keep the real SDK call in the entry assembly for supported vpk verification,
                // after authoritative identity/lease acquisition, never SDK auto-discovery.
                VelopackApp.Build().SetLocator(locator!).SetArgs(args).SetAutoApplyOnStartup(false).Run();
            }
        }
        if (!initialized && args.Any(arg => arg.StartsWith("--veloapp-", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = 6;
            return;
        }

        App application = new();
        application.InitializeComponent();
        application.Run();
    }
}
