using Spectre.Console;

namespace NimBus.CommandLine;

/// <summary>The process exit codes of <c>nb</c> (documented in <c>docs/cli.md</c>).</summary>
internal static class ExitCodes
{
    /// <summary>The command did what it was asked, or found nothing to do.</summary>
    public const int Success = 0;

    /// <summary>The command did not run: invalid arguments, a missing connection, a confirmation
    /// that can't be asked, or an error outside the per-item loop.</summary>
    public const int Error = 1;

    /// <summary>A bulk command ran to the end, but one or more items failed.</summary>
    public const int PartialFailure = 2;
}

/// <summary>
/// Tallies a bulk command's items. Each item runs through <c>RunAsync</c>, which records a
/// failure and lets the command go on to the next item instead of stopping or exiting 0.
/// </summary>
internal sealed class BulkOutcome
{
    private readonly string _items;

    /// <param name="items">The plural noun the summary uses, e.g. <c>"deletions"</c>.</param>
    public BulkOutcome(string items)
    {
        _items = items;
    }

    /// <summary>Items that succeeded.</summary>
    public int Succeeded { get; private set; }

    /// <summary>Items that failed.</summary>
    public int Failed { get; private set; }

    /// <summary>Items deliberately left unchanged (not attempted), such as an event that blocks its session.</summary>
    public int Kept { get; private set; }

    /// <summary>Items attempted: succeeded plus failed.</summary>
    public int Attempted => Succeeded + Failed;

    /// <summary><see cref="ExitCodes.PartialFailure"/> when any item failed, otherwise <see cref="ExitCodes.Success"/>.</summary>
    public int ExitCode => Failed > 0 ? ExitCodes.PartialFailure : ExitCodes.Success;

    /// <summary>Records an item that succeeded.</summary>
    public void Succeed() => Succeeded++;

    /// <summary>Records an item left unchanged on purpose.</summary>
    public void Keep() => Kept++;

    /// <summary>Records <paramref name="count"/> failed items and prints why.</summary>
    public void Fail(string item, string reason, int count = 1)
    {
        Failed += count;
        AnsiConsole.MarkupLine($"[red]Failed: {item.EscapeMarkup()}: {reason.EscapeMarkup()}[/]");
    }

    /// <summary>
    /// Runs one item. An exception, or a <c>false</c> result, records a failure; the caller then
    /// carries on with the next item.
    /// </summary>
    /// <param name="item">What the item is, for the failure line, e.g. <c>"delete event evt-1"</c>.</param>
    /// <param name="action">The item's work; returns <c>false</c> when the target reports it did nothing.</param>
    /// <returns><c>true</c> when the item succeeded.</returns>
    public async Task<bool> RunAsync(string item, Func<Task<bool>> action)
    {
        bool done;
        try
        {
            done = await action().ConfigureAwait(false);
        }
#pragma warning disable CA1031 // One item's failure must not stop the rest; it is counted and reported.
        catch (Exception ex)
#pragma warning restore CA1031
        {
            Fail(item, ex.Message);
            return false;
        }

        if (!done)
        {
            Fail(item, "the store reported that nothing was changed");
            return false;
        }

        Succeed();
        return true;
    }

    /// <summary>Runs one item that has no result of its own; only an exception records a failure.</summary>
    public Task<bool> RunAsync(string item, Func<Task> action) =>
        RunAsync(item, async () =>
        {
            await action().ConfigureAwait(false);
            return true;
        });

    /// <summary>Prints the final <c>N of M &lt;items&gt; failed.</c> line.</summary>
    public void WriteSummary()
    {
        var colour = Failed > 0 ? "red" : "green";
        var kept = Kept > 0 ? $" {Kept} left unchanged." : string.Empty;
        AnsiConsole.MarkupLine($"[{colour}]{Failed} of {Attempted} {_items.EscapeMarkup()} failed.[/]{kept}");
    }
}
