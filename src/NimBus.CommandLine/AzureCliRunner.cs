using System.Diagnostics.CodeAnalysis;
using System.Text.Json;

namespace NimBus.CommandLine;

#pragma warning disable CA1068 // Preserve the established AzureCliRunner method order.
internal interface IAzureCliRunner
{
    Task EnsureLoggedInAsync(CancellationToken cancellationToken);

    Task EnsureExtensionAsync(string extensionName, CancellationToken cancellationToken);

    Task EnsureSuccessAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        string failureMessage);

    Task EnsureSuccessAsync(
        IReadOnlyList<string> arguments,
        string? workingDirectory,
        CancellationToken cancellationToken,
        string failureMessage);

    Task<string> CaptureValueAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        string failureMessage);

    Task<JsonDocument> CaptureJsonAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        string failureMessage);

    Task<ProcessResult> TryRunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken);
}
#pragma warning restore CA1068

internal sealed class AzureCliRunner : IAzureCliRunner
{
    private static readonly string[] AccountShowArguments = ["account", "show"];

    private readonly IProcessRunner _processRunner;

    public AzureCliRunner()
        : this(new ProcessRunner())
    {
    }

    internal AzureCliRunner(IProcessRunner processRunner)
    {
        _processRunner = processRunner ?? throw new ArgumentNullException(nameof(processRunner));
    }

    public async Task EnsureLoggedInAsync(CancellationToken cancellationToken)
    {
        var result = await RunAzAsync(
            AccountShowArguments,
            cancellationToken,
            throwOnFailure: false,
            echoStandardOutput: false).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new CommandException("Azure CLI is not logged in. Run 'az login' first.");
        }
    }

    public Task EnsureExtensionAsync(string extensionName, CancellationToken cancellationToken) =>
        EnsureSuccessAsync(
            new[] { "extension", "add", "--name", extensionName, "--upgrade" },
            cancellationToken,
            $"Failed to install or update Azure CLI extension '{extensionName}'.");

    public Task EnsureSuccessAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage) =>
        EnsureSuccessAsync(arguments, workingDirectory: null, cancellationToken, failureMessage);

    public async Task EnsureSuccessAsync(IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken cancellationToken, string failureMessage)
    {
        var result = await RunAzAsync(
            arguments,
            cancellationToken,
            workingDirectory: workingDirectory,
            throwOnFailure: false).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new CommandException($"{failureMessage}{Environment.NewLine}{result.StandardError}");
        }
    }

    public Task<string> CaptureValueAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage) =>
        CaptureValueAsync(arguments, workingDirectory: null, cancellationToken, failureMessage);

    [SuppressMessage("Design", "CA1068:CancellationToken parameters must come last", Justification = "Every IAzureCliRunner method takes the cancellation token before the failure message; this overload keeps that order.")]
    public async Task<string> CaptureValueAsync(IReadOnlyList<string> arguments, string? workingDirectory, CancellationToken cancellationToken, string failureMessage)
    {
        var result = await RunAzAsync(
            arguments,
            cancellationToken,
            workingDirectory: workingDirectory,
            throwOnFailure: false,
            echoStandardOutput: false).ConfigureAwait(false);
        if (!result.Succeeded)
        {
            throw new CommandException($"{failureMessage}{Environment.NewLine}{result.StandardError}");
        }

        return result.StandardOutput.Trim();
    }

    public async Task<JsonDocument> CaptureJsonAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken, string failureMessage)
    {
        var payload = await CaptureValueAsync(arguments, cancellationToken, failureMessage).ConfigureAwait(false);
        return JsonDocument.Parse(payload);
    }

    // Callers handle a failure themselves (often an expected one, like a show call that
    // probes for a resource a fresh deployment lacks), so az's stderr is kept on the
    // result rather than printed as an alarming "ERROR: (ResourceNotFound)".
    public Task<ProcessResult> TryRunAsync(IReadOnlyList<string> arguments, CancellationToken cancellationToken) =>
        RunAzAsync(arguments, cancellationToken, throwOnFailure: false, echoStandardOutput: false, echoStandardError: false);

    private async Task<ProcessResult> RunAzAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        string? workingDirectory = null,
        bool throwOnFailure = true,
        bool echoStandardOutput = true,
        bool echoStandardError = true)
    {
        var allArguments = new List<string>(arguments.Count + 1);
        allArguments.AddRange(arguments);
        allArguments.Add("--only-show-errors");

        var (fileName, processArguments) = ResolveProcessCommand(allArguments);

        var result = await _processRunner.RunAsync(
            fileName,
            processArguments,
            workingDirectory,
            echoStandardOutput,
            echoStandardError,
            cancellationToken).ConfigureAwait(false);
        if (throwOnFailure && !result.Succeeded)
        {
            throw new CommandException(result.StandardError);
        }

        return result;
    }

    internal static (string FileName, IReadOnlyList<string> Arguments) ResolveProcessCommand(IReadOnlyList<string> allArguments)
    {
        if (OperatingSystem.IsWindows())
        {
            return ("cmd.exe", new[] { "/d", "/c", BuildWindowsCommand(allArguments) });
        }

        return ("az", allArguments);
    }

    internal static string BuildWindowsCommand(IReadOnlyList<string> arguments)
    {
        // cmd.exe ends a command at a line break, quoted or not: az would get the argument cut
        // short and fail on something unrelated, or run without the arguments after it.
        for (var index = 0; index < arguments.Count; index++)
        {
            if (arguments[index].AsSpan().IndexOfAny('\r', '\n') >= 0)
            {
                throw new CommandException(
                    $"Cannot run 'az {string.Join(' ', arguments.Take(3).TakeWhile(IsCommandWord))}': {DescribeArgument(arguments, index)} contains a line break, " +
                    "and on Windows the command line ends at one. Nothing was run. Remove the line break if the value is one you passed; otherwise this is a defect in nb.");
            }
        }

        return $"az.cmd {string.Join(" ", arguments.Select(QuoteWindowsCommandArgument))}";
    }

    private static bool IsCommandWord(string argument) =>
        argument.Length > 0 && argument.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch == '-') && !argument.StartsWith('-');

    private static bool IsParameterName(string name) =>
        name.All(static ch => char.IsAsciiLetterOrDigit(ch) || ch is '_' or '-' or '.');

    // Names the argument without its value, which may be a secret.
    private static string DescribeArgument(IReadOnlyList<string> arguments, int index)
    {
        var argument = arguments[index];
        var separator = argument.IndexOf('=', StringComparison.Ordinal);
        if (separator > 0 && IsParameterName(argument[..separator]))
        {
            return $"the value of '{argument[..separator]}'";
        }

        return index > 0 && arguments[index - 1].StartsWith('-')
            ? $"the value of '{arguments[index - 1]}'"
            : FormattableString.Invariant($"argument {index + 1}");
    }

    private static string QuoteWindowsCommandArgument(string argument)
    {
        if (argument.Length == 0)
        {
            return "\"\"";
        }

        if (!RequiresWindowsCommandQuoting(argument))
        {
            return argument;
        }

        return $"\"{argument.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    }

    private static bool RequiresWindowsCommandQuoting(string argument) =>
        argument.Any(static ch => char.IsWhiteSpace(ch) || "\"&|<>^()%!".Contains(ch, StringComparison.Ordinal));
}
