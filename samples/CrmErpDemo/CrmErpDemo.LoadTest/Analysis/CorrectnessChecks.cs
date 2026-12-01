using System.Globalization;
using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Analysis;

/// <summary>One correctness check and its outcome.</summary>
internal sealed record CheckResult(string Name, bool Passed, string Detail);

/// <summary>What the checks need, read after the run has drained.</summary>
/// <param name="Accepted">Requests crm-api accepted (201).</param>
/// <param name="Crm">crm-api's view of the run, or null when it could not be read.</param>
/// <param name="Erp">erp-api's view of the run, or null when it could not be read.</param>
/// <param name="NewBrokerDeadLetters">Messages dead-lettered on the broker during the run, or null when the broker could not be read at the end.</param>
/// <param name="NewMonitorDeadLetters">Messages the Monitor feed recorded as dead-lettered during the run, or null without a fresh read at the end.</param>
/// <param name="NewFailed">Messages the Monitor feed recorded as Failed during the run, or null without a fresh read at the end.</param>
/// <param name="ExpectedFailed">Failures the scenario injected on purpose (0 outside the failure scenarios).</param>
/// <param name="Drained">True when every queue and the outbox emptied before the drain timeout.</param>
/// <param name="NewParkedOutbox">
/// Outbox rows the dispatcher parked during the run, or null when the outbox could not be read at the end.
/// </param>
/// <param name="FailedRequests">Requests that failed or were never sent.</param>
/// <param name="EveryRequestMustBeAccepted">True for smoke, which asks whether the target works at all.</param>
/// <param name="UnjudgedSteps">Steps the stop rule could not judge for want of evidence, each with its reasons.</param>
internal sealed record CorrectnessInput(
    long Accepted, CrmRunReport? Crm, ErpRunReport? Erp, long? NewBrokerDeadLetters, long? NewMonitorDeadLetters,
    long? NewFailed, long ExpectedFailed, bool Drained, long? NewParkedOutbox,
    long FailedRequests = 0, bool EveryRequestMustBeAccepted = false, IReadOnlyList<string>? UnjudgedSteps = null);

/// <summary>crm-api's links set against erp-api's customers, account by account.</summary>
/// <param name="Accounts">CRM accounts in the run.</param>
/// <param name="Customers">ERP customers in the run.</param>
/// <param name="WithoutExactlyOne">CRM accounts with no ERP customer, or with more than one.</param>
/// <param name="LinkedElsewhere">CRM accounts whose link is not the one ERP customer that names them.</param>
/// <param name="OutsideTheRun">ERP customers that name no CRM account, or one that is not in the run.</param>
/// <param name="Examples">The first few disagreements, for the report.</param>
internal sealed record LinkComparison(
    int Accounts, int Customers, int WithoutExactlyOne, int LinkedElsewhere, int OutsideTheRun, IReadOnlyList<string> Examples)
{
    /// <summary>True when every CRM account is linked to the one ERP customer that names it, and no customer is left over.</summary>
    public bool Matches => WithoutExactlyOne == 0 && LinkedElsewhere == 0 && OutsideTheRun == 0;
}

/// <summary>
/// The checks every report carries (plan Decision 5): load that loses or duplicates messages is not
/// capacity.
/// </summary>
internal static class CorrectnessChecks
{
    /// <summary>Runs every check.</summary>
    public static IReadOnlyList<CheckResult> Evaluate(CorrectnessInput input)
    {
        ArgumentNullException.ThrowIfNull(input);
        // A run that created nothing leaves every count below at zero, and zero equals zero: without
        // this check a target that refused every request would pass.
        var requests = string.Create(CultureInfo.InvariantCulture, $"accepted {input.Accepted}, failed {input.FailedRequests}");
        var checks = new List<CheckResult>
        {
            input.EveryRequestMustBeAccepted
                ? new("crm-api accepted every request", input.Accepted > 0 && input.FailedRequests == 0, requests)
                : new("crm-api accepted requests", input.Accepted > 0, requests),
            new("drained", input.Drained,
                input.Drained ? "every subscription and the outbox emptied" : "a subscription or the outbox still held messages at the drain timeout, or could not be read"),
        };

        if (input.Crm is { } crm)
        {
            checks.Add(new("every accepted request created an account", crm.Created == input.Accepted,
                $"accepted {input.Accepted}, created {crm.Created}"));
            checks.Add(new("created = linked", crm.Created == crm.Linked,
                $"created {crm.Created}, linked {crm.Linked}"));
        }
        else
        {
            checks.Add(new("created = linked", false, "crm-api's run report could not be read"));
        }

        const string onePerAccount = "exactly one ERP customer per CRM account, and the link names it";
        if (input.Crm is null || input.Erp is null)
        {
            checks.Add(new(onePerAccount, false, $"{(input.Erp is null ? "erp-api" : "crm-api")}'s run report could not be read"));
        }
        else
        {
            var links = CompareLinks(input.Crm.Links ?? [], input.Erp.Links ?? []);
            var detail = string.Create(
                CultureInfo.InvariantCulture,
                $"{links.Customers} customers for {links.Accounts} CRM accounts: {links.WithoutExactlyOne} accounts without exactly one, " +
                $"{links.LinkedElsewhere} linked to a different customer, {links.OutsideTheRun} customers for no account of the run");
            if (links.Examples.Count > 0) detail += " (" + string.Join("; ", links.Examples) + ")";
            checks.Add(new(onePerAccount, links.Matches, detail));
        }

        checks.Add(new("no parked outbox rows", input.NewParkedOutbox == 0,
            input.NewParkedOutbox is { } parked
                ? string.Create(CultureInfo.InvariantCulture, $"{parked} rows parked during the run")
                : "erp-api's outbox could not be read at the end"));

        // A count that could not be read is not zero: without a read at the end, the check fails.
        checks.Add(new("no dead-lettered messages",
            input.NewBrokerDeadLetters == 0 && input.NewMonitorDeadLetters == 0,
            $"{Count(input.NewBrokerDeadLetters, "the broker could not be read at the end")} new on the broker, " +
            $"{Count(input.NewMonitorDeadLetters, "no fresh read at the end")} new in the Monitor feed"));
        checks.Add(new(
            input.ExpectedFailed == 0 ? "no Failed messages" : "Failed messages match the injected failures",
            input.NewFailed == input.ExpectedFailed,
            $"{Count(input.NewFailed, "the Monitor feed gave no fresh read at the end")} new Failed, {input.ExpectedFailed} expected"));

        if (input.UnjudgedSteps is { } unjudged)
        {
            checks.Add(new("every step could be judged", unjudged.Count == 0,
                unjudged.Count == 0 ? "the broker and the outbox were observed throughout" : string.Join("; ", unjudged)));
        }

        return checks;

        static string Count(long? value, string unread) =>
            value?.ToString(CultureInfo.InvariantCulture) ?? $"unknown ({unread})";
    }

