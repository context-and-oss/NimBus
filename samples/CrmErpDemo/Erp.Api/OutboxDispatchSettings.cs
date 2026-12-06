namespace Erp.Api;

/// <summary>
/// The outbox dispatcher's poll interval and batch size, from the optional <c>Outbox</c> section
/// (<c>Outbox__PollingInterval</c>, <c>Outbox__BatchSize</c>). Without it the values are the ones
/// erp-api has always used: a 1 second poll and the SDK's batch of 100. Only the load-test switch in
/// the AppHost sets the section.
/// </summary>
/// <param name="PollingInterval">How long the dispatcher waits between polls of an empty outbox.</param>
/// <param name="BatchSize">How many rows one poll claims.</param>
public sealed record OutboxDispatchSettings(TimeSpan PollingInterval, int BatchSize)
{
    /// <summary>The poll interval erp-api uses when the section is absent.</summary>
    public static readonly TimeSpan DefaultPollingInterval = TimeSpan.FromSeconds(1);

    /// <summary>The batch size erp-api uses when the section is absent (the SDK default).</summary>
    public const int DefaultBatchSize = 100;

    /// <summary>Reads the section, falling back to the defaults for each missing value.</summary>
    public static OutboxDispatchSettings Read(IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var section = configuration.GetSection("Outbox");
        return new OutboxDispatchSettings(
            section.GetValue("PollingInterval", DefaultPollingInterval),
            section.GetValue("BatchSize", DefaultBatchSize));
    }
}
