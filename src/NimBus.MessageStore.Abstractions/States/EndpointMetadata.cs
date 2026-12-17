using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using System.Collections.Generic;

namespace NimBus.MessageStore.States;

public class EndpointMetadata
{
    [JsonProperty(PropertyName = "id")] public string EndpointId { get; set; } = null!;
    public string? EndpointOwner { get; set; }
    public string? EndpointOwnerTeam { get; set; }
    public string? EndpointOwnerEmail { get; set; }

    /// <summary>Heartbeat opt-in; null when the endpoint has never been configured either way.</summary>
    public bool? IsHeartbeatEnabled { get; set; }

    /// <summary>
    /// Rollup of <see cref="Heartbeats"/>: the most recent settled outcome, so an
    /// in-flight Pending probe never masks the last known state.
    /// </summary>
    [JsonConverter(typeof(StringEnumConverter))]
    public HeartbeatStatus? EndpointHeartbeatStatus { get; set; }

    public List<TechnicalContact>? TechnicalContacts { get; set; }

    /// <summary>Recent heartbeat probes for this endpoint, newest last, pruned by the store.</summary>
    public List<Heartbeat>? Heartbeats { get; set; }

    public bool? SubscriptionStatus { get; set; }

    /// <summary>
    /// The business system this endpoint's adapter integrates (for example "Dynamics 365 Sales"),
    /// named in data-quality reports to the source's owner. Owner-edited.
    /// </summary>
    public string? SourceSystem { get; set; }

    /// <summary>
    /// The https address of the adapter's source repository. An agent that
    /// finds an adapter defect opens its issue and draft pull request here; without it adapter
    /// faults go to a person. Never the NimBus repository. Owner-edited.
    /// </summary>
    public string? RepositoryUrl { get; set; }

    /// <summary>
    /// The issue tracker for this endpoint as an https link template containing
    /// <c>{ticketId}</c>, for example <c>https://github.com/org/adapter/issues/{ticketId}</c>.
    /// Overrides the site's <c>TicketLinkTemplate</c> for this endpoint's reported messages.
    /// Owner-edited.
    /// </summary>
    public string? TicketLinkTemplate { get; set; }

    /// <summary>
    /// The https address of the read-only MCP server the endpoint's adapter serves.
    /// NimBus stores and shows it, and forwards nothing to it: a caller connects directly and the
    /// adapter decides what it may read. Owner-edited.
    /// </summary>
    public string? AdapterMcpUrl { get; set; }

    /// <summary>The record bindings per event type. Owner-edited.</summary>
    public List<RecordBinding>? RecordBindings { get; set; }

    /// <summary>The correctable fields per event type, with their evidence sources. Owner-edited.</summary>
    public List<CorrectionSetting>? CorrectionSettings { get; set; }

    /// <summary>
    /// How long an approval request on this endpoint waits for a decision, in hours. Null is <see cref="DefaultApprovalExpiryHours"/>. Owner-edited.
    /// </summary>
    public int? ApprovalExpiryHours { get; set; }

    /// <summary>
    /// Opaque concurrency token assigned by the store on every write. Cosmos fills it from the
    /// document's <c>_etag</c> and SQL Server from the row's <c>ROWVERSION</c>; it is never
    /// written into a serialized document.
    /// </summary>
    [JsonProperty("_etag")]
    public string? Revision { get; set; }

    /// <summary>Keeps <see cref="Revision"/> out of serialized documents (Newtonsoft conditional serialization).</summary>
    public bool ShouldSerializeRevision() => false;

    /// <summary>The expiry of an approval request when the Owner set none: three days.</summary>
    public const int DefaultApprovalExpiryHours = 72;

    /// <summary>The longest expiry an Owner may set: thirty days.</summary>
    public const int MaximumApprovalExpiryHours = 720;
}
