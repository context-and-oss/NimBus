using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using NimBus.Core;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services;

/// <summary>
/// The rules for an endpoint's ownership record (owner, contacts, code location, record bindings,
/// correction settings and approval expiry), shared by the REST API and MCP so the same input gets
/// the same answer. It validates, normalizes, projects, versions and merges ownership; it never
/// writes.
/// </summary>
public sealed class EndpointOwnershipEditor
{
    /// <summary>Longest stored owner, team and contact name (SQL <c>NVARCHAR(200)</c>).</summary>
    public const int MaximumNameLength = 200;

    /// <summary>Longest stored email address (SQL <c>NVARCHAR(400)</c>).</summary>
    public const int MaximumEmailLength = 400;

    /// <summary>Most technical contacts one endpoint may list.</summary>
    public const int MaximumTechnicalContacts = 50;

    /// <summary>The field names <see cref="Merge"/> reports as changed, in projection order.</summary>
    public static readonly IReadOnlyList<string> FieldNames =
    [
        "owner", "team", "email", "technicalContacts", "sourceSystem", "repositoryUrl",
        "ticketLinkTemplate", "adapterMcpUrl", "recordBindings", "correctionSettings", "approvalExpiryHours",
    ];

    private readonly IPlatform _platform;

    /// <summary>Creates the editor over the platform whose event types correction settings name.</summary>
    /// <param name="platform">The platform catalog.</param>
    public EndpointOwnershipEditor(IPlatform platform)
    {
        ArgumentNullException.ThrowIfNull(platform);
        _platform = platform;
    }

    /// <summary>
    /// Null when <paramref name="merged"/>'s ownership is valid; otherwise why not, with the
    /// messages the REST API has always given.
    /// </summary>
    /// <param name="merged">The ownership as it would be stored, before normalization.</param>
    /// <param name="existing">
    /// The record stored before this write. Its correction settings are passed on as the stored
    /// ones, so a row naming an event type this WebApp does not know does not block an unrelated edit.
    /// </param>
    public string? Validate(EndpointMetadata merged, EndpointMetadata? existing)
    {
        ArgumentNullException.ThrowIfNull(merged);

        if (merged.EndpointOwner?.Length > MaximumNameLength || merged.EndpointOwnerTeam?.Length > MaximumNameLength)
            return $"Owner and team are at most {MaximumNameLength} characters.";
        if (merged.EndpointOwnerEmail?.Length > MaximumEmailLength)
            return $"The owner email is at most {MaximumEmailLength} characters.";
        var contacts = merged.TechnicalContacts ?? [];
        if (contacts.Count > MaximumTechnicalContacts)
            return $"At most {MaximumTechnicalContacts} technical contacts.";
        if (contacts.Any(c => c is null || c.Name?.Length > MaximumNameLength || c.Email?.Length > MaximumEmailLength))
            return $"Each technical contact needs a name of at most {MaximumNameLength} and an email of at most {MaximumEmailLength} characters.";
        if (merged.RecordBindings?.Any(b => b is null) == true)
            return "A record binding may not be empty.";
        if (merged.CorrectionSettings?.Any(s => s is null) == true)
            return "A correctable field may not be empty.";
        if (merged.ApprovalExpiryHours is < 1 or > EndpointMetadata.MaximumApprovalExpiryHours)
            return $"Approval requests expire after 1 to {EndpointMetadata.MaximumApprovalExpiryHours} hours; leave it empty for {EndpointMetadata.DefaultApprovalExpiryHours}.";

        var invalid = EndpointCodeLocation.ValidateSourceSystem(merged.SourceSystem)
            ?? EndpointCodeLocation.ValidateRepositoryUrl(merged.RepositoryUrl)
            ?? EndpointCodeLocation.ValidateTicketLinkTemplate(merged.TicketLinkTemplate)
            ?? EndpointCodeLocation.ValidateAdapterMcpUrl(merged.AdapterMcpUrl)
            ?? EndpointRecordBindings.Validate(Bindings(merged));
        if (invalid is not null)
            return invalid;

        var bindings = EndpointRecordBindings.Normalize(Bindings(merged));
        return EndpointCorrectionSettings.Validate(Corrections(merged), bindings, EventClass, existing?.CorrectionSettings);
    }

