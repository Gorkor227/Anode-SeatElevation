using Anode.Core.Bridge;
using Anode.Core.Launch;

namespace Anode.Cli;

/// <summary>Tests the elevated-launch request format and trust checks without showing UAC or starting a process.</summary>
internal static class ElevatedLaunchChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static string PayloadAndValidation()
    {
        string folder = Path.Combine(Path.GetTempPath(), "anode-elevated-check-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(folder);
        string executable = Path.Combine(folder, "sample.exe");
        File.WriteAllBytes(executable, Array.Empty<byte>());
        try
        {
            const string user = @"MACHINE\tester";
            string[] arguments = { "--profile", "two words", "quote\"inside", @"C:\trailing\" };
            string encoded = ElevatedProgramLauncher.EncodePayload(5, user, executable, folder, arguments);
            var decoded = ElevatedProgramLauncher.DecodePayload(encoded);
            Require(decoded.Int("session") == 5 && decoded.Str("user") == user
                && decoded.Str("path") == executable && decoded.Str("cwd") == folder,
                "the helper payload did not preserve its session, user or paths");
            var decodedArguments = (decoded["args"] as System.Text.Json.Nodes.JsonArray)!
                .Select(value => value!.GetValue<string>()).ToArray();
            Require(decodedArguments.SequenceEqual(arguments), "the helper payload changed an argument");

            Require(ElevatedProgramLauncher.ValidateTarget(executable, folder, arguments) is null,
                "a valid .exe request was rejected");
            Require(ElevatedProgramLauncher.ValidateTarget(Path.ChangeExtension(executable, ".txt"), folder, arguments) is not null,
                "a non-executable target was accepted");
            Require(ElevatedProgramLauncher.ValidateTarget(executable, Path.Combine(folder, "missing"), arguments) is not null,
                "a missing working directory was accepted");
            Require(ElevatedProgramLauncher.ValidateTarget(executable, folder, new[] { "bad\0argument" }) is not null,
                "an argument containing a null character was accepted");

            Require(ElevatedProgramLauncher.ValidateHelperIdentity(5, user, 1, 5, user, true) is null,
                "the correct elevated helper identity was rejected");
            Require(ElevatedProgramLauncher.ValidateHelperIdentity(5, user, 1, 4, user, true) is not null,
                "a stale child-session id was accepted");
            Require(ElevatedProgramLauncher.ValidateHelperIdentity(1, user, 1, 5, user, true) is not null,
                "the parent session was accepted as the target");
            Require(ElevatedProgramLauncher.ValidateHelperIdentity(5, user, 1, 5, @"MACHINE\other", true) is not null,
                "a helper running as a different account was accepted");
            Require(ElevatedProgramLauncher.ValidateHelperIdentity(5, user, 1, 5, user, false) is not null,
                "a non-elevated helper was accepted");

            string stateDirectory = Path.Combine(folder, "state directory");
            string helperCommand = ElevatedProgramLauncher.BuildHelperCommandLine(encoded, "main", stateDirectory);
            string expectedHelperCommand = string.Join(" ", new[]
            {
                "--channel", "main", "__launch-elevated", encoded, "--state-dir", stateDirectory
            }.Select(DaemonLauncher.Quote));
            Require(string.Equals(helperCommand, expectedHelperCommand, StringComparison.Ordinal)
                && helperCommand.Contains(DaemonLauncher.Quote(stateDirectory), StringComparison.Ordinal)
                && helperCommand.Contains("__launch-elevated", StringComparison.Ordinal),
                "the one-shot helper command line lost its payload, argument order or fully quoted state directory");
            string targetCommand = ElevatedProgramLauncher.BuildTargetCommandLine(arguments);
            Require(targetCommand.Contains("\"two words\"", StringComparison.Ordinal)
                && targetCommand.Contains("quote\\\"inside", StringComparison.Ordinal),
                "Windows argument quoting did not preserve spaces and embedded quotes");

            bool malformedRejected = false;
            try { ElevatedProgramLauncher.DecodePayload("not-base64"); }
            catch (ArgumentException) { malformedRejected = true; }
            Require(malformedRejected, "a malformed helper payload was accepted");

            return "payload round-trip, executable/argument checks, child-session and account binding, helper/target quoting";
        }
        finally
        {
            try { Directory.Delete(folder, recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
