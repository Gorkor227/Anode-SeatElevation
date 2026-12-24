using System.ComponentModel;
using System.Diagnostics;
using System.Security.Principal;
using System.Text;
using System.Text.Json.Nodes;
using System.Windows.Forms;
using Anode.Core.Bridge;
using Anode.Core.Session;
using Anode.Core.Util;

namespace Anode.Core.Launch;

/// <summary>
/// Brokers one explicitly requested, user-approved elevated app launch from the
/// parent desktop into the current Anode child session. The daemon stays unelevated;
/// the Seat Host normally already runs with the account's highest available token.
/// </summary>
internal static class ElevatedProgramLauncher
{
    private const int MaxHelperCommandLine = 32_000;
    private const int ParentWaitMs = 170_000;
    private const int HelperWaitMs = 45_000;

    internal static string? ValidateTarget(string? path, string? workingDirectory, IReadOnlyList<string>? arguments)
    {
        if (string.IsNullOrWhiteSpace(path)) return "An elevated launch requires an executable path.";
        if (path.IndexOf('\0') >= 0) return "The executable path contains a null character.";
        if (!Path.IsPathFullyQualified(path)) return "The executable path must be absolute.";
        if (!string.Equals(Path.GetExtension(path), ".exe", StringComparison.OrdinalIgnoreCase))
            return "Elevated launch accepts an .exe file only; shortcuts and documents are not supported.";

        string fullPath;
        try { fullPath = Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        { return $"The executable path is invalid: {ex.Message}"; }

        if (!File.Exists(fullPath)) return $"The executable does not exist: {fullPath}";

        if (string.IsNullOrWhiteSpace(workingDirectory) || workingDirectory.IndexOf('\0') >= 0
            || !Path.IsPathFullyQualified(workingDirectory))
            return "The working directory must be an existing absolute directory.";
        string fullWorkingDirectory;
        try { fullWorkingDirectory = Path.GetFullPath(workingDirectory); }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        { return $"The working directory is invalid: {ex.Message}"; }
        if (!Directory.Exists(fullWorkingDirectory))
            return $"The working directory does not exist: {fullWorkingDirectory}";

        arguments ??= Array.Empty<string>();
        if (arguments.Count > 256) return "An elevated launch accepts at most 256 arguments.";
        if (arguments.Any(argument => argument is null || argument.IndexOf('\0') >= 0 || argument.Length > 8_000))
            return "An elevated launch argument is null, contains a null character, or is longer than 8,000 characters.";

        int commandLength = fullPath.Length + 1
            + arguments.Sum(argument => DaemonLauncher.Quote(argument).Length + 1);
        if (commandLength > 24_000) return "The executable and arguments exceed the Windows command-line limit.";
        return null;
    }

    internal static string EncodePayload(uint session, string user, string path, string workingDirectory, IReadOnlyList<string> arguments)
    {
        if (session == 0 || session == uint.MaxValue) throw new ArgumentOutOfRangeException(nameof(session));
        if (string.IsNullOrWhiteSpace(user)) throw new ArgumentException("A Windows account name is required.", nameof(user));

        var payload = new JsonObject
        {
            ["session"] = checked((int)session),
            ["user"] = user,
            ["path"] = path,
            ["cwd"] = workingDirectory,
            ["args"] = new JsonArray(arguments.Select(argument => (JsonNode?)JsonValue.Create(argument)).ToArray())
        };
        string json = payload.ToJsonString();
        if (Encoding.UTF8.GetByteCount(json) > 22_000)
            throw new ArgumentException("The elevated launch request is too large.");
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(json));
    }

