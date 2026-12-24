namespace Anode.Cli;

/// <summary>Checks that the native Windows desktop stays the default and the custom shell is opt-in.</summary>
internal static class NativeExplorerChecks
{
    private static void Require(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }

    public static string Configuration()
    {
        Require(!Cli.UsesAnodeShell(Array.Empty<string>()),
            "the custom Anode Shell must not replace the native Explorer desktop by default");
        Require(!Cli.UsesAnodeShell(new[] { "--native-shell" }),
            "--native-shell must remain a compatibility flag for the native Explorer default");
        Require(Cli.UsesAnodeShell(new[] { "--anode-shell" }),
            "the explicit --anode-shell option did not select the alternative desktop");

        return "native Windows Explorer is the default Seat desktop; the custom Anode Shell is opt-in";
    }
}
