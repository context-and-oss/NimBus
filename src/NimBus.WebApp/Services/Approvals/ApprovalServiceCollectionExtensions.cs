using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using NimBus.Alerts;
using NimBus.MessageStore;
using NimBus.MessageStore.Abstractions;
using NimBus.WebApp.Services.AlertRules;
using NimBus.WebApp.Services.Operations;

namespace NimBus.WebApp.Services.Approvals;

/// <summary>Registers the approval requests of Spec 051 §3.</summary>
public static class ApprovalServiceCollectionExtensions
{
    /// <summary>
    /// Adds the approval request service, its notifier and its background task. The storage
    /// provider registers <see cref="IApprovalRequestStore"/>; without one the service reports
    /// itself unavailable and the background task does nothing.
    /// </summary>
    /// <param name="services">The service collection.</param>
    public static IServiceCollection AddNimBusApprovals(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // Called by the API and by the MCP server; the background task must be registered once.
        if (services.Any(descriptor => descriptor.ServiceType == typeof(ApprovalRequestWorker)))
            return services;

        services.TryAddSingleton(TimeProvider.System);
        // The journal carries an approved request out; the MCP server registers it too.
        services.TryAddScoped<OperatorOperationJournal>();
        services.TryAddSingleton<IApprovalNotifier>(sp =>
        {
            // Posted like an alert webhook: no redirects, and public addresses only unless the
            // deployment switched that rule off for its alert webhooks.
            var options = sp.GetService<IConfiguration>()?.GetSection(AlertWebhookOptions.SectionName).Get<AlertWebhookOptions>()
                ?? new AlertWebhookOptions();
            return new ApprovalNotifier(
                sp.GetRequiredService<IEndpointMetadataStore>(),
                sp.GetService<ISubscriptionStore>(),
                sp.GetService<AlertRuleDelivery>(),
                AlertWebhookSender.CreateHttpClient(options),
                sp.GetService<ILogger<ApprovalNotifier>>() ?? NullLogger<ApprovalNotifier>.Instance);
        });
        services.TryAddScoped<ApprovalRequestService>();

        // AddSingleton<IHostedService>(factory), not AddHostedService: the latter drops a second
        // registration of the same type.
        services.TryAddSingleton<ApprovalRequestWorker>();
        services.AddSingleton<IHostedService>(sp => sp.GetRequiredService<ApprovalRequestWorker>());
        return services;
    }
}
