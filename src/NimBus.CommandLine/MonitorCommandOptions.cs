using McMaster.Extensions.CommandLineUtils;

namespace NimBus.CommandLine;

/// <summary>
/// The Azure Monitor options shared by <c>nb infra apply</c> and <c>nb setup</c>, registered
/// once so both commands describe and parse them the same way.
/// </summary>
internal sealed class MonitorCommandOptions
{
    private readonly CommandOption _diagnostics;
    private readonly CommandOption _retentionDays;
    private readonly CommandOption _workspaceId;
    private readonly CommandOption _alerts;
    private readonly CommandOption _actionGroup;
    private readonly CommandOption _alertEmail;
    private readonly CommandOption _alertThresholds;

    private MonitorCommandOptions(CommandLineApplication command)
    {
        _diagnostics = command.Option($"{MonitorSelection.DiagnosticsOption} <LEVEL>",
            "off | audit | all. What each NimBus resource sends to Log Analytics through its diagnostic setting. 'audit' (default): audit and operational logs plus metrics. " +
            "'all': every log category; Cosmos DB data-plane logs can then cost more than the database itself. 'off' creates none and leaves existing ones in place.",
            CommandOptionType.SingleValue);
        _retentionDays = command.Option($"{MonitorSelection.RetentionDaysOption} <DAYS>",
            $"Retention of the Log Analytics workspace NimBus creates ({MonitorSelection.MinRetentionDays}-{MonitorSelection.MaxRetentionDays}). Defaults to the existing workspace's retention, otherwise 30.",
            CommandOptionType.SingleValue);
        _workspaceId = command.Option($"{MonitorSelection.WorkspaceIdOption} <RESOURCE-ID>",
            "Use this existing Log Analytics workspace for the diagnostic settings and a new Application Insights component instead of creating log-{solution-id}-{environment}. " +
            "An existing component keeps the workspace it already has.",
            CommandOptionType.SingleValue);
        _alerts = command.Option($"{MonitorSelection.AlertsOption} <MODE>",
            "on | off. Azure Monitor platform alert rules (Service Bus, store, storage, WebApp and NimBus metrics; docs/slos.md). Defaults to on unless the environment setting of the run is dev or development (see --environment-setting; an existing WebApp can keep a value other than the --environment name). " +
            "These are not the --alert-* options, which configure NimBus's own endpoint alerts.",
            CommandOptionType.SingleValue);
        _actionGroup = command.Option($"{MonitorSelection.ActionGroupOption} <RESOURCE-ID>",
            "Action group the platform alert rules notify. Without it or --monitor-alert-email the rules fire without notifying anyone.",
            CommandOptionType.SingleValue);
        _alertEmail = command.Option($"{MonitorSelection.AlertEmailOption} <ADDRESS>",
            "Create a simple action group (ag-{solution-id}-{environment}) that mails this address, for the platform alert rules. Ignored with --monitor-action-group.",
            CommandOptionType.SingleValue);
        _alertThresholds = command.Option($"{MonitorSelection.AlertThresholdOption} <THRESHOLD>",
            "<name>=<value>: override one platform alert threshold, e.g. resolverBacklog=5000. Repeatable. The names and defaults are listed in docs/slos.md. Pass them on every run: the rules are template-owned.",
            CommandOptionType.MultipleValue);
    }

    public static MonitorCommandOptions Register(CommandLineApplication command) => new(command);

    public MonitorDeployment Build() => MonitorSelection.Parse(
        _diagnostics.Value(),
        _retentionDays.Value(),
        _workspaceId.Value(),
        _alerts.Value(),
        _actionGroup.Value(),
        _alertEmail.Value(),
        _alertThresholds.Values);
}
