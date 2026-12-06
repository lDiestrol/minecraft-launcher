using System.Diagnostics;
using Launcher.Infrastructure.Updates;

namespace Launcher.Core.Tests;

public sealed class ReleaseRecoveryTests
{
    [Fact]
    public async Task MatchingConfigurationHost_HasCompleteClosure_AndRunsTheCurrentAssembly()
    {
        foreach (string suffix in new[] { ".exe", ".dll", ".deps.json", ".runtimeconfig.json" })
            Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "Launcher.Guardian.TestHost" + suffix)), suffix);
        ProcessStartInfo start = new(Path.Combine(AppContext.BaseDirectory, "Launcher.Guardian.TestHost.exe"))
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        start.ArgumentList.Add("host-artifact-probe");
        using Process child = Process.Start(start)!;
        string error = await child.StandardError.ReadToEndAsync();
        string output = await child.StandardOutput.ReadToEndAsync();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(0, child.ExitCode); Assert.Empty(error);
        Assert.Equal("test-host:" + LauncherVersion.Current, output.Trim());
    }

    [Fact]
    public void UninstalledStartupAcquisition_DoesNotYieldAnSdkLocatorOrLease()
    {
        Assert.False(UpdateInstallationStartup.TryAcquire([], out var locator, out IDisposable? lease));
        Assert.Null(locator); Assert.Null(lease);
    }
}
