#pragma warning disable CA1707, CA2007
using System.Collections.Generic;
using System.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.MessageStore.States;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// <see cref="EndpointOwnershipEditor"/>: the partial merge MCP uses, the version that guards it,
/// and the validation REST and MCP share.
/// </summary>
[TestClass]
public sealed class EndpointOwnershipEditorTests
{
    private const string Endpoint = "ep-a";

    private static EndpointMetadata Stored() => new()
    {
        EndpointId = Endpoint,
        EndpointOwner = "Owner",
        EndpointOwnerTeam = "Team",
        EndpointOwnerEmail = "owner@example.com",
        TechnicalContacts = [new TechnicalContact { Name = "A", Email = "a@example.com" }, new TechnicalContact { Name = "B", Email = "b@example.com" }],
        SourceSystem = "CRM",
        RepositoryUrl = "https://github.com/org/adapter",
        RecordBindings = [new RecordBinding { EventTypeId = nameof(OwnershipCustomerCreated), PayloadPath = "$.AccountId", Entity = "account" }],
        ApprovalExpiryHours = 24,
        IsHeartbeatEnabled = true,
        EndpointHeartbeatStatus = HeartbeatStatus.On,
        Heartbeats = [new NimBus.MessageStore.States.Heartbeat()],
        SubscriptionStatus = true,
    };

    [TestMethod]
    public void A_field_left_out_keeps_the_stored_value()
    {
        var merge = EndpointOwnershipEditor.Merge(Endpoint, Stored(), new EndpointOwnershipPatch { Team = PatchValue.Set<string?>("New team") });

        Assert.AreEqual("Owner", merge.Merged.EndpointOwner);
        Assert.AreEqual("New team", merge.Merged.EndpointOwnerTeam);
        Assert.AreEqual("CRM", merge.Merged.SourceSystem);
        Assert.AreEqual(2, merge.Merged.TechnicalContacts!.Count);
        CollectionAssert.AreEqual(new[] { "team" }, merge.Changed.ToArray());
        Assert.IsFalse(merge.Unchanged);
    }

    [TestMethod]
    public void An_explicit_null_clears_the_field()
    {
        var merge = EndpointOwnershipEditor.Merge(Endpoint, Stored(), new EndpointOwnershipPatch
        {
            SourceSystem = PatchValue.Set<string?>(null),
            ApprovalExpiryHours = PatchValue.Set<int?>(null),
        });

        Assert.IsNull(merge.Merged.SourceSystem);
        Assert.IsNull(merge.Merged.ApprovalExpiryHours);
        CollectionAssert.AreEquivalent(new[] { "sourceSystem", "approvalExpiryHours" }, merge.Changed.ToArray());
    }

    [TestMethod]
    public void A_list_replaces_the_whole_list()
    {
        var merge = EndpointOwnershipEditor.Merge(Endpoint, Stored(), new EndpointOwnershipPatch
        {
            TechnicalContacts = PatchValue.Set<IReadOnlyList<TechnicalContact>?>([new TechnicalContact { Name = "C", Email = "c@example.com" }]),
        });

        Assert.AreEqual(1, merge.Merged.TechnicalContacts!.Count);
        Assert.AreEqual("C", merge.Merged.TechnicalContacts[0].Name);
    }

    [TestMethod]
    public void Fields_that_are_not_ownership_are_kept()
    {
        var stored = Stored();

        var merged = EndpointOwnershipEditor.Merge(Endpoint, stored, new EndpointOwnershipPatch { Owner = PatchValue.Set<string?>("Other") }).Merged;

        Assert.AreEqual(true, merged.IsHeartbeatEnabled);
        Assert.AreEqual(HeartbeatStatus.On, merged.EndpointHeartbeatStatus);
        Assert.AreSame(stored.Heartbeats, merged.Heartbeats);
        Assert.AreEqual(true, merged.SubscriptionStatus);
        Assert.AreEqual("Owner", stored.EndpointOwner, "The stored record is not changed.");
    }

    [TestMethod]
    public void The_merge_copies_every_property_of_the_record()
    {
        // A property added to EndpointMetadata later must not be dropped by an ownership write.
        var stored = Stored();
        stored.TicketLinkTemplate = "https://tickets.example.com/{ticketId}";
        stored.AdapterMcpUrl = "https://adapter.example.com/mcp";
        stored.CorrectionSettings = [new CorrectionSetting { EventTypeId = "x", PayloadPath = "$.y" }];
        stored.Revision = "rev-42";

        var merged = EndpointOwnershipEditor.Merge(Endpoint, stored, new EndpointOwnershipPatch()).Merged;

        foreach (var property in typeof(EndpointMetadata).GetProperties().Where(p => p.CanWrite))
        {
            Assert.AreEqual(property.GetValue(stored), property.GetValue(merged), property.Name);
        }
    }

