using Velopack.Locators;

namespace Launcher.Infrastructure.Updates;

public static class UpdateInstallationStartup
{
    public static bool TryAcquire(string[] args, out IVelopackLocator? locator, out IDisposable? lease)
        => UpdateInstallation.TryAcquireStartup(args, UpdateInstallation.Current(), out locator, out lease);

    public static bool Run(string[] args) => UpdateInstallation.TryRunStartup(args);
}