    /// <summary>
    /// Matches crm-api's links to erp-api's customers by CRM account id. Counts alone would pass two
    /// accounts linked to each other's customers, or a customer that names an account outside the run.
    /// </summary>
    public static LinkComparison CompareLinks(IReadOnlyList<CrmLink> crm, IReadOnlyList<ErpLink> erp)
    {
        ArgumentNullException.ThrowIfNull(crm);
        ArgumentNullException.ThrowIfNull(erp);
        const int maxExamples = 5;
        var customersByAccount = erp.Where(l => l.CrmAccountId is not null).ToLookup(l => l.CrmAccountId!.Value, l => l.CustomerId);
        var accounts = crm.Select(l => l.AccountId).ToHashSet();
        var examples = new List<string>();
        int withoutExactlyOne = 0, linkedElsewhere = 0, outsideTheRun = 0;

        foreach (var link in crm)
        {
            var customers = customersByAccount[link.AccountId].ToList();
            if (customers.Count != 1)
            {
                withoutExactlyOne++;
                Example($"CRM account {link.AccountId} has {customers.Count} ERP customers");
            }
            else if (link.ErpCustomerId != customers[0])
            {
                linkedElsewhere++;
                Example($"CRM account {link.AccountId} is linked to {link.ErpCustomerId?.ToString() ?? "nothing"}, but its ERP customer is {customers[0]}");
            }
        }

        foreach (var link in erp)
        {
            if (link.CrmAccountId is { } account && accounts.Contains(account)) continue;
            outsideTheRun++;
            Example($"ERP customer {link.CustomerId} names {link.CrmAccountId?.ToString() ?? "no CRM account"}, which is not an account of the run");
        }

        return new LinkComparison(crm.Count, erp.Count, withoutExactlyOne, linkedElsewhere, outsideTheRun, examples);

        void Example(string text)
        {
            if (examples.Count < maxExamples) examples.Add(text);
        }
    }

    /// <summary>
    /// Outbox rows parked between the start of the run and its end: the dispatcher gave up on them, so
    /// they never reach the broker and an empty pending count does not mean the outbox drained. Null
    /// when the end could not be read.
    /// </summary>
    public static long? NewParked(long parkedAtStart, long? parkedAtEnd) =>
        parkedAtEnd is { } end ? Math.Max(0, end - parkedAtStart) : null;

    /// <summary>
    /// Messages dead-lettered on the broker between two snapshots: the sum of each subscription's
    /// increase. Null when there is no snapshot from the end of the run.
    /// </summary>
    public static long? NewDeadLetters(BrokerSnapshot? baseline, BrokerSnapshot? end)
    {
        if (end is null) return null;
        var before = baseline?.Queues.ToDictionary(q => q.Key, q => q.DeadLetter, StringComparer.Ordinal)
            ?? new Dictionary<string, long>(StringComparer.Ordinal);
        return end.Queues.Sum(q => Math.Max(0, q.DeadLetter - before.GetValueOrDefault(q.Key)));
    }

    /// <summary>
    /// The increase of one Monitor count between two reads, summed over endpoints. Null when there
    /// is no read from the end of the run.
    /// </summary>
    public static long? NewOutcomes(
        IReadOnlyList<EndpointOutcome>? baseline, IReadOnlyList<EndpointOutcome>? end, Func<EndpointOutcome, long> count)
    {
        ArgumentNullException.ThrowIfNull(count);
        if (end is null) return null;
        var before = baseline?.ToDictionary(e => e.EndpointId, count, StringComparer.Ordinal)
            ?? new Dictionary<string, long>(StringComparer.Ordinal);
        return end.Sum(e => Math.Max(0, count(e) - before.GetValueOrDefault(e.EndpointId)));
    }
}