    /// <summary>
    /// Validates <paramref name="merged"/>, normalizes it, and reports which ownership fields the
    /// normalized record changes against <paramref name="existing"/>. Use this, not
    /// <see cref="EndpointOwnershipMerge.Unchanged"/>, to decide whether a write changes anything:
    /// a value that only differs before normalization (padding, a cleared empty list) is unchanged.
    /// </summary>
    /// <param name="merged">The ownership as it would be stored, before normalization.</param>
    /// <param name="existing">The record stored before this write, or null.</param>
    public EndpointOwnershipWrite Prepare(EndpointMetadata merged, EndpointMetadata? existing)
    {
        var error = Validate(merged, existing);
        if (error is not null)
            return new EndpointOwnershipWrite(error, null, [], false);

        var normalized = Normalize(merged);
        var changed = ChangedFields(existing, normalized);
        return new EndpointOwnershipWrite(null, normalized, changed, changed.Count == 0);
    }

    /// <summary>
    /// A copy of validated <paramref name="merged"/> with its ownership as stored: code location
    /// trimmed (blank is null), contacts copied (none is an empty list), bindings trimmed, and
    /// correction paths in the payload's own spelling. Every other field is kept as it is.
    /// </summary>
    /// <param name="merged">Ownership that passed <see cref="Validate"/>.</param>
    public EndpointMetadata Normalize(EndpointMetadata merged)
    {
        ArgumentNullException.ThrowIfNull(merged);

        var normalized = Copy(merged);
        normalized.TechnicalContacts = (merged.TechnicalContacts ?? [])
            .Select(c => new TechnicalContact { Name = c.Name, Email = c.Email })
            .ToList();
        normalized.SourceSystem = EndpointCodeLocation.Normalize(merged.SourceSystem);
        normalized.RepositoryUrl = EndpointCodeLocation.Normalize(merged.RepositoryUrl);
        normalized.TicketLinkTemplate = EndpointCodeLocation.Normalize(merged.TicketLinkTemplate);
        normalized.AdapterMcpUrl = EndpointCodeLocation.Normalize(merged.AdapterMcpUrl);
        normalized.RecordBindings = EndpointRecordBindings.Normalize(Bindings(merged));
        normalized.CorrectionSettings = EndpointCorrectionSettings.Normalize(Corrections(merged), normalized.RecordBindings, EventClass);
        return normalized;
    }

    /// <summary>
    /// The ownership fields of <paramref name="metadata"/> as the audit row records them, or null
    /// when there is no record.
    /// </summary>
    /// <param name="metadata">The stored or merged record.</param>
    public static object? Projection(EndpointMetadata? metadata) => metadata is null ? null : new
    {
        owner = metadata.EndpointOwner,
        team = metadata.EndpointOwnerTeam,
        email = metadata.EndpointOwnerEmail,
        technicalContacts = metadata.TechnicalContacts?.Select(c => new { name = c?.Name, email = c?.Email }),
        sourceSystem = metadata.SourceSystem,
        repositoryUrl = metadata.RepositoryUrl,
        ticketLinkTemplate = metadata.TicketLinkTemplate,
        adapterMcpUrl = metadata.AdapterMcpUrl,
        recordBindings = metadata.RecordBindings?.Select(b => new { eventTypeId = b?.EventTypeId, payloadPath = b?.PayloadPath, entity = b?.Entity }),
        correctionSettings = metadata.CorrectionSettings?.Select(s => new
        {
            eventTypeId = s?.EventTypeId,
            payloadPath = s?.PayloadPath,
            evidenceRecordPath = s?.EvidenceRecordPath,
            evidenceField = s?.EvidenceField,
        }),
        approvalExpiryHours = metadata.ApprovalExpiryHours,
    };

