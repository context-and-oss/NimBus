using System.Globalization;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Pipeline;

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
    long FailedRequests = 0, bool EveryRequestMustBeAccepted = false, IReadOnlyList<string>? UnjudgedSteps = null)
{
    /// <summary>
    /// What the sink saw, on the <c>pipeline</c> path. When set, the run is judged on it and
    /// <see cref="Crm"/>, <see cref="Erp"/> and <see cref="NewParkedOutbox"/> are not used: the path
    /// has no accounts and no outbox.
    /// </summary>
    public PipelineResult? Pipeline { get; init; }

    /// <summary>
    /// Accounts the run should have created, when that differs from <see cref="Accepted"/>: in
    /// <c>hot-session</c> most accepted requests are updates.
    /// </summary>
    public long? ExpectedCreated { get; init; }

    /// <summary>
    /// True in <c>failure-storm</c>, where the run fails messages on purpose. An account may then
    /// stay unlinked with no ERP customer, as long as each one is a Failed message.
    /// </summary>
    public bool FailuresInjected { get; init; }

    /// <summary>
    /// In <c>hot-session</c>: per CRM account, the name of the last update the run published for it.
    /// Its ERP customer must end with that name, which proves the session's messages were applied in order.
    /// </summary>
    public IReadOnlyDictionary<Guid, string>? ExpectedFinalNames { get; init; }

    /// <summary>
    /// What the run planned and did not do: steps it never reached, a fill that fell short of its
    /// volume, accounts that were not there to update, a switch it could not turn off again. Any
    /// entry fails the run; a run that passes on the steps it did reach has not passed.
    /// </summary>
    public IReadOnlyList<string>? Incomplete { get; init; }
}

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
    /// <summary>
    /// Of <see cref="WithoutExactlyOne"/>: accounts that are unlinked and have no ERP customer at
    /// all. A message that failed in the ERP adapter leaves its account like this.
    /// </summary>
    public int FailedBeforeErp { get; init; }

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
        var taker = input.Pipeline is null ? "crm-api" : "the broker";
        var unit = input.Pipeline is null ? "request" : "publish";
        var checks = new List<CheckResult>
        {
            input.EveryRequestMustBeAccepted
                ? new($"{taker} accepted every {unit}", input.Accepted > 0 && input.FailedRequests == 0, requests)
                : new($"{taker} accepted {(input.Pipeline is null ? "requests" : "publishes")}", input.Accepted > 0, requests),
            new("drained", input.Drained,
                input.Drained
                    ? input.Pipeline is null ? "every subscription and the outbox emptied" : "every subscription emptied and the sink handled what was published"
                    : "a subscription or the outbox still held messages at the drain timeout, or could not be read"),
        };

        // What the run's injected failures must add up to; set by the account checks below.
        var expectedFailed = input.ExpectedFailed;
        if (input.Pipeline is { } pipeline)
        {
            // Message by message where the two were compared: one accepted message lost and one
            // failed publish delivered leave the counts equal.
            var delivered = string.Create(CultureInfo.InvariantCulture, $"published {input.Accepted}, handled {pipeline.Handled} in {pipeline.Sessions} sessions");
            if (pipeline.Missing is { Count: > 0 } missing)
            {
                delivered += string.Create(
                    CultureInfo.InvariantCulture,
                    $"; {missing.Count} accepted messages never reached the sink (numbers {string.Join(", ", missing.Take(5))}{(missing.Count > 5 ? ", …" : "")})");
            }

            if (pipeline.HandledUnaccepted > 0)
                delivered += string.Create(CultureInfo.InvariantCulture, $"; {pipeline.HandledUnaccepted} handled although their publish reported a failure");
            checks.Add(new("every published message was handled",
                pipeline.Missing is { } compared ? compared.Count == 0 : pipeline.Handled == input.Accepted, delivered));
            checks.Add(new("no message was handled twice", pipeline.Duplicates == 0,
                string.Create(CultureInfo.InvariantCulture, $"{pipeline.Duplicates} repeated deliveries") + Examples(pipeline, "handled again")));
            checks.Add(new("every session was handled in order", pipeline.OutOfOrder == 0,
                string.Create(CultureInfo.InvariantCulture, $"{pipeline.OutOfOrder} messages handled after a later one of their session") + Examples(pipeline, "handled after")));
        }
        else
        {
            var expectedCreated = input.ExpectedCreated ?? input.Accepted;
            LinkComparison? links = input.Crm is null || input.Erp is null ? null : CompareLinks(input.Crm.Links ?? [], input.Erp.Links ?? []);
            if (input.Crm is { } crm)
            {
                checks.Add(new("every accepted request created an account", crm.Created == expectedCreated,
                    input.ExpectedCreated is null
                        ? $"accepted {input.Accepted}, created {crm.Created}"
                        : $"accepted creations {expectedCreated}, created {crm.Created}"));
                if (input.FailuresInjected)
                {
                    // An account the storm failed is neither linked nor in ERP. Each must be a Failed message.
                    var failedAccounts = links?.FailedBeforeErp ?? (crm.Created - crm.Linked);
                    expectedFailed = failedAccounts;
                    checks.Add(new("every account is linked, or failed before it reached ERP", crm.Created - crm.Linked == failedAccounts,
                        $"created {crm.Created}, linked {crm.Linked}, {failedAccounts} unlinked with no ERP customer"));
                }
                else
                {
                    checks.Add(new("created = linked", crm.Created == crm.Linked, $"created {crm.Created}, linked {crm.Linked}"));
                }
            }
            else
            {
                checks.Add(new("created = linked", false, "crm-api's run report could not be read"));
            }

            const string onePerAccount = "exactly one ERP customer per CRM account, and the link names it";
            if (links is null)
            {
                checks.Add(new(onePerAccount, false, $"{(input.Erp is null ? "erp-api" : "crm-api")}'s run report could not be read"));
            }
            else
            {
                var withoutOne = input.FailuresInjected ? links.WithoutExactlyOne - links.FailedBeforeErp : links.WithoutExactlyOne;
                var detail = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{links.Customers} customers for {links.Accounts} CRM accounts: {withoutOne} accounts without exactly one, " +
                    $"{links.LinkedElsewhere} linked to a different customer, {links.OutsideTheRun} customers for no account of the run");
                if (input.FailuresInjected) detail += string.Create(CultureInfo.InvariantCulture, $"; {links.FailedBeforeErp} accounts failed before they reached ERP");
                if (links.Examples.Count > 0 && !(input.FailuresInjected && withoutOne == 0 && links.LinkedElsewhere == 0 && links.OutsideTheRun == 0))
                    detail += " (" + string.Join("; ", links.Examples) + ")";
                checks.Add(new(onePerAccount, withoutOne == 0 && links.LinkedElsewhere == 0 && links.OutsideTheRun == 0, detail));
            }

            if (input.ExpectedFinalNames is { } expectedNames)
                checks.Add(FinalNames(expectedNames, input.Erp?.Versions));

            checks.Add(new("no parked outbox rows", input.NewParkedOutbox == 0,
                input.NewParkedOutbox is { } parked
                    ? string.Create(CultureInfo.InvariantCulture, $"{parked} rows parked during the run")
                    : "erp-api's outbox could not be read at the end"));
        }

        // A count that could not be read is not zero: without a read at the end, the check fails.
        checks.Add(new("no dead-lettered messages",
            input.NewBrokerDeadLetters == 0 && input.NewMonitorDeadLetters == 0,
            $"{Count(input.NewBrokerDeadLetters, "the broker could not be read at the end")} new on the broker, " +
            $"{Count(input.NewMonitorDeadLetters, "no fresh read at the end")} new in the Monitor feed"));
        checks.Add(new(
            input.FailuresInjected ? "every failed account is a Failed message"
                : expectedFailed == 0 ? "no Failed messages" : "Failed messages match the injected failures",
            input.NewFailed == expectedFailed,
            $"{Count(input.NewFailed, "the Monitor feed gave no fresh read at the end")} new Failed, {expectedFailed} expected"));

        // Shown only when it fails: a run that did everything it planned has nothing to say here.
        if (input.Incomplete is { Count: > 0 } incomplete)
            checks.Add(new("the run did everything it planned", false, string.Join("; ", incomplete)));

        if (input.UnjudgedSteps is { } unjudged)
        {
            checks.Add(new("every step could be judged", unjudged.Count == 0,
                unjudged.Count == 0 ? "the broker and the outbox were observed throughout" : string.Join("; ", unjudged)));
        }

        return checks;

        static string Count(long? value, string unread) =>
            value?.ToString(CultureInfo.InvariantCulture) ?? $"unknown ({unread})";

        static string Examples(PipelineResult pipeline, string containing)
        {
            var examples = pipeline.Examples.Where(e => e.Contains(containing, StringComparison.Ordinal)).ToList();
            return examples.Count == 0 ? "" : " (" + string.Join("; ", examples) + ")";
        }
    }

    /// <summary>
    /// The <c>hot-session</c> ordering check on the round trip: every account's ERP customer carries
    /// the name of the last update the run published for it. An earlier name means a later update
    /// was applied first, or lost.
    /// </summary>
    public static CheckResult FinalNames(IReadOnlyDictionary<Guid, string> expected, IReadOnlyDictionary<Guid, string>? actual)
    {
        ArgumentNullException.ThrowIfNull(expected);
        const string name = "every ERP customer ended at the last version published for it";
        if (actual is null) return new(name, false, "erp-api's run report gave no customer names");
        var wrong = expected
            .Where(pair => !actual.TryGetValue(pair.Key, out var found) || !string.Equals(found, pair.Value, StringComparison.Ordinal))
            .Select(pair => $"account {pair.Key}: expected '{pair.Value}', ERP has '{(actual.TryGetValue(pair.Key, out var found) ? found : "no customer")}'")
            .ToList();
        var detail = string.Create(CultureInfo.InvariantCulture, $"{expected.Count - wrong.Count} of {expected.Count} accounts ended at their last version");
        if (wrong.Count > 0) detail += " (" + string.Join("; ", wrong.Take(3)) + ")";
        return new(name, wrong.Count == 0, detail);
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
        int withoutExactlyOne = 0, linkedElsewhere = 0, outsideTheRun = 0, failedBeforeErp = 0;

        foreach (var link in crm)
        {
            var customers = customersByAccount[link.AccountId].ToList();
            if (customers.Count != 1)
            {
                withoutExactlyOne++;
                if (customers.Count == 0 && link.ErpCustomerId is null) failedBeforeErp++;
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

        return new LinkComparison(crm.Count, erp.Count, withoutExactlyOne, linkedElsewhere, outsideTheRun, examples) { FailedBeforeErp = failedBeforeErp };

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
