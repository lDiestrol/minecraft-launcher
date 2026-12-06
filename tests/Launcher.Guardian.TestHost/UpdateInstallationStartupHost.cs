using System.Text.Json;
using Launcher.Infrastructure.Installation;
using Launcher.Infrastructure.Persistence;
using Launcher.Infrastructure.Updates;
using Velopack;
using Velopack.Locators;

// Runs only inside the test's new WindowsInstallationJob. No Setup or native updater is launched.
internal static class UpdateInstallationStartupHost
{
    internal static int Run(string[] args)
    {
        string local = args[1], image = args[2], marker = args[3], scenario = args[4], token = args[5];
        StorageRootResolver resolver = new(local, Path.GetDirectoryName(image)!);
        HookProcess process = new(image);
        int calls = 0, registrationReads = 0;
        bool allowed = false, leaseProtected = false;
        string? error = null;
        bool membership = WindowsInstallationJob.ContainsCurrentProcess(WindowsInstallationJob.NameFor(token));
        bool completion = File.Exists(InstallationIntentStore.PathFor(Path.Combine(resolver.ControlDirectory, "installation-completion")));
        UpdateInstallation installation = new(local, process, () =>
        {
            registrationReads++;
            throw new InvalidOperationException("Install-hook must not require HKCU registration.");
        });
        string[] hookArgs = scenario == "ordinary-pending" ? [] : ["--veloapp-install", "0.6.0"];
        try
        {
            allowed = UpdateInstallation.TryRunStartup(hookArgs, installation, locator =>
            {
                calls++;
                try
                {
                    using FileStream shared = new(Path.Combine(resolver.ControlDirectory, "storage-root.lock"),
                        FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite);
                }
                catch (IOException) { leaseProtected = true; }
                if (scenario == "callback-error") throw new InvalidDataException("Injected SDK callback failure.");
                VelopackApp.Build().SetLocator(locator).SetArgs(hookArgs).SetAutoApplyOnStartup(false).Run();
            });
        }
        catch (Exception exception) { error = exception.GetType().Name; }

        bool released = true;
        try
        {
            foreach (string file in new[] { image, Path.Combine(Path.GetDirectoryName(image)!, "sq.version"),
                         Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(image)!)!, "Update.exe") })
            {
                using FileStream exclusive = new(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            }
            string packages = Path.Combine(Path.GetDirectoryName(Path.GetDirectoryName(image)!)!, "packages");
            Directory.Move(packages, packages + "-released");
            Directory.Move(packages + "-released", packages);
        }
        catch (IOException) { released = false; }
        File.WriteAllText(marker, JsonSerializer.Serialize(new
        {
            InExpectedJob = membership,
            Allowed = allowed,
            CallbackCalls = calls,
            CompletionPresent = completion,
            RegistrationReads = registrationReads,
            NativeStartAttempts = process.StartAttempts,
            HandlesReleased = released,
            OwnerLeaseProtected = leaseProtected,
            SdkExitCode = process.ExitCode,
            ErrorType = error,
        }));
        return 0; // Parent asserts every recorded criterion, never just this exit code.
    }

    private sealed class HookProcess(string image) : IProcessImpl
    {
        internal int? ExitCode;
        internal int StartAttempts;
        public string GetCurrentProcessPath() => image;
        public uint GetCurrentProcessId() => (uint)Environment.ProcessId;
        public void Exit(int exitCode) => ExitCode = exitCode;
        public void StartProcess(string exePath, IEnumerable<string> args, string workDir, bool showWindow)
        {
            StartAttempts++;
            throw new InvalidOperationException("Native process launch is forbidden in this test.");
        }
    }
}
