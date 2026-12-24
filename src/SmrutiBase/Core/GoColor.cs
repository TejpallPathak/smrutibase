namespace SmrutiBase;

/// <summary>
/// fatih/color, as PocketBase colours its console output: ANSI colours only when stdout is a terminal, TERM isn't
/// "dumb" and NO_COLOR is empty (color.NoColor).
/// </summary>
internal static class GoColor
{
    public static readonly bool Enabled =
        string.IsNullOrEmpty(Environment.GetEnvironmentVariable("NO_COLOR"))
        && Environment.GetEnvironmentVariable("TERM") != "dumb"
        && !Console.IsOutputRedirected;

    /// <summary>The text between the SGR codes (such as "1;32" for bold green) and the reset, or as it is without colours.</summary>
    public static string Paint(string codes, string text) => Enabled ? $"\u001b[{codes}m{text}\u001b[0m" : text;
}
