using NimBus.MessageStore.States;

namespace NimBus.WebApp.Mcp.Operations;

/// <summary>
/// One server-derived advisory setup finding for an endpoint, with a fixed code,
/// a plain-language sentence, and the WebApp page where an operator can address it.
/// </summary>
/// <param name="Code">Stable finding code (see <see cref="EndpointConfigurationFindings.Codes"/>).</param>
/// <param name="Message">Fixed advisory sentence describing what is missing or turned off.</param>
/// <param name="PageUrl">WebApp page URL where the finding can be addressed, or null outside an HTTP request.</param>
public sealed record EndpointConfigurationFinding(string Code, string Message, string? PageUrl);

/// <summary>
/// Pure server-derived advisory rules for <c>nimbus_get_endpoint_configuration</c>.
/// Findings are advisory and non-dismissible; they inspect only stored metadata and alert rules.
/// </summary>
public static class EndpointConfigurationFindings
{
    /// <summary>The seven advisory finding codes.</summary>
    public static class Codes
    {
        /// <summary>Owner, team, and owner email are all blank or missing.</summary>
        public const string NoOwner = "NoOwner";

        /// <summary>No technical contacts are configured.</summary>
        public const string NoContacts = "NoContacts";

        /// <summary>No ticket link template is configured.</summary>
        public const string NoTicketLink = "NoTicketLink";

        /// <summary>No alert rules are defined on the endpoint.</summary>
        public const string NoAlertRules = "NoAlertRules";

        /// <summary>No enabled silence alert rule is defined on the endpoint.</summary>
        public const string NoSilenceRule = "NoSilenceRule";

        /// <summary>Heartbeat monitoring is turned off for the endpoint.</summary>
        public const string HeartbeatOff = "HeartbeatOff";

        /// <summary>No adapter repository URL is configured.</summary>
        public const string NoRepository = "NoRepository";
    }

    /// <summary>Finding codes that can be addressed by updating endpoint ownership metadata.</summary>
    public static readonly IReadOnlySet<string> OwnershipCodes = new HashSet<string>(StringComparer.Ordinal)
    {
        Codes.NoOwner,
        Codes.NoContacts,
        Codes.NoTicketLink,
        Codes.NoRepository,
    };

    /// <summary>
    /// Evaluates all seven advisory setup rules for an endpoint.
    /// </summary>
    /// <param name="metadata">Stored endpoint metadata, or null when none has been saved yet.</param>
    /// <param name="alertRules">Stored alert rules for the endpoint, when <paramref name="alertRuleStoreAvailable"/> is true.</param>
    /// <param name="alertRuleStoreAvailable">Whether <see cref="NimBus.MessageStore.Abstractions.IAlertRuleStore"/> is registered and readable.</param>
    /// <param name="ownershipPageUrl">WebApp URL for the endpoint's Ownership tab.</param>
    /// <param name="alertsPageUrl">WebApp URL for the endpoint's Alerts tab.</param>
    /// <param name="heartbeatPageUrl">WebApp URL for the Heartbeat settings page.</param>
    public static IReadOnlyList<EndpointConfigurationFinding> Evaluate(
        EndpointMetadata? metadata,
        IReadOnlyList<AlertRule>? alertRules,
        bool alertRuleStoreAvailable,
        string? ownershipPageUrl,
        string? alertsPageUrl,
        string? heartbeatPageUrl)
    {
        var findings = new List<EndpointConfigurationFinding>(7);

        if (string.IsNullOrWhiteSpace(metadata?.EndpointOwner)
            && string.IsNullOrWhiteSpace(metadata?.EndpointOwnerTeam)
            && string.IsNullOrWhiteSpace(metadata?.EndpointOwnerEmail))
        {
            findings.Add(new EndpointConfigurationFinding(
                Codes.NoOwner,
                "No owner, team, or owner email is configured for this endpoint.",
                ownershipPageUrl));
        }

        if (metadata?.TechnicalContacts is not { Count: > 0 })
        {
            findings.Add(new EndpointConfigurationFinding(
                Codes.NoContacts,
                "No technical contacts are configured for this endpoint.",
                ownershipPageUrl));
        }

        if (string.IsNullOrWhiteSpace(metadata?.TicketLinkTemplate))
        {
            findings.Add(new EndpointConfigurationFinding(
                Codes.NoTicketLink,
                "No ticket link template is configured for this endpoint.",
                ownershipPageUrl));
        }

        if (alertRuleStoreAvailable)
        {
            var rules = alertRules ?? [];
            if (rules.Count == 0)
            {
                findings.Add(new EndpointConfigurationFinding(
                    Codes.NoAlertRules,
                    "No alert rules are configured for this endpoint.",
                    alertsPageUrl));
            }

            if (!rules.Any(r => r.Enabled && string.Equals(r.Condition.Kind, AlertRuleConditionKinds.Silence, StringComparison.Ordinal)))
            {
                findings.Add(new EndpointConfigurationFinding(
                    Codes.NoSilenceRule,
                    "No enabled silence alert rule is configured to fire when messages stop arriving.",
                    alertsPageUrl));
            }
        }

        // Matches HeartbeatService opt-out semantics: null or true is enabled, explicit false is off.
        if (metadata?.IsHeartbeatEnabled == false)
        {
            findings.Add(new EndpointConfigurationFinding(
                Codes.HeartbeatOff,
                "Heartbeat monitoring is turned off for this endpoint.",
                heartbeatPageUrl));
        }

        if (string.IsNullOrWhiteSpace(metadata?.RepositoryUrl))
        {
            findings.Add(new EndpointConfigurationFinding(
                Codes.NoRepository,
                "No repository URL is configured for this endpoint, so an agent cannot open adapter issues.",
                ownershipPageUrl));
        }

        return findings;
    }
}
