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

        Require(SeatHostTask.TaskName("main") == "Anode-SeatHost-main",
            "the persistent Seat Host task name did not include its channel");
        Require(SeatHostTask.BuildActionArguments() ==
            "--channel \"$(Arg0)\" __seat-host --state-dir \"$(Arg1)\" \"$(Arg2)\"",
            "the persistent Seat Host task action did not use Task Scheduler's parameter placeholders");
        string[] parameters = SeatHostTask.BuildRunParameters(
            "main", @"C:\Users\tester\AppData\Local\Anode State", useAnodeShell: false);
        Require(parameters.SequenceEqual(new[] {
                "main", @"C:\Users\tester\AppData\Local\Anode State", string.Empty
            }),
            "the native Seat launch parameters did not preserve channel, state directory or empty shell flag");
        string[] shellParameters = SeatHostTask.BuildRunParameters(
            "main", @"C:\Users\tester\AppData\Local\Anode State", useAnodeShell: true);
        Require(shellParameters[2] == "--anode-shell",
            "the opt-in Anode Shell flag was not forwarded through the persistent task");

        bool invalidChannelRejected = false;
        try { SeatHostTask.TaskName("invalid channel"); }
        catch (ArgumentException) { invalidChannelRejected = true; }
        Require(invalidChannelRejected, "an invalid channel was accepted as a Task Scheduler task name");

        bool relativeRejected = false;
        try { NativeExplorerShell.BuildLaunchPlan(@"Windows"); }
        catch (ArgumentException) { relativeRejected = true; }
        Require(relativeRejected, "a relative Windows directory was accepted");

        return "native Windows Explorer is the default shell launch target and uses the highest available interactive token; relative system paths are refused";
    }
}
