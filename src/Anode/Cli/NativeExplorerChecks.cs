using Anode.Core.Launch;
using Anode.Seat;

namespace Anode.Cli;

/// <summary>Checks the native Explorer launch policy without starting or replacing a desktop shell.</summary>
internal static class NativeExplorerChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static string Configuration()
    {
        var plan = NativeExplorerShell.BuildLaunchPlan(@"C:\Windows");
        Require(string.Equals(plan.Executable, @"C:\Windows\explorer.exe", StringComparison.OrdinalIgnoreCase),
            "the native desktop launch did not target Windows Explorer");
        Require(string.Equals(plan.WorkingDirectory, @"C:\Windows", StringComparison.OrdinalIgnoreCase),
            "the native desktop launch did not use the Windows directory");
        var start = NativeExplorerShell.BuildStartInfo(@"C:\Windows");
        Require(string.Equals(start.FileName, @"C:\Windows\explorer.exe", StringComparison.OrdinalIgnoreCase)
            && string.Equals(start.WorkingDirectory, @"C:\Windows", StringComparison.OrdinalIgnoreCase)
            && !start.UseShellExecute,
            "the native Explorer process did not inherit the Seat Host token in the Windows directory");
        Require(SeatLauncher.RunLevel(elevated: true) == 1 && SeatLauncher.RunLevel(elevated: false) == 0,
            "Task Scheduler did not map elevated and ordinary launches to the expected run levels");

        bool relativeRejected = false;
        try { NativeExplorerShell.BuildLaunchPlan(@"Windows"); }
        catch (ArgumentException) { relativeRejected = true; }
        Require(relativeRejected, "a relative Windows directory was accepted");

        return "native Windows Explorer is the default shell launch target and uses the highest available interactive token; relative system paths are refused";
    }
}
