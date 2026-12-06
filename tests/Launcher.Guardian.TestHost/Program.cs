using Launcher.Infrastructure.Game;
using Launcher.Infrastructure.Logging;
using Launcher.Infrastructure.Persistence;

if (args[0] is "guardian-lifecycle-root" or "guardian-lifecycle-child" or "guardian-lifecycle-exit")
{
    return await GuardianLifecycleHost.RunAsync(args);
}

if (args[0] == "host-artifact-probe")
{
    Console.WriteLine("test-host:" + Launcher.Core.LauncherVersion.Current);
    return 0;
}

if (args[0] is "hold-shared-storage-lease" or "hold-exclusive-profile-lease")
{
    using FileStream held = new(args[1], FileMode.Open, FileAccess.ReadWrite,
        args[0] == "hold-shared-storage-lease" ? FileShare.ReadWrite : FileShare.None);
    Console.WriteLine(args[0] == "hold-shared-storage-lease" ? "ready" : "locked"); Console.Out.Flush();
    await Console.In.ReadLineAsync();
    return 0;
}

// Isolated test process only; never part of the Launcher CLI or release packaging.
if (args[0] == "update-install-hook") return UpdateInstallationStartupHost.Run(args);

if (args[0] is "install-owner" or "install-writer")
{
    return await InstallationCrashHost.RunAsync(args);
}

if (args[0] == "verify-java")
{
    return await RealJavaRecoveryChecks.RunAsync(args[1], args[2], args[3], args[4]);
}

StorageRootResolver resolver = new(args[0], args[1]);
using StorageRootSession session = resolver.OpenSession();
if (args[2] == "recover")
{
    while (!File.Exists(args[3]))
    {
        await Task.Delay(10);
    }

    ProfileGameActivity activity = new(session.Paths, new NullAppLogger());
    bool active = activity.IsActive("main");
    await File.WriteAllTextAsync(args[4], active ? "active" : "recovered");
    return 0;
}

string phase = args[3];
string marker = args[4];
async Task Gate(string current, int pid = 0)
{
    if (phase == current)
    {
        string temporary = marker + ".tmp";
        await File.WriteAllTextAsync(temporary, pid.ToString(System.Globalization.CultureInfo.InvariantCulture));
        File.Move(temporary, marker);
        await Task.Delay(Timeout.Infinite);
    }
}

return await GameProcessGuardian.RunAsync(session.Paths, args[2], new NullAppLogger(),
    afterIntent: () => Gate("intent"),
    afterProcessStart: process => Gate("created", process.Id),
    afterState: () => Gate("state"));
