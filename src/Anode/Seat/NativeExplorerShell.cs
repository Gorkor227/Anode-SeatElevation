using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Anode.Core.Launch;
using Anode.Core.Util;

namespace Anode.Seat;

/// <summary>
/// Keeps the normal Windows Explorer desktop in the child session and runs it with
/// the account's highest available token. The Seat Host is launched the same way so it
/// can control elevated windows. Ordinary Win32 applications launched from Explorer
/// inherit its token; the parent desktop and machine-wide UAC policy are left alone.
/// </summary>
internal static class NativeExplorerShell
{
    private const uint TokenQuery = 0x0008;
    private const int TokenElevationInformation = 20;
    private static readonly TimeSpan ShellExitWait = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan ShellStartWait = TimeSpan.FromSeconds(20);

    internal readonly record struct LaunchPlan(string Executable, string WorkingDirectory, bool Elevated);

    internal static LaunchPlan BuildLaunchPlan(string windowsDirectory)
    {
        if (string.IsNullOrWhiteSpace(windowsDirectory) || !Path.IsPathFullyQualified(windowsDirectory))
            throw new ArgumentException("The Windows directory must be an absolute path.", nameof(windowsDirectory));

        string directory = Path.GetFullPath(windowsDirectory);
        return new LaunchPlan(Path.Combine(directory, "explorer.exe"), directory, Elevated: true);
    }

    /// <summary>
    /// Replaces only Explorer processes in the verified child session. The replacement
    /// is started through Task Scheduler's interactive-token path with RunLevel=Highest.
    /// Returns false when Windows can start Explorer but the account has no elevated token.
    /// </summary>
    internal static bool EnsureElevated(uint expectedSession)
    {
        if (expectedSession == 0 || expectedSession == uint.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(expectedSession));

        LaunchPlan plan = BuildLaunchPlan(Environment.GetFolderPath(Environment.SpecialFolder.Windows));
        if (!File.Exists(plan.Executable))
            throw new FileNotFoundException("Windows Explorer was not found.", plan.Executable);

        using (Process? currentShell = GetShellProcess(expectedSession))
        {
            if (currentShell is not null)
            {
                RequireExplorer(currentShell);
                if (IsElevated(currentShell))
                {
                    Log.Info($"native Explorer shell is already elevated in child session {expectedSession} (pid {currentShell.Id})");
                    return true;
                }
            }
        }

        StopExplorerProcesses(expectedSession);
        Log.Info($"starting native Windows Explorer with the highest available token in child session {expectedSession}");
        SeatLauncher.LaunchInSession(
            expectedSession,
            plan.Executable,
            string.Empty,
            plan.WorkingDirectory,
            elevated: plan.Elevated,
            purpose: "Anode native Explorer desktop");

        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < ShellStartWait)
        {
            using Process? shell = GetShellProcess(expectedSession);
            if (shell is not null)
            {
                RequireExplorer(shell);
                if (IsElevated(shell))
                {
                    Log.Info($"native Explorer desktop ready with elevated token in child session {expectedSession} (pid {shell.Id})");
                    return true;
                }
            }
            Thread.Sleep(200);
        }

        using Process? finalShell = GetShellProcess(expectedSession);
        if (finalShell is null)
            throw new InvalidOperationException(
                $"Windows did not create an Explorer desktop in child session {expectedSession} within {ShellStartWait.TotalSeconds:0} seconds.");

        RequireExplorer(finalShell);
        Log.Warn($"native Explorer is running in child session {expectedSession} but Windows did not give it an elevated token; automatic administrator launches are unavailable for this account");
        return false;
    }

    private static void StopExplorerProcesses(uint session)
    {
        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < ShellExitWait)
        {
            Process[] processes = ExplorerProcesses(session);
            if (processes.Length == 0) return;

            foreach (Process process in processes)
            {
                using (process)
                {
                    try
                    {
                        if (!process.HasExited)
                        {
                            Log.Info($"restarting native Explorer in child session {session} (pid {process.Id})");
                            process.Kill();
                        }
                    }
                    catch (InvalidOperationException) { }
                    catch (Win32Exception ex)
                    {
                        throw new InvalidOperationException(
                            $"Could not close Explorer process {process.Id} in child session {session}: {ex.Message}", ex);
                    }
                }
            }
            Thread.Sleep(150);
        }

        throw new TimeoutException(
            $"Explorer processes in child session {session} did not exit within {ShellExitWait.TotalSeconds:0} seconds.");
    }

    private static Process[] ExplorerProcesses(uint session)
    {
        var matches = new List<Process>();
        foreach (Process process in Process.GetProcessesByName("explorer"))
        {
            try
            {
                if ((uint)process.SessionId == session) matches.Add(process);
                else process.Dispose();
            }
            catch
            {
                process.Dispose();
            }
        }
        return matches.ToArray();
    }

    private static Process? GetShellProcess(uint expectedSession)
    {
        IntPtr shellWindow = GetShellWindow();
        if (shellWindow == IntPtr.Zero) return null;

        _ = GetWindowThreadProcessId(shellWindow, out uint processId);
        if (processId == 0) return null;

        try
        {
            var process = Process.GetProcessById(checked((int)processId));
            int actualSession = process.SessionId;
            if ((uint)actualSession != expectedSession)
            {
                process.Dispose();
                throw new InvalidOperationException(
                    $"The current shell window belongs to session {actualSession}, not Anode child session {expectedSession}.");
            }
            return process;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    private static void RequireExplorer(Process process)
    {
        if (!string.Equals(process.ProcessName, "explorer", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"The child-session desktop window is owned by {process.ProcessName}, not Windows Explorer.");
    }

    private static bool IsElevated(Process process)
    {
        if (!OpenProcessToken(process.Handle, TokenQuery, out IntPtr token))
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not inspect the Explorer token for process {process.Id}.");

        try
        {
            if (!GetTokenInformation(token, TokenElevationInformation, out TokenElevation elevation,
                    Marshal.SizeOf<TokenElevation>(), out _))
                throw new Win32Exception(Marshal.GetLastWin32Error(), $"Could not read the Explorer token for process {process.Id}.");
            return elevation.TokenIsElevated != 0;
        }
        finally
        {
            _ = CloseHandle(token);
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TokenElevation
    {
        public int TokenIsElevated;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetShellWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenProcessToken(IntPtr processHandle, uint desiredAccess, out IntPtr tokenHandle);

    [DllImport("advapi32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetTokenInformation(IntPtr tokenHandle, int informationClass,
        out TokenElevation information, int informationLength, out int returnLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
