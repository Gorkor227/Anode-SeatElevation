using Anode.Core.Launch;
using Anode.Core.Util;
using Anode.Seat;

namespace Anode.Cli;

/// <summary>Checks Anode Shell's launch command and elevation-manifest decisions without starting a session or app.</summary>
internal static class SeatShellChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static string Configuration()
    {
        Require(!SeatShell.ManifestRequestsElevation(Env.ExecutablePath),
            "Anode's own asInvoker manifest was misclassified as requesting elevation");
        const string executable = @"C:\Program Files\Anode\anode.exe";
        const string state = @"C:\Users\tester\AppData\Local\Anode State";
        string command = SeatShell.BuildStartProgram(executable, "main", state);
        string expected = DaemonLauncher.Quote(executable) + " " + string.Join(" ",
            new[] { "--channel", "main", "__seat-shell", "--state-dir", state }.Select(DaemonLauncher.Quote));
        Require(string.Equals(command, expected, StringComparison.Ordinal),
            "the RDP StartProgram command did not preserve the executable, role and state-directory argument order");
        Require(command.Length < 260 && command.Contains(DaemonLauncher.Quote(state), StringComparison.Ordinal),
            "the RDP StartProgram command exceeded its limit or lost the quoted state directory");

        string workingDirectory = AppContext.BaseDirectory;
        var launch = SeatShell.BuildLaunchStartInfo(executable, "main", state, workingDirectory);
        Require(string.Equals(launch.FileName, executable, StringComparison.Ordinal)
            && string.Equals(launch.WorkingDirectory, Path.GetFullPath(workingDirectory), StringComparison.OrdinalIgnoreCase)
            && !launch.UseShellExecute && launch.CreateNoWindow
            && launch.ArgumentList.SequenceEqual(new[] { "--channel", "main", "__seat-shell", "--state-dir", state }),
            "the same-session Anode Shell launcher did not preserve its executable, channel, role, state directory or non-shell launch mode");

        const string requireAdmin = """
            <assembly xmlns="urn:schemas-microsoft-com:asm.v1" manifestVersion="1.0">
              <trustInfo xmlns="urn:schemas-microsoft-com:asm.v3">
                <security><requestedPrivileges>
                  <requestedExecutionLevel level="requireAdministrator" uiAccess="false" />
                </requestedPrivileges></security>
              </trustInfo>
            </assembly>
            """;
        const string highest = """
            <assembly><trustInfo><security><requestedPrivileges>
              <requestedExecutionLevel level="highestAvailable" />
            </requestedPrivileges></security></trustInfo></assembly>
            """;
        const string asInvoker = """
            <assembly><trustInfo><security><requestedPrivileges>
              <requestedExecutionLevel level="asInvoker" />
            </requestedPrivileges></security></trustInfo></assembly>
            """;
        Require(SeatShell.ManifestXmlRequestsElevation(requireAdmin), "requireAdministrator was not recognised");
        Require(SeatShell.ManifestXmlRequestsElevation(highest), "highestAvailable was not recognised");
        Require(!SeatShell.ManifestXmlRequestsElevation(asInvoker), "asInvoker was incorrectly treated as an elevation request");
        Require(!SeatShell.ManifestXmlRequestsElevation("<assembly />"), "a manifest without an execution level requested elevation");

        bool badChannelRejected = false;
        try { SeatShell.BuildStartProgram(executable, "bad channel", state); }
        catch (ArgumentException) { badChannelRejected = true; }
        Require(badChannelRejected, "an invalid channel was accepted by the RDP StartProgram builder");

        bool longCommandRejected = false;
        try { SeatShell.BuildStartProgram(@"C:\" + new string('a', 260) + @"\anode.exe", "main", state); }
        catch (ArgumentException) { longCommandRejected = true; }
        Require(longCommandRejected, "an overlong RDP StartProgram command was accepted");

        return "session shell command quoting, RDP command length, and requireAdministrator/highestAvailable/asInvoker manifest decisions";
    }
}