    [TestMethod]
    public void Revision_does_not_affect_ownership_version_or_projection()
    {
        var first = Stored();
        first.Revision = "rev-1";
        var second = Stored();
        second.Revision = "rev-2";

        Assert.AreEqual(EndpointOwnershipEditor.Version(first), EndpointOwnershipEditor.Version(second));

        var projectionJson = System.Text.Json.JsonSerializer.Serialize(EndpointOwnershipEditor.Projection(first));
        Assert.IsFalse(projectionJson.Contains("rev-1", System.StringComparison.Ordinal), "Revision must not appear in ownership projection.");
        Assert.IsFalse(projectionJson.Contains("revision", System.StringComparison.OrdinalIgnoreCase), "Revision property must not appear in ownership projection.");
    }

    [TestMethod]
    public void An_empty_patch_is_unchanged()
    {
        var merge = EndpointOwnershipEditor.Merge(Endpoint, Stored(), new EndpointOwnershipPatch { Owner = PatchValue.Set<string?>("Owner") });

        Assert.IsTrue(merge.Unchanged);
        Assert.AreEqual(0, merge.Changed.Count);
    }

    [TestMethod]
    public void Merging_onto_nothing_stored_starts_an_empty_record()
    {
        var merge = EndpointOwnershipEditor.Merge(Endpoint, null, new EndpointOwnershipPatch { Owner = PatchValue.Set<string?>("Owner") });

        Assert.AreEqual(Endpoint, merge.Merged.EndpointId);
        Assert.AreEqual("Owner", merge.Merged.EndpointOwner);
        CollectionAssert.AreEqual(new[] { "owner" }, merge.Changed.ToArray());
    }

    [TestMethod]
    public void The_version_is_deterministic_and_the_same_for_no_record_and_an_empty_one()
    {
        Assert.AreEqual(EndpointOwnershipEditor.Version(null), EndpointOwnershipEditor.Version(null));
        Assert.AreEqual(EndpointOwnershipEditor.Version(null), EndpointOwnershipEditor.Version(new EndpointMetadata { EndpointId = Endpoint }));
        Assert.AreEqual(EndpointOwnershipEditor.Version(Stored()), EndpointOwnershipEditor.Version(Stored()));
        Assert.AreEqual(43, EndpointOwnershipEditor.Version(null).Length, "base64url of SHA-256 without padding.");
        Assert.IsFalse(EndpointOwnershipEditor.Version(null).Contains('=', System.StringComparison.Ordinal));
    }

    [TestMethod]
    public void The_version_changes_with_ownership_but_not_with_heartbeat_state()
    {
        var stored = Stored();
        var version = EndpointOwnershipEditor.Version(stored);

        stored.SubscriptionStatus = false;
        stored.Heartbeats = null;
        Assert.AreEqual(version, EndpointOwnershipEditor.Version(stored));

        stored.EndpointOwnerTeam = "Other team";
        Assert.AreNotEqual(version, EndpointOwnershipEditor.Version(stored));
    }

    [TestMethod]
    public void Validate_passes_the_stored_correction_settings_on()
    {
        // A stored correctable field on an event type this WebApp does not know must not block an
        // unrelated edit.
        var editor = new EndpointOwnershipEditor(new OwnershipPlatform());
        var stored = Stored();
        stored.CorrectionSettings = [new CorrectionSetting { EventTypeId = "UnknownHere", PayloadPath = "$.Field" }];
        var merged = EndpointOwnershipEditor.Merge(Endpoint, stored, new EndpointOwnershipPatch { Owner = PatchValue.Set<string?>("Other") }).Merged;

        Assert.IsNull(editor.Validate(merged, stored));
        Assert.IsNotNull(editor.Validate(merged, existing: null));
    }

    [TestMethod]
    public void Validate_checks_the_merged_record_as_a_whole()
    {
        var editor = new EndpointOwnershipEditor(new OwnershipPlatform());
        var merged = EndpointOwnershipEditor.Merge(Endpoint, Stored(), new EndpointOwnershipPatch
        {
            ApprovalExpiryHours = PatchValue.Set<int?>(721),
        }).Merged;

        Assert.AreEqual(
            $"Approval requests expire after 1 to {EndpointMetadata.MaximumApprovalExpiryHours} hours; leave it empty for {EndpointMetadata.DefaultApprovalExpiryHours}.",
            editor.Validate(merged, Stored()));
    }