    internal static JsonObject DecodePayload(string encoded)
    {
        if (string.IsNullOrWhiteSpace(encoded) || encoded.Length > 30_000)
            throw new ArgumentException("The elevated launch payload is missing or too large.");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(encoded); }
        catch (FormatException) { throw new ArgumentException("The elevated launch payload is not valid Base64."); }
        if (bytes.Length > 22_000) throw new ArgumentException("The elevated launch payload is too large.");
        return JsonNode.Parse(Encoding.UTF8.GetString(bytes)) as JsonObject
            ?? throw new ArgumentException("The elevated launch payload must be a JSON object.");
    }

    internal static string BuildHelperCommandLine(string encodedPayload, string channel, string stateDirectory)
    {
        string[] arguments = { "--channel", channel, "__launch-elevated", encodedPayload, "--state-dir", stateDirectory };
        string commandLine = string.Join(" ", arguments.Select(DaemonLauncher.Quote));
        if (commandLine.Length > MaxHelperCommandLine)
            throw new ArgumentException("The elevated helper command line exceeds the Windows limit.");
        return commandLine;
    }

    internal static string BuildTargetCommandLine(IReadOnlyList<string> arguments) =>
        string.Join(" ", arguments.Select(DaemonLauncher.Quote));

    internal static string? ValidateHelperIdentity(int targetSession, string targetUser, uint currentSession,
        uint? currentChildSession, string currentUser, bool elevated)
    {
        if (!elevated) return "The Anode elevated-launch helper did not receive an elevated Windows token.";
        if (targetSession <= 0 || targetSession == currentSession)
            return "Refusing to launch an elevated application in the helper's own session.";
        if (currentChildSession is null || currentChildSession.Value != (uint)targetSession)
            return "The requested target is no longer Anode's current child session.";
        if (!string.Equals(targetUser, currentUser, StringComparison.OrdinalIgnoreCase))
            return "The UAC prompt used a different Windows account. Elevated launch requires the same administrator account that owns the Anode seat.";
        return null;
    }

    /// <summary>Called by the unelevated daemon in the parent session after validating the current seat.</summary>
    internal static JsonObject LaunchForSeat(uint session, string path, string[] arguments, string workingDirectory)
    {
        if (session == 0 || session == uint.MaxValue || session == ChildSession.CurrentSessionId())
            return JsonLine.Fail("Refusing to launch an elevated application outside Anode's child session.");
        if (ChildSession.TryGetId() != session)
            return JsonLine.Fail("The Anode seat session changed; check anode status and try again.");

        if (ValidateTarget(path, workingDirectory, arguments) is { } invalid)
            return JsonLine.Fail(invalid);
        if (!File.Exists(Env.ExecutablePath))
            return JsonLine.Fail("Could not find the Anode executable to start its elevated helper.");

        string user = WindowsIdentity.GetCurrent().Name;
        string payload;
        string helperArguments;
        try
        {
            payload = EncodePayload(session, user, Path.GetFullPath(path), Path.GetFullPath(workingDirectory), arguments);
            helperArguments = BuildHelperCommandLine(payload, Env.Channel, Env.StateDirectory);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or OverflowException)
        {
            return JsonLine.Fail(ex.Message);
        }

        return RunOnSta(() =>
        {
            string displayPath = path.Replace('\r', ' ').Replace('\n', ' ');
            string displayArguments = BuildTargetCommandLine(arguments).Replace('\r', ' ').Replace('\n', ' ');
            string message = $"Anode is being asked to start this program as an administrator inside the Anode seat (session {session}):\n\n"
                + displayPath
                + (displayArguments.Length == 0 ? "" : "\n\nArguments: " + displayArguments)
                + "\n\nChoose Yes to continue. Windows will then show its separate UAC approval prompt. Choosing No or cancelling UAC starts nothing.";
            var choice = MessageBox.Show(message, "Anode — confirm elevated launch",
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning, MessageBoxDefaultButton.Button2);
            if (choice != DialogResult.Yes)
                return JsonLine.Fail("Elevated launch was cancelled; no program was started.");

            var start = new ProcessStartInfo
            {
                FileName = Env.ExecutablePath,
                Arguments = helperArguments,
                WorkingDirectory = AppContext.BaseDirectory,
                UseShellExecute = true,
                Verb = "runas"
            };

            try
            {
                using var helper = Process.Start(start);
                if (helper is null) return JsonLine.Fail("Windows did not start the Anode elevated helper.");
                if (!helper.WaitForExit(HelperWaitMs))
                {
                    Log.Warn($"elevated helper is still running for {path} in session {session}");
                    return JsonLine.Ok(new JsonObject
                    {
                        ["path"] = path, ["session"] = (int)session, ["elevated"] = true, ["pending"] = true,
                        ["summary"] = "The elevated helper has not finished yet. Do not submit the launch again; check the Anode seat after the UAC prompt is answered."
                    });
                }
                if (helper.ExitCode != 0)
                    return JsonLine.Fail($"The Anode elevated helper exited with code {helper.ExitCode}. See the Anode log for details.");

                Log.Info($"user-approved elevated launch submitted: {path} in seat session {session}");
                return JsonLine.Ok(new JsonObject
                {
                    ["path"] = path, ["session"] = (int)session, ["elevated"] = true,
                    ["summary"] = $"Started {Path.GetFileName(path)} with administrator rights in Anode seat session {session}."
                });
            }
            catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
            {
                Log.Info($"UAC approval cancelled for elevated launch: {path}");
                return JsonLine.Fail("Windows administrator approval was cancelled; no program was started.");
            }
            catch (Exception ex)
            {
                Log.Error($"could not start the elevated helper for {path}", ex);
                return JsonLine.Fail($"Could not start the elevated helper: {ex.Message}");
            }
        });
    }

    /// <summary>Internal one-shot role, run only after Windows has granted Anode an elevated token.</summary>
    internal static int RunHelper(string[] args)
    {
        Log.SetRole("elevated-launch");
        try
        {
            if (args.Length == 0) throw new ArgumentException("The elevated helper payload is missing.");
            JsonObject payload = DecodePayload(args[0]);
            int session = payload.Int("session") ?? 0;
            string user = payload.Str("user") ?? "";
            string path = payload.Str("path") ?? "";
            string cwd = payload.Str("cwd") ?? "";
            if (payload["args"] is not JsonArray rawArguments)
                throw new ArgumentException("The elevated helper arguments are missing.");
            string[] arguments = rawArguments.Select(node =>
                node is JsonValue value && value.TryGetValue<string>(out string? argument)
                    ? argument
                    : throw new ArgumentException("Every elevated launch argument must be a string.")).ToArray();

            string currentUser = WindowsIdentity.GetCurrent().Name;
            string? identityProblem = ValidateHelperIdentity(session, user, ChildSession.CurrentSessionId(),
                ChildSession.TryGetId(), currentUser, Preconditions.IsElevated());
            if (identityProblem is not null) throw new InvalidOperationException(identityProblem);
            if (ValidateTarget(path, cwd, arguments) is { } invalid) throw new ArgumentException(invalid);

            SeatLauncher.LaunchInSession((uint)session, Path.GetFullPath(path),
                BuildTargetCommandLine(arguments), Path.GetFullPath(cwd), elevated: true,
                purpose: "user-approved elevated application launch");
            Log.Info($"elevated target launched in seat session {session}: {path}");
            return 0;
        }
        catch (Exception ex)
        {
            Log.Error("elevated helper refused or failed to launch the requested program", ex);
            return 1;
        }
    }

    private static JsonObject RunOnSta(Func<JsonObject> action)
    {
        var completion = new TaskCompletionSource<JsonObject>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try { completion.TrySetResult(action()); }
            catch (Exception ex)
            {
                Log.Error("elevated launch UI failed", ex);
                completion.TrySetResult(JsonLine.Fail($"Elevated launch failed: {ex.Message}"));
            }
        })
        {
            IsBackground = true,
            Name = "Anode elevated launch consent"
        };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();

        if (!completion.Task.Wait(ParentWaitMs))
        {
            Log.Warn("elevated launch consent is still pending after the client wait window");
            return JsonLine.Ok(new JsonObject
            {
                ["pending"] = true,
                ["summary"] = "The confirmation or UAC prompt is still open. Answer it, then check the Anode seat before trying again."
            });
        }
        return completion.Task.GetAwaiter().GetResult();
    }
}
