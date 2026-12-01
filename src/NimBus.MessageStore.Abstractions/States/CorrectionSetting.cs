namespace NimBus.MessageStore.States;

/// <summary>
/// A correction setting (Spec 051 §4): for one event type, the value at <see cref="PayloadPath"/>
/// may be named as wrong in an approval request. A person supplies the corrected value; NimBus
/// never takes it from the caller. The setting may bind one evidence source, a field of the record
/// that a <see cref="RecordBinding"/> of the same event type identifies; a caller may attach
/// evidence only to a path that has one. Owner-edited, audited with the endpoint's metadata.
/// </summary>
public class CorrectionSetting
{
    /// <summary>The event type whose messages may be corrected at this path.</summary>
    public string EventTypeId { get; set; } = null!;

    /// <summary>A dotted JSON path to one value in the payload, for example <c>$.CountryCode</c>.</summary>
    public string PayloadPath { get; set; } = null!;

    /// <summary>
    /// The evidence source's record: the <see cref="RecordBinding.PayloadPath"/> of a record binding
    /// of the same event type. Null when the path has no evidence source.
    /// </summary>
    public string? EvidenceRecordPath { get; set; }

    /// <summary>The evidence source's field of that record, for example <c>country</c>. Set with <see cref="EvidenceRecordPath"/>.</summary>
    public string? EvidenceField { get; set; }
}