    /// <summary>
    /// The version of <paramref name="metadata"/>'s ownership: base64url(SHA-256) over the
    /// canonical JSON of its <see cref="Projection"/>. No record has the version of an empty one,
    /// so a first write can name it, and a missing list versions as an empty one.
    /// </summary>
    /// <param name="metadata">The stored record, or null when there is none.</param>
    public static string Version(EndpointMetadata? metadata)
    {
        var json = JsonSerializer.Serialize(Projection(Comparable(metadata)));
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(json));
        return Convert.ToBase64String(hash).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    /// <summary>
    /// Applies <paramref name="patch"/> to <paramref name="stored"/>: a field the patch leaves out
    /// keeps the stored value, a field set to null is cleared, and a list replaces the whole list.
    /// Fields that are not ownership (heartbeat and subscription state) are kept. Neither input is
    /// changed; the result is not validated or normalized, so its <see cref="EndpointOwnershipMerge.Changed"/>
    /// compares the raw values. Pass the merged record to <see cref="Prepare"/> for the changes a
    /// write would actually make.
    /// </summary>
    /// <param name="endpointId">The endpoint, used when nothing is stored yet.</param>
    /// <param name="stored">The stored record, or null.</param>
    /// <param name="patch">The fields to change.</param>
    public static EndpointOwnershipMerge Merge(string endpointId, EndpointMetadata? stored, EndpointOwnershipPatch patch)
    {
        ArgumentNullException.ThrowIfNull(patch);

        var merged = stored is null ? new EndpointMetadata { EndpointId = endpointId } : Copy(stored);
        if (patch.Owner.IsSet) merged.EndpointOwner = patch.Owner.Value;
        if (patch.Team.IsSet) merged.EndpointOwnerTeam = patch.Team.Value;
        if (patch.Email.IsSet) merged.EndpointOwnerEmail = patch.Email.Value;
        if (patch.TechnicalContacts.IsSet) merged.TechnicalContacts = patch.TechnicalContacts.Value?.ToList();
        if (patch.SourceSystem.IsSet) merged.SourceSystem = patch.SourceSystem.Value;
        if (patch.RepositoryUrl.IsSet) merged.RepositoryUrl = patch.RepositoryUrl.Value;
        if (patch.TicketLinkTemplate.IsSet) merged.TicketLinkTemplate = patch.TicketLinkTemplate.Value;
        if (patch.AdapterMcpUrl.IsSet) merged.AdapterMcpUrl = patch.AdapterMcpUrl.Value;
        if (patch.RecordBindings.IsSet) merged.RecordBindings = patch.RecordBindings.Value?.ToList();
        if (patch.CorrectionSettings.IsSet) merged.CorrectionSettings = patch.CorrectionSettings.Value?.ToList();
        if (patch.ApprovalExpiryHours.IsSet) merged.ApprovalExpiryHours = patch.ApprovalExpiryHours.Value;

        var changed = ChangedFields(stored, merged);
        return new EndpointOwnershipMerge(merged, changed, changed.Count == 0);
    }

    /// <summary>
    /// The ownership fields (named as in <see cref="FieldNames"/>) whose projection differs between
    /// <paramref name="before"/> and <paramref name="after"/>. No record compares as an empty one, and
    /// a missing list as an empty list.
    /// </summary>
    /// <param name="before">The stored record, or null.</param>
    /// <param name="after">The record as it would be stored.</param>
    public static IReadOnlyList<string> ChangedFields(EndpointMetadata? before, EndpointMetadata? after)
    {
        var left = JsonSerializer.SerializeToElement(Projection(Comparable(before)));
        var right = JsonSerializer.SerializeToElement(Projection(Comparable(after)));
        return FieldNames
            .Where(name => !string.Equals(
                left.GetProperty(name).GetRawText(),
                right.GetProperty(name).GetRawText(),
                StringComparison.Ordinal))
            .ToList();
    }

    /// <summary>A copy of <paramref name="metadata"/> (or an empty record) whose missing lists are empty, for comparing and versioning.</summary>
    private static EndpointMetadata Comparable(EndpointMetadata? metadata)
    {
        var copy = metadata is null ? new EndpointMetadata() : Copy(metadata);
        copy.TechnicalContacts ??= [];
        copy.RecordBindings ??= [];
        copy.CorrectionSettings ??= [];
        return copy;
    }

    private static EndpointMetadata Copy(EndpointMetadata source) => new()
    {
        EndpointId = source.EndpointId,
        EndpointOwner = source.EndpointOwner,
        EndpointOwnerTeam = source.EndpointOwnerTeam,
        EndpointOwnerEmail = source.EndpointOwnerEmail,
        IsHeartbeatEnabled = source.IsHeartbeatEnabled,
        EndpointHeartbeatStatus = source.EndpointHeartbeatStatus,
        TechnicalContacts = source.TechnicalContacts,
        Heartbeats = source.Heartbeats,
        SubscriptionStatus = source.SubscriptionStatus,
        SourceSystem = source.SourceSystem,
        RepositoryUrl = source.RepositoryUrl,
        TicketLinkTemplate = source.TicketLinkTemplate,
        AdapterMcpUrl = source.AdapterMcpUrl,
        RecordBindings = source.RecordBindings,
        CorrectionSettings = source.CorrectionSettings,
        ApprovalExpiryHours = source.ApprovalExpiryHours,
        Revision = source.Revision,
    };

