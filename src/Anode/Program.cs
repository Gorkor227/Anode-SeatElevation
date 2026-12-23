using System.Windows.Forms;
using Anode.Core.Util;

namespace Anode;

internal static class Program
{
    /// <summary>
    /// Single entry point for every role: the CLI, the daemon that owns the seat, the
    /// agent host that runs inside the seat, the elevated setup step and the MCP server.
    /// One executable keeps the seat host guaranteed to be the same build as the daemon
    /// that launched it.
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        try
        {
            if (TryRunSeatShell(args, out int result)) return result;
        }
        catch (Exception ex)
        {
            try { Log.Error("Anode Shell startup failed", ex); } catch { }
            try { MessageBox.Show(ex.Message, "Anode Shell", MessageBoxButtons.OK, MessageBoxIcon.Error); } catch { }
            return 2;
        }
        return Cli.Cli.Run(args);
    }

    /// <summary>
    /// The RDP StartProgram entry is a command line, not an Explorer shortcut. Keep
    /// this internal role outside the public CLI dispatcher so its options cannot be
    /// confused with user commands or forwarded to the daemon.
    /// </summary>
    private static bool TryRunSeatShell(string[] args, out int result)
    {
        result = 0;
        bool shell = false;
        for (int i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--channel" when i + 1 < args.Length:
                    Env.SetChannel(args[++i]);
                    break;
                case "--state-dir" when i + 1 < args.Length:
                    Env.SetStateDirectory(args[++i]);
                    break;
                case "__seat-shell":
                    shell = true;
                    break;
                default:
                    if (shell) throw new ArgumentException($"Unknown Anode Shell option '{args[i]}'.");
                    return false;
            }
        }
        if (!shell) return false;
        Env.ResolveStateDirectory();
        result = Seat.SeatShell.Run();
        return true;
    }
}
