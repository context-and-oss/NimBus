using McMaster.Extensions.CommandLineUtils;
using Spectre.Console;

namespace NimBus.CommandLine;

/// <summary>
/// The confirmation prompt of the destructive commands, with <c>-y|--yes</c> to skip it. Without
/// <c>--yes</c>, a command whose input is not interactive is refused up front instead of hanging
/// on, or failing inside, a prompt no one can answer.
/// </summary>
internal static class Confirmation
{
    /// <summary>The template of the option that skips the prompt.</summary>
    public const string YesTemplate = "-y|--yes";

    /// <summary>
    /// Whether a prompt can be answered: input is not redirected and the console is interactive.
    /// Tests replace it.
    /// </summary>
    internal static Func<bool> IsInteractive { get; set; } = DetectInteractive;

    /// <summary>Adds <c>-y|--yes</c> to <paramref name="command"/>.</summary>
    public static CommandOption AddYesOption(CommandLineApplication command) =>
        command.Option(YesTemplate, "Answer yes to the confirmation prompt, for scripts and pipelines", CommandOptionType.NoValue);

    /// <summary>
    /// Returns why <paramref name="commandName"/> can't run, or <c>null</c> when it can: with
    /// <c>--yes</c>, or when the prompt can be answered.
    /// </summary>
    public static string? Refusal(string commandName, bool assumeYes) =>
        assumeYes || IsInteractive()
            ? null
            : $"'{commandName}' asks for confirmation, but input is not interactive. Pass --yes (-y) to run it without prompting.";

    /// <summary>
    /// Asks <paramref name="prompt"/>, or returns <c>true</c> at once with <c>--yes</c>.
    /// </summary>
    /// <exception cref="CommandException">The prompt can't be answered and <c>--yes</c> wasn't passed.</exception>
    public static bool Confirm(string commandName, string prompt, bool assumeYes)
    {
        var refusal = Refusal(commandName, assumeYes);
        if (refusal is not null)
        {
            throw new CommandException(refusal);
        }

        return assumeYes || AnsiConsole.Confirm(prompt);
    }

    private static bool DetectInteractive() =>
        !Console.IsInputRedirected && AnsiConsole.Profile.Capabilities.Interactive;
}