    [TestMethod]
    public void Normalize_trims_code_location_and_keeps_other_fields()
    {
        var editor = new EndpointOwnershipEditor(new OwnershipPlatform());
        var stored = Stored();
        stored.SourceSystem = "  CRM  ";
        stored.RepositoryUrl = "   ";
        stored.TechnicalContacts = null;

        var normalized = editor.Normalize(stored);

        Assert.AreEqual("CRM", normalized.SourceSystem);
        Assert.IsNull(normalized.RepositoryUrl);
        Assert.AreEqual(0, normalized.TechnicalContacts!.Count);
        Assert.AreEqual(true, normalized.SubscriptionStatus);
        Assert.AreEqual("  CRM  ", stored.SourceSystem, "The input is not changed.");
    }

    [TestMethod]
    public void Clearing_an_empty_list_with_null_is_unchanged()
    {
        var stored = Stored();
        stored.CorrectionSettings = [];

        var merge = EndpointOwnershipEditor.Merge(Endpoint, stored, new EndpointOwnershipPatch
        {
            CorrectionSettings = PatchValue.Set<IReadOnlyList<CorrectionSetting>?>(null),
        });

        Assert.IsTrue(merge.Unchanged);
        Assert.AreEqual(0, merge.Changed.Count);
    }

    [TestMethod]
    public void A_missing_list_and_an_empty_one_compare_and_version_the_same()
    {
        // A heartbeat write can leave the lists null; Normalize always writes empty lists.
        var withNullLists = new EndpointMetadata { EndpointId = Endpoint, EndpointOwner = "Owner" };
        var withEmptyLists = new EndpointMetadata { EndpointId = Endpoint, EndpointOwner = "Owner", TechnicalContacts = [], RecordBindings = [], CorrectionSettings = [] };

        Assert.AreEqual(0, EndpointOwnershipEditor.ChangedFields(withNullLists, withEmptyLists).Count);
        Assert.AreEqual(0, EndpointOwnershipEditor.ChangedFields(null, new EndpointMetadata { TechnicalContacts = [], RecordBindings = [], CorrectionSettings = [] }).Count);
        Assert.AreEqual(EndpointOwnershipEditor.Version(withNullLists), EndpointOwnershipEditor.Version(withEmptyLists));
    }

    [TestMethod]
    public void Prepare_reports_changes_against_the_normalized_record()
    {
        var editor = new EndpointOwnershipEditor(new OwnershipPlatform());
        var stored = Stored();
        var merged = EndpointOwnershipEditor.Merge(Endpoint, stored, new EndpointOwnershipPatch
        {
            SourceSystem = PatchValue.Set<string?>("  CRM  "),
            TechnicalContacts = PatchValue.Set<IReadOnlyList<TechnicalContact>?>([new TechnicalContact { Name = "A", Email = "a@example.com" }, new TechnicalContact { Name = "B", Email = "b@example.com" }]),
            CorrectionSettings = PatchValue.Set<IReadOnlyList<CorrectionSetting>?>(null),
        }).Merged;

        var write = editor.Prepare(merged, stored);

        Assert.IsNull(write.Error);
        Assert.IsNotNull(write.Normalized);
        Assert.AreEqual("CRM", write.Normalized.SourceSystem);
        Assert.IsTrue(write.Unchanged);
        Assert.AreEqual(0, write.Changed.Count);
    }

    [TestMethod]
    public void Prepare_reports_the_fields_that_change_after_normalization()
    {
        var editor = new EndpointOwnershipEditor(new OwnershipPlatform());
        var merged = EndpointOwnershipEditor.Merge(Endpoint, Stored(), new EndpointOwnershipPatch { Team = PatchValue.Set<string?>("New team") }).Merged;

        var write = editor.Prepare(merged, Stored());

        CollectionAssert.AreEqual(new[] { "team" }, write.Changed.ToArray());
        Assert.IsFalse(write.Unchanged);
    }

    [TestMethod]
    public void Prepare_returns_the_validation_error_without_normalizing()
    {
        var editor = new EndpointOwnershipEditor(new OwnershipPlatform());
        var merged = EndpointOwnershipEditor.Merge(Endpoint, Stored(), new EndpointOwnershipPatch { ApprovalExpiryHours = PatchValue.Set<int?>(0) }).Merged;

        var write = editor.Prepare(merged, Stored());

        Assert.IsNotNull(write.Error);
        Assert.IsNull(write.Normalized);
    }

    [TestMethod]
    public void The_projection_of_no_record_is_null()
        => Assert.IsNull(EndpointOwnershipEditor.Projection(null));

    /// <summary>An event type the correction settings can name.</summary>
    public class OwnershipCustomerCreated : Event
    {
        public string AccountId { get; set; } = string.Empty;
    }

    private sealed class OwnershipPlatform : IPlatform
    {
        public IEnumerable<IEndpoint> Endpoints => [];
        public IEnumerable<IEventType> EventTypes => [new EventType<OwnershipCustomerCreated>()];
        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => [];
        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => [];
    }
}
