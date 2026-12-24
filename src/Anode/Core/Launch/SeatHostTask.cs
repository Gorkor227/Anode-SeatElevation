using System.Runtime.InteropServices;
using System.Security.Principal;
using Anode.Core.Util;

namespace Anode.Core.Launch;

/// <summary>
/// Owns the persistent, per-user Task Scheduler task that starts the Seat Host.
/// It is registered only from the elevated half of `anode setup`. Later the
/// unelevated daemon can run that task in the current child-session ID without
/// trying to register a highest-run-level task itself.
/// </summary>
internal static class SeatHostTask
{
    private const int TaskCreateOrUpdate = 6;
    private const int TaskLogonInteractiveToken = 3;
    private const int TaskRunLevelHighest = 1;
    private const int TaskRunUseSessionId = 0x4;
    private const int TaskActionExec = 0;
    private const int TaskNotFound = unchecked((int)0x8004130F);
    private const int FileNotFound = unchecked((int)0x80070002);

    internal static string TaskName(string channel)
    {
        if (!Env.IsChannelName(channel)) throw new ArgumentException("The Anode channel name is invalid.", nameof(channel));
        return "Anode-SeatHost-" + channel;
    }

    internal static string BuildActionArguments() =>
        "--channel \"$(Arg0)\" __seat-host --state-dir \"$(Arg1)\" \"$(Arg2)\"";

    internal static string[] BuildRunParameters(string channel, string stateDirectory, bool useAnodeShell)
    {
        _ = TaskName(channel);
        if (string.IsNullOrWhiteSpace(stateDirectory) || !Path.IsPathFullyQualified(stateDirectory))
            throw new ArgumentException("The Anode state directory must be absolute.", nameof(stateDirectory));
        return new[]
        {
            channel,
            Path.GetFullPath(stateDirectory),
            useAnodeShell ? "--anode-shell" : string.Empty
        };
    }

    /// <summary>Registers or updates the current channel's task. Caller must have approved UAC.</summary>
    internal static string Register(string executable, string channel, string workingDirectory)
    {
        if (!Preconditions.IsElevated())
            throw new UnauthorizedAccessException("Registering the elevated Seat Host task requires the one-time Anode setup approval.");
        string name = TaskName(channel);
        if (string.IsNullOrWhiteSpace(executable) || !Path.IsPathFullyQualified(executable))
            throw new ArgumentException("The Anode executable path must be absolute.", nameof(executable));
        string exe = Path.GetFullPath(executable);
        if (!File.Exists(exe)) throw new FileNotFoundException("The Anode executable was not found.", exe);
        if (string.IsNullOrWhiteSpace(workingDirectory) || !Path.IsPathFullyQualified(workingDirectory))
            throw new ArgumentException("The Anode working directory must be absolute.", nameof(workingDirectory));
        string work = Path.GetFullPath(workingDirectory);
        if (!Directory.Exists(work)) throw new DirectoryNotFoundException(work);

        Type schedulerType = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("The Task Scheduler COM service is not available on this machine.");
        string account = WindowsIdentity.GetCurrent().Name;
        object? scheduler = null, folder = null, definition = null, action = null, registered = null;
        try
        {
            scheduler = Activator.CreateInstance(schedulerType)
                ?? throw new InvalidOperationException("Could not create the Task Scheduler COM object.");
            dynamic service = scheduler;
            service.Connect();
            folder = service.GetFolder("\\");
            dynamic root = folder;
            definition = service.NewTask(0);
            dynamic task = definition;

            task.RegistrationInfo.Author = "Anode";
            task.RegistrationInfo.Description =
                $"Starts the Anode Seat Host in the current child session with the highest available token ({channel}).";
            task.Settings.Enabled = true;
            task.Settings.Hidden = false;
            task.Settings.AllowDemandStart = true;
            task.Settings.DisallowStartIfOnBatteries = false;
            task.Settings.StopIfGoingOnBatteries = false;
            task.Settings.RunOnlyIfIdle = false;
            task.Settings.MultipleInstances = 3;
            task.Settings.ExecutionTimeLimit = "PT0S";

            task.Principal.UserId = account;
            task.Principal.LogonType = TaskLogonInteractiveToken;
            task.Principal.RunLevel = TaskRunLevelHighest;

            action = task.Actions.Create(TaskActionExec);
            dynamic exec = action;
            exec.Path = exe;
            exec.Arguments = BuildActionArguments();
            exec.WorkingDirectory = work;

            registered = root.RegisterTaskDefinition(
                name, definition, TaskCreateOrUpdate, account, null, TaskLogonInteractiveToken, null);
            Log.Info($"registered elevated Seat Host task '{name}' for {account}: {exe}");
            return $"registered per-user task '{name}' for {account} at {exe} (highest available interactive token)";
        }
        finally
        {
            Release(registered); Release(action); Release(definition); Release(folder); Release(scheduler);
        }
    }