    private static IEnumerable<(string? EventTypeId, string? PayloadPath, string? Entity)>? Bindings(EndpointMetadata metadata)
        => metadata.RecordBindings?.Select(b => ((string?)b.EventTypeId, (string?)b.PayloadPath, (string?)b.Entity));

    private static IEnumerable<(string? EventTypeId, string? PayloadPath, string? EvidenceRecordPath, string? EvidenceField)>? Corrections(EndpointMetadata metadata)
        => metadata.CorrectionSettings?.Select(s => ((string?)s.EventTypeId, (string?)s.PayloadPath, s.EvidenceRecordPath, s.EvidenceField));

    /// <summary>The event class of <paramref name="eventTypeId"/> on this platform, or null when it is not known here.</summary>
    private Type? EventClass(string eventTypeId)
        => _platform.EventTypes
            .FirstOrDefault(t => string.Equals(t.Id, eventTypeId, StringComparison.OrdinalIgnoreCase))
            ?.GetEventClassType();
}

/// <summary>
/// An ownership change: each field is either left out (keeps the stored value) or set, where a
/// set null clears the value and a set list replaces the whole list.
/// </summary>
public sealed class EndpointOwnershipPatch
{
    /// <summary>The owner's name.</summary>
    public PatchValue<string?> Owner { get; init; }

    /// <summary>The owning team.</summary>
    public PatchValue<string?> Team { get; init; }

    /// <summary>The owner's email address.</summary>
    public PatchValue<string?> Email { get; init; }

    /// <summary>The technical contacts; replaces the whole list.</summary>
    public PatchValue<IReadOnlyList<TechnicalContact>?> TechnicalContacts { get; init; }

    /// <summary>The business system the adapter integrates.</summary>
    public PatchValue<string?> SourceSystem { get; init; }

    /// <summary>The adapter's source repository.</summary>
    public PatchValue<string?> RepositoryUrl { get; init; }

    /// <summary>The ticket link template.</summary>
    public PatchValue<string?> TicketLinkTemplate { get; init; }

    /// <summary>The adapter's MCP address.</summary>
    public PatchValue<string?> AdapterMcpUrl { get; init; }

    /// <summary>The record bindings; replaces the whole list.</summary>
    public PatchValue<IReadOnlyList<RecordBinding>?> RecordBindings { get; init; }

    /// <summary>The correction settings; replaces the whole list.</summary>
    public PatchValue<IReadOnlyList<CorrectionSetting>?> CorrectionSettings { get; init; }

    /// <summary>The approval expiry in hours.</summary>
    public PatchValue<int?> ApprovalExpiryHours { get; init; }
}

/// <summary>One field of an <see cref="EndpointOwnershipPatch"/>: left out by default, or set to a value (null included).</summary>
/// <typeparam name="T">The field's type.</typeparam>
public readonly record struct PatchValue<T>
{
    /// <summary>A field set to <paramref name="value"/>; null clears it.</summary>
    /// <param name="value">The new value.</param>
    public PatchValue(T value)
    {
        IsSet = true;
        Value = value;
    }

    /// <summary>Whether the field is set. A field left out keeps the stored value.</summary>
    public bool IsSet { get; }

    /// <summary>The value the field is set to; null clears it.</summary>
    public T Value { get; }
}

/// <summary>Creates <see cref="PatchValue{T}"/> fields.</summary>
public static class PatchValue
{
    /// <summary>A field set to <paramref name="value"/>; null clears it.</summary>
    /// <typeparam name="T">The field's type.</typeparam>
    /// <param name="value">The new value.</param>
    public static PatchValue<T> Set<T>(T value) => new(value);
}

/// <summary>The result of <see cref="EndpointOwnershipEditor.Merge"/>.</summary>
/// <param name="Merged">The merged record, not yet validated or normalized.</param>
/// <param name="Changed">The ownership fields the patch changed.</param>
/// <param name="Unchanged">Whether no ownership field changed.</param>
public sealed record EndpointOwnershipMerge(EndpointMetadata Merged, IReadOnlyList<string> Changed, bool Unchanged);

/// <summary>The result of <see cref="EndpointOwnershipEditor.Prepare"/>.</summary>
/// <param name="Error">Why the ownership is invalid, or null when it is valid.</param>
/// <param name="Normalized">The record as it would be stored, or null when it is invalid.</param>
/// <param name="Changed">The ownership fields the normalized record changes.</param>
/// <param name="Unchanged">Whether the record is valid and changes no ownership field.</param>
public sealed record EndpointOwnershipWrite(string? Error, EndpointMetadata? Normalized, IReadOnlyList<string> Changed, bool Unchanged);
