#pragma warning disable CA1707, CA2007
using McMaster.Extensions.CommandLineUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// <c>nb endpoint purge</c> and <c>nb endpoint topics removeDeprecated</c> ask for confirmation.
/// <c>-y|--yes</c> skips the prompt for automation. Without it, a command whose input is not
/// interactive is refused up front with exit code 1, instead of hanging on a prompt no one can
/// answer or failing with a Spectre error.
/// </summary>
[DoNotParallelize]
[TestClass]
public sealed class ConfirmationTests
{
    private Func<bool> _original = null!;

    [TestInitialize]
    public void Save() => _original = Confirmation.IsInteractive;

    [TestCleanup]
    public void Restore() => Confirmation.IsInteractive = _original;

    [TestMethod]
    public void Yes_needs_no_prompt_even_without_a_terminal()
    {
        Confirmation.IsInteractive = () => false;

        Assert.IsNull(Confirmation.Refusal("nb endpoint purge", assumeYes: true));
        Assert.IsTrue(Confirmation.Confirm("nb endpoint purge", "Purge?", assumeYes: true));
    }

    [TestMethod]
    public void Non_interactive_input_without_yes_is_refused_with_a_hint()
    {
        Confirmation.IsInteractive = () => false;

        var refusal = Confirmation.Refusal("nb endpoint purge", assumeYes: false);

        Assert.IsNotNull(refusal);
        StringAssert.Contains(refusal, "nb endpoint purge", StringComparison.Ordinal);
        StringAssert.Contains(refusal, "--yes", StringComparison.Ordinal);
        Assert.ThrowsExactly<CommandException>(() => Confirmation.Confirm("nb endpoint purge", "Purge?", assumeYes: false));
    }

    [TestMethod]
    public void Interactive_input_without_yes_may_prompt()
    {
        Confirmation.IsInteractive = () => true;

        Assert.IsNull(Confirmation.Refusal("nb endpoint purge", assumeYes: false));
    }

    [TestMethod]
    [DataRow("endpoint", "purge", "crm")]
    [DataRow("endpoint", "topics", "removeDeprecated", "crm")]
    public async Task Command_refuses_non_interactive_input_before_connecting(params string[] args)
    {
        Confirmation.IsInteractive = () => false;
        using var app = CliApplicationFactory.Create();

        // No connection string is given: the refusal comes first, so nothing tries to connect.
        var (exitCode, error) = await RunCapturingError(app, args);

        Assert.AreEqual(ExitCodes.Error, exitCode);
        StringAssert.Contains(error, "Pass --yes (-y)", StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("--yes")]
    [DataRow("-y")]
    public async Task Purge_accepts_yes_and_goes_on_to_validate_its_arguments(string yes)
    {
        Confirmation.IsInteractive = () => false;
        using var app = CliApplicationFactory.Create();

        var (exitCode, error) = await RunCapturingError(app, ["endpoint", "purge", "crm", yes, "--state", "bogus"]);

        Assert.AreEqual(ExitCodes.Error, exitCode);
        StringAssert.Contains(error, "Invalid state 'bogus'", StringComparison.Ordinal);
        Assert.DoesNotContain("Pass --yes", error);
    }

    [TestMethod]
    public async Task Remove_deprecated_with_yes_gets_past_the_confirmation_gate()
    {
        Confirmation.IsInteractive = () => false;
        using var app = CliApplicationFactory.Create();

        // An empty connection string fails at connect time, which is after the gate.
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            app.ExecuteAsync(["endpoint", "topics", "removeDeprecated", "crm", "--yes", "--sb-connection-string", " "]));

        StringAssert.Contains(error.Message, "Service Bus connection is required", StringComparison.Ordinal);
    }

    private static async Task<(int ExitCode, string Error)> RunCapturingError(CommandLineApplication app, string[] args)
    {
        var original = Console.Error;
        using var writer = new StringWriter();
        Console.SetError(writer);
        try
        {
            var exitCode = await app.ExecuteAsync(args);
            return (exitCode, writer.ToString());
        }
        finally
        {
            Console.SetError(original);
        }
    }
}
