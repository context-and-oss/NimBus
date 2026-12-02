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
    }

    public static MonitorCommandOptions Register(CommandLineApplication command) => new(command);

    public MonitorDeployment Build() => MonitorSelection.Parse(_diagnostics.Value(), _retentionDays.Value(), _workspaceId.Value());
}
