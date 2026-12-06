using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using NimBus.Core.Events;

namespace CrmErpDemo.Contracts.LoadTest;

/// <summary>
/// The one event of the load-test catalog (docs/plan/2026-11-30-crmerp-load-test.md, Decision 2):
/// the load-test tool publishes it on <see cref="LoadSourceEndpoint"/> and handles it itself on
/// <see cref="LoadSinkEndpoint"/>, so a run measures NimBus without the demo's APIs and databases.
/// </summary>
[Description("Published by the load-test tool on the pipeline path. It exists only in the load-test catalog.")]
[SessionKey(nameof(SessionKey))]
public class LoadTestMessage : Event
{
    /// <summary>The example the catalog pages and exports show.</summary>
    public static readonly LoadTestMessage Example = new()
    {
        RunId = "20261203120000ab12",
        Sequence = 42,
        SessionKey = "lt-20261203120000ab12-s2",
        SessionSequence = 11,
        SentAtUtc = new DateTimeOffset(2026, 12, 3, 12, 0, 42, TimeSpan.Zero),
        HandlerMs = 0,
        Padding = null,
    };

    /// <summary>The run that published the message.</summary>
    [Required]
    [Description("The load-test run that published the message.")]
    public string RunId { get; set; } = string.Empty;

    /// <summary>The message's number within the run, from zero.</summary>
    [Description("The message's number within the run, from zero.")]
    public long Sequence { get; set; }

    /// <summary>The session the message belongs to.</summary>
    [Required]
    [Description("The session the message belongs to. The tool chooses it: one per message, or a few shared by many.")]
    public string SessionKey { get; set; } = string.Empty;

    /// <summary>The message's position within its session, from one.</summary>
    [Description("The message's position within its session, from one. The sink checks that each session is handled in this order.")]
    public long SessionSequence { get; set; }

    /// <summary>When the tool published the message.</summary>
    [Description("When the tool published the message. The sink measures latency from it.")]
    public DateTimeOffset SentAtUtc { get; set; }

    /// <summary>How long the sink's handler waits before it returns.</summary>
    [Range(0, 600_000)]
    [Description("How long the sink's handler waits before it returns, in milliseconds. Zero for a no-op handler.")]
    public int HandlerMs { get; set; }

    /// <summary>Filler that brings the message to the payload size under test.</summary>
    [Description("Filler that brings the message to the payload size under test.")]
    public string? Padding { get; set; }
}
