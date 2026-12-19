namespace AudioQualityChecker.CLI;

partial class Program
{
    internal static string ContextHelpText(string context, string fixedActions = "")
    {
        var contexts = context is KeyBindings.Browser or KeyBindings.Search ? new[] { context, KeyBindings.Files } : new[] { context };
        return "Esc / Ctrl+C: back or cancel\n" + fixedActions + "\n"
            + string.Join('\n', KeyBindings.Actions.Where(a => contexts.Contains(a.Context))
                .Select(a => KeyBindings.Describe(a.Id) + ": " + a.Label));
    }

    static void ShowContextHelp(string context, string fixedActions = "") => ShowText(context + " help", ContextHelpText(context, fixedActions));

    internal static string ShortFooter(int width, string helpAction, string primary, string exit = "Esc back")
    {
        string help = KeyBindings.Hint(helpAction) + " help";
        string full = Symbols(" " + help + " · " + exit + " · " + primary);
        return TerminalFrame.VisibleLength(full) <= width ? full : TerminalFrame.Clip(Symbols(" " + help + " · " + exit), width);
    }
}
