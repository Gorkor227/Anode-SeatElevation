using System.Runtime.InteropServices;
using Anode.Core.Util;
using Anode.Seat;

namespace Anode.Daemon;

/// <summary>
/// Session-scoped RDP shell configuration. This never writes Winlogon or any machine-wide shell key.
/// Call on the viewer's UI thread before Connect.
/// </summary>
internal static class RdpShellSettings
{
    internal static (string StartProgram, string WorkDirectory) Configure(
        object control, bool useAnodeShell, string executable, string channel, string stateDirectory, string workDirectory)
    {
        object? secured = null;
        try
        {
            bool available = Convert.ToBoolean(Dispatch.Get(control, "SecuredSettingsEnabled") ?? false);
            if (!available)
                throw new InvalidOperationException(
                    "The RDP control reports SecuredSettingsEnabled=false; it cannot apply a session-specific StartProgram.");

            secured = Dispatch.Get(control, "SecuredSettings")
                ?? throw new InvalidOperationException("The RDP control returned no SecuredSettings interface.");

            string startProgram = useAnodeShell
                ? SeatShell.BuildStartProgram(executable, channel, stateDirectory)
                : string.Empty;
            string work = useAnodeShell ? Path.GetFullPath(workDirectory) : string.Empty;

            Dispatch.Set(secured, "StartProgram", startProgram);
            Dispatch.Set(secured, "WorkDir", work);

            string actualStart = Convert.ToString(Dispatch.Get(secured, "StartProgram")) ?? string.Empty;
            string actualWork = Convert.ToString(Dispatch.Get(secured, "WorkDir")) ?? string.Empty;
            if (!string.Equals(actualStart, startProgram, StringComparison.Ordinal)
                || !string.Equals(actualWork, work, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("The RDP control did not preserve the requested StartProgram and WorkDir values.");

            Log.Info(useAnodeShell
                ? "configured Anode Shell as the child-session RDP start program; no Winlogon shell setting was changed"
                : "cleared the per-session RDP StartProgram; Windows will start the configured session shell");
            return (actualStart, actualWork);
        }
        finally
        {
            if (secured is not null && Marshal.IsComObject(secured))
            {
                try { Marshal.FinalReleaseComObject(secured); } catch { }
            }
        }
    }
}