    /// <summary>
    /// Starts the already-registered task in the requested child session. This operation
    /// does not register or modify a task, and does not require an elevated daemon.
    /// </summary>
    internal static void Launch(uint sessionId, string executable, string channel, string stateDirectory, bool useAnodeShell)
    {
        if (sessionId == 0 || sessionId > int.MaxValue)
            throw new ArgumentOutOfRangeException(nameof(sessionId), $"Session {sessionId} is not a usable target.");
        string name = TaskName(channel);
        string exe = Path.GetFullPath(executable);
        string[] parameters = BuildRunParameters(channel, stateDirectory, useAnodeShell);

        Type schedulerType = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("The Task Scheduler COM service is not available on this machine.");
        string account = WindowsIdentity.GetCurrent().Name;
        object? scheduler = null, folder = null, registered = null, definition = null;
        object? principal = null, actions = null, action = null, running = null;
        try
        {
            scheduler = Activator.CreateInstance(schedulerType)
                ?? throw new InvalidOperationException("Could not create the Task Scheduler COM object.");
            dynamic service = scheduler;
            service.Connect();
            folder = service.GetFolder("\\");
            dynamic root = folder;

            try { registered = root.GetTask(name); }
            catch (COMException ex) when (IsTaskNotFound(ex))
            {
                throw new InvalidOperationException(
                    $"The elevated Seat Host task '{name}' is not registered for this Anode build. Run 'anode setup' once and approve its administrator prompt to register it.", ex);
            }

            dynamic registeredTask = registered!;
            definition = registeredTask.Definition;
            dynamic taskDefinition = definition;
            principal = taskDefinition.Principal;
            dynamic taskPrincipal = principal;
            int runLevel = Convert.ToInt32(taskPrincipal.RunLevel);
            string taskUser = Convert.ToString(taskPrincipal.UserId) ?? string.Empty;
            if (runLevel != TaskRunLevelHighest
                || !string.Equals(taskUser, account, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"The elevated Seat Host task '{name}' does not belong to {account} with the highest available token. Run 'anode setup' again.");

            actions = taskDefinition.Actions;
            dynamic taskActions = actions;
            action = taskActions.Item(1);
            string taskExecutable = Convert.ToString(((dynamic)action).Path) ?? string.Empty;
            if (!string.Equals(Path.GetFullPath(taskExecutable), exe, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException(
                    $"The elevated Seat Host task '{name}' points to a different Anode executable. Run 'anode setup' from this build to update it.");

            running = registeredTask.RunEx(parameters, TaskRunUseSessionId, checked((int)sessionId), null);
            if (running is null)
                throw new InvalidOperationException("Task Scheduler accepted the Seat Host request but returned no running instance.");

            Log.Info($"started elevated Seat Host task '{name}' in child session {sessionId} (exe {exe})");
        }
        finally
        {
            Release(running); Release(action); Release(actions); Release(principal);
            Release(definition); Release(registered); Release(folder); Release(scheduler);
        }
    }

    /// <summary>Removes this channel's persistent task. Safe to call when it was never registered.</summary>
    internal static bool Remove(string channel)
    {
        string name = TaskName(channel);
        Type schedulerType = Type.GetTypeFromProgID("Schedule.Service")
            ?? throw new InvalidOperationException("The Task Scheduler COM service is not available on this machine.");
        object? scheduler = null, folder = null, registered = null;
        try
        {
            scheduler = Activator.CreateInstance(schedulerType)
                ?? throw new InvalidOperationException("Could not create the Task Scheduler COM object.");
            dynamic service = scheduler;
            service.Connect();
            folder = service.GetFolder("\\");
            dynamic root = folder;
            try { registered = root.GetTask(name); }
            catch (COMException ex) when (IsTaskNotFound(ex))
            {
                Log.Info($"elevated Seat Host task '{name}' was already absent");
                return false;
            }
            root.DeleteTask(name, 0);
            Log.Info($"removed elevated Seat Host task '{name}'");
            return true;
        }
        finally
        {
            Release(registered); Release(folder); Release(scheduler);
        }
    }

    private static bool IsTaskNotFound(COMException exception) =>
        exception.HResult is TaskNotFound or FileNotFound;

    private static void Release(object? value)
    {
        if (value is not null && Marshal.IsComObject(value))
        {
            try { Marshal.FinalReleaseComObject(value); } catch { }
        }
    }
}
