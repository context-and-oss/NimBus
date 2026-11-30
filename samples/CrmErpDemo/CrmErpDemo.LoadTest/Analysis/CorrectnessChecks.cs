using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Analysis;

/// <summary>One correctness check and its outcome.</summary>
internal sealed record CheckResult(string Name, bool Passed, string Detail);

/// <summary>What the checks need, read after the run has drained.</summary>
/// <param name="Accepted">Requests crm-api accepted (201).</param>
/// <param name="Crm">crm-api's view of the run, or null when it could not be read.</param>
/// <param name="Erp">erp-api's view of the run, or null when it could not be read.</param>
/// <param name="NewBrokerDeadLetters">Messages dead-lettered on the broker during the run.</param>
/// <param name="NewMonitorDeadLetters">Messages the Monitor feed recorded as dead-lettered during the run.</param>
/// <param name="NewFailed">Messages the Monitor feed recorded as Failed during the run.</param>
/// <param name="ExpectedFailed">Failures the scenario injected on purpose (0 outside the failure scenarios).</param>
/// <param name="Drained">True when every queue and the outbox emptied before the drain timeout.</param>
internal sealed record CorrectnessInput(
    long Accepted, CrmRunReport? Crm, ErpRunReport? Erp, long NewBrokerDeadLetters, long NewMonitorDeadLetters,
    long NewFailed, long ExpectedFailed, bool Drained);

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
        var checks = new List<CheckResult>
        {
            new("drained", input.Drained,
                input.Drained ? "every subscription and the outbox emptied" : "a subscription or the outbox still held messages at the drain timeout"),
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

        if (input.Erp is { } erp)
        {
            var created = input.Crm?.Created;
            var passed = erp.DuplicateAccounts == 0 && erp.WithoutCrmAccount == 0 &&
                (created is null || (erp.CrmAccounts == created && erp.Customers == created));
            checks.Add(new("exactly one ERP customer per CRM account", passed,
                $"{erp.Customers} customers for {erp.CrmAccounts} CRM accounts (created {created?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "unknown"}), " +
                $"{erp.DuplicateAccounts} accounts with more than one, {erp.WithoutCrmAccount} without an account"));
        }
        else
        {
            checks.Add(new("exactly one ERP customer per CRM account", false, "erp-api's run report could not be read"));
        }

        checks.Add(new("no dead-lettered messages",
            input.NewBrokerDeadLetters == 0 && input.NewMonitorDeadLetters == 0,
            $"{input.NewBrokerDeadLetters} new on the broker, {input.NewMonitorDeadLetters} new in the Monitor feed"));
        checks.Add(new(
            input.ExpectedFailed == 0 ? "no Failed messages" : "Failed messages match the injected failures",
            input.NewFailed == input.ExpectedFailed,
            $"{input.NewFailed} new Failed, {input.ExpectedFailed} expected"));
        return checks;
    }

    /// <summary>Messages dead-lettered on the broker between two snapshots: the sum of each subscription's increase.</summary>
    public static long NewDeadLetters(BrokerSnapshot? baseline, BrokerSnapshot? end)
    {
        if (end is null) return 0;
        var before = baseline?.Queues.ToDictionary(q => q.Key, q => q.DeadLetter, StringComparer.Ordinal)
            ?? new Dictionary<string, long>(StringComparer.Ordinal);
        return end.Queues.Sum(q => Math.Max(0, q.DeadLetter - before.GetValueOrDefault(q.Key)));
    }

    /// <summary>The increase of one Monitor count between two reads, summed over endpoints.</summary>
    public static long NewOutcomes(
        IReadOnlyList<EndpointOutcome>? baseline, IReadOnlyList<EndpointOutcome>? end, Func<EndpointOutcome, long> count)
    {
        ArgumentNullException.ThrowIfNull(count);
        if (end is null) return 0;
        var before = baseline?.ToDictionary(e => e.EndpointId, count, StringComparer.Ordinal)
            ?? new Dictionary<string, long>(StringComparer.Ordinal);
        return end.Sum(e => Math.Max(0, count(e) - before.GetValueOrDefault(e.EndpointId)));
    }
}
