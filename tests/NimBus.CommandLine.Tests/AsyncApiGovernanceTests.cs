#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel.DataAnnotations;
using System.IO;
using System.Linq;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using Newtonsoft.Json.Linq;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using CoreAsyncApiFormat = NimBus.Core.Events.AsyncApiFormat;
using ServiceBusAsyncApiExporter = NimBus.ServiceBus.AsyncApi.AsyncApiExporter;

namespace NimBus.CommandLine.Tests;

// Covers issue #69 governance follow-ups (AF-98): `nb asyncapi validate|diff`, the exit-code
// runner, and the expanded attribute/fluent enrichment surface.
[TestClass]
public sealed class AsyncApiGovernanceTests
{
    private static JObject Doc(IPlatform platform, AsyncApiEnrichmentRegistry? enrichment = null) =>
        JObject.Parse(ServiceBusAsyncApiExporter.Serialize(platform, CoreAsyncApiFormat.Json, enrichment));

    // ---------------- validate ----------------

    [TestMethod]
    public void Validate_WellFormedDocument_IsValid()
    {
        var result = AsyncApiValidator.Validate(Doc(new NimBus.PlatformConfiguration()));
        Assert.IsTrue(result.IsValid, string.Join("; ", result.Errors));
    }

    [TestMethod]
    public void Validate_YamlRoundTrip_IsValid()
    {
        var yaml = ServiceBusAsyncApiExporter.Serialize(new NimBus.PlatformConfiguration(), CoreAsyncApiFormat.Yaml);
        var result = AsyncApiValidator.Validate(AsyncApiDocumentLoader.Parse(yaml, asJson: false));
        Assert.IsTrue(result.IsValid, string.Join("; ", result.Errors));
    }

    [TestMethod]
    public void Validate_WrongVersion_IsInvalid()
    {
        var doc = Doc(new NimBus.PlatformConfiguration());
        doc["asyncapi"] = "2.0.0";

        var result = AsyncApiValidator.Validate(doc);
        Assert.IsFalse(result.IsValid);
        Assert.Contains(e => e.Contains("3.0.0", StringComparison.Ordinal), result.Errors);
    }

    [TestMethod]
    public void Validate_DanglingSchemaRef_IsInvalid()
    {
        var doc = Doc(new NimBus.PlatformConfiguration());
        var message = ((JObject)doc["components"]!["messages"]!).Properties().First().Value;
        message["payload"] = new JObject { ["$ref"] = "#/components/schemas/DoesNotExist" };

        var result = AsyncApiValidator.Validate(doc);
        Assert.IsFalse(result.IsValid);
        Assert.Contains(e => e.Contains("DoesNotExist", StringComparison.Ordinal), result.Errors);
    }

    [TestMethod]
    public void Validate_PayloadRefIntoMessagesSection_IsRejected()
    {
        // A payload $ref must resolve under #/components/schemas, not #/components/messages.
        var doc = Doc(new NimBus.PlatformConfiguration());
        var messages = (JObject)doc["components"]!["messages"]!;
        var firstMessageName = messages.Properties().First().Name;
        messages[firstMessageName]!["payload"] = new JObject { ["$ref"] = $"#/components/messages/{firstMessageName}" };

        var result = AsyncApiValidator.Validate(doc);
        Assert.IsFalse(result.IsValid);
        Assert.Contains(e => e.Contains("payload", StringComparison.Ordinal)
            && e.Contains("#/components/schemas/", StringComparison.Ordinal), result.Errors);
    }

    [TestMethod]
    public void Validate_OperationDirectComponentMessageRef_IsValid()
    {
        var doc = Doc(new NimBus.PlatformConfiguration());
        doc["operations"]!["StorefrontEndpoint_send_OrderPlaced"]!["messages"] =
            new JArray(new JObject { ["$ref"] = "#/components/messages/OrderPlaced" });

        var result = AsyncApiValidator.Validate(doc);
        Assert.IsTrue(result.IsValid, string.Join("; ", result.Errors));
    }

    // ---------------- diff: additive vs breaking ----------------

    [TestMethod]
    public void Diff_AdditiveOnly_IsNotBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        ((JObject)updated["channels"]!)["NewEndpoint"] = new JObject { ["address"] = "NewEndpoint" };
        ((JObject)updated["components"]!["schemas"]!["OrderPlaced"]!["properties"]!)["extra"] =
            new JObject { ["type"] = "string" };

        var result = AsyncApiDiff.Diff(baseline, updated);
        Assert.IsFalse(result.HasBreaking);
        Assert.Contains(c => c.Kind == ChangeKind.Added, result.Changes);
    }

    [TestMethod]
    public void Diff_RemovedSchema_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        ((JObject)updated["components"]!["schemas"]!).Remove("OrderPlaced");

        var result = AsyncApiDiff.Diff(baseline, updated);
        Assert.IsTrue(result.HasBreaking);
        Assert.Contains(c => c.Category == "schemas" && c.Kind == ChangeKind.Removed && c.Breaking, result.Changes);
    }

    [TestMethod]
    public void Diff_RemovedProperty_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        ((JObject)updated["components"]!["schemas"]!["OrderPlaced"]!["properties"]!).Remove("customerId");

        Assert.IsTrue(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_NewlyRequiredProperty_IsBreaking()
    {
        var oldSchema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["x"] = new JObject { ["type"] = "string" } },
        };
        var newSchema = (JObject)oldSchema.DeepClone();
        newSchema["required"] = new JArray("x");

        Assert.IsTrue(AsyncApiDiff.Diff(WrapSchema("E", oldSchema), WrapSchema("E", newSchema)).HasBreaking);
    }

    [TestMethod]
    public void Diff_ScalarFormatChange_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        // totalAmount: number → integer/int64 (effective shape change).
        updated["components"]!["schemas"]!["OrderPlaced"]!["properties"]!["totalAmount"] =
            new JObject { ["type"] = "integer", ["format"] = "int64" };

        Assert.IsTrue(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_ScalarToRefChange_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["components"]!["schemas"]!["OrderPlaced"]!["properties"]!["currencyCode"] =
            new JObject { ["$ref"] = "#/components/schemas/NimBusMessageHeaders" };

        Assert.IsTrue(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_ArrayItemsTypeChange_IsBreaking()
    {
        var oldSchema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["tags"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "string" } } },
        };
        var newSchema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["tags"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "integer" } } },
        };

        Assert.IsTrue(AsyncApiDiff.Diff(WrapSchema("E", oldSchema), WrapSchema("E", newSchema)).HasBreaking);
    }

    [TestMethod]
    public void Diff_ArrayItemsRemovedEnumValue_IsBreaking()
    {
        var oldSchema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject
            {
                ["statuses"] = new JObject
                {
                    ["type"] = "array",
                    ["items"] = new JObject { ["type"] = "string", ["enum"] = new JArray { "A", "B" } },
                },
            },
        };
        var newSchema = (JObject)oldSchema.DeepClone();
        newSchema["properties"]!["statuses"]!["items"]!["enum"] = new JArray { "A" };

        var result = AsyncApiDiff.Diff(WrapSchema("E", oldSchema), WrapSchema("E", newSchema));
        Assert.IsTrue(result.HasBreaking);
        Assert.Contains(c => c.Path.EndsWith("statuses.items.enum.B", StringComparison.Ordinal)
            && c.Breaking, result.Changes);
    }

    [TestMethod]
    public void Diff_RemovedEnumValue_IsBreaking()
    {
        var oldSchema = SchemaWithEnum("A", "B");
        var newSchema = SchemaWithEnum("A");
        Assert.IsTrue(AsyncApiDiff.Diff(WrapSchema("E", oldSchema), WrapSchema("E", newSchema)).HasBreaking);
    }

    [TestMethod]
    public void Diff_AddedEnumValue_IsNotBreaking()
    {
        var oldSchema = SchemaWithEnum("A");
        var newSchema = SchemaWithEnum("A", "B");
        Assert.IsFalse(AsyncApiDiff.Diff(WrapSchema("E", oldSchema), WrapSchema("E", newSchema)).HasBreaking);
    }

    [TestMethod]
    public void Diff_RootSchemaRemovedEnumValue_IsBreaking()
    {
        // A component schema that is itself an enum (e.g. components.schemas.Status).
        var oldSchema = new JObject { ["type"] = "string", ["enum"] = new JArray("A", "B") };
        var newSchema = new JObject { ["type"] = "string", ["enum"] = new JArray("A") };
        Assert.IsTrue(AsyncApiDiff.Diff(WrapSchema("Status", oldSchema), WrapSchema("Status", newSchema)).HasBreaking);
    }

    [TestMethod]
    public void Diff_RootSchemaAddedEnumValue_IsNotBreaking()
    {
        var oldSchema = new JObject { ["type"] = "string", ["enum"] = new JArray("A") };
        var newSchema = new JObject { ["type"] = "string", ["enum"] = new JArray("A", "B") };
        Assert.IsFalse(AsyncApiDiff.Diff(WrapSchema("Status", oldSchema), WrapSchema("Status", newSchema)).HasBreaking);
    }

    [TestMethod]
    public void Diff_RootSchemaTypeChange_IsBreaking()
    {
        // A component schema whose own effective shape changes (scalar type/format).
        var oldSchema = new JObject { ["type"] = "string" };
        var newSchema = new JObject { ["type"] = "integer", ["format"] = "int32" };
        Assert.IsTrue(AsyncApiDiff.Diff(WrapSchema("Amount", oldSchema), WrapSchema("Amount", newSchema)).HasBreaking);
    }

    [TestMethod]
    public void Diff_DescriptionOnlyChange_IsNotBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["components"]!["schemas"]!["OrderPlaced"]!["description"] = "New docs.";

        Assert.IsFalse(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_RootSchemaMetadataOnlyChange_IsReportedNonBreaking()
    {
        // A component schema whose ONLY change is root metadata (title/description/deprecated) must be
        // classified as a non-breaking change, not swallowed so `diff` prints "No differences".
        var oldSchema = new JObject { ["type"] = "object", ["description"] = "old docs" };
        var newSchema = new JObject
        {
            ["type"] = "object",
            ["description"] = "new docs",
            ["title"] = "Order",
            ["deprecated"] = true,
        };

        var result = AsyncApiDiff.Diff(WrapSchema("Order", oldSchema), WrapSchema("Order", newSchema));
        Assert.IsNotEmpty(result.Changes);
        Assert.Contains(c => c.Category == "schemas"
            && c.Path.EndsWith("Order.description", StringComparison.Ordinal) && !c.Breaking, result.Changes);
        Assert.Contains(c => c.Path.EndsWith("Order.title", StringComparison.Ordinal) && !c.Breaking, result.Changes);
        Assert.Contains(c => c.Path.EndsWith("Order.deprecated", StringComparison.Ordinal) && !c.Breaking, result.Changes);
        Assert.IsFalse(result.HasBreaking);
    }

    [TestMethod]
    public void Diff_PropertyMinimumTightened_IsBreaking()
    {
        // [Range] lower bound raised: values valid before are now rejected → breaking.
        var oldSchema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["qty"] = new JObject { ["type"] = "integer", ["format"] = "int32", ["minimum"] = 1 } },
        };
        var newSchema = (JObject)oldSchema.DeepClone();
        newSchema["properties"]!["qty"]!["minimum"] = 5;

        var result = AsyncApiDiff.Diff(WrapSchema("E", oldSchema), WrapSchema("E", newSchema));
        Assert.IsTrue(result.HasBreaking);
        Assert.Contains(c => c.Path.EndsWith("qty.minimum", StringComparison.Ordinal) && c.Breaking, result.Changes);
    }

    [TestMethod]
    public void Diff_PropertyMaximumRelaxed_IsReportedNonBreaking()
    {
        // [Range] upper bound raised: previously-valid values still valid, more now allowed → additive.
        var oldSchema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["qty"] = new JObject { ["type"] = "integer", ["format"] = "int32", ["maximum"] = 10 } },
        };
        var newSchema = (JObject)oldSchema.DeepClone();
        newSchema["properties"]!["qty"]!["maximum"] = 100;

        var result = AsyncApiDiff.Diff(WrapSchema("E", oldSchema), WrapSchema("E", newSchema));
        Assert.Contains(c => c.Path.EndsWith("qty.maximum", StringComparison.Ordinal) && !c.Breaking, result.Changes);
        Assert.IsFalse(result.HasBreaking);
    }

    [TestMethod]
    public void Diff_PropertyDescriptionChanged_IsReportedNonBreaking()
    {
        // Reviewer's core concern: a property metadata change must be classified, not swallowed as "No differences".
        var oldSchema = new JObject
        {
            ["type"] = "object",
            ["properties"] = new JObject { ["qty"] = new JObject { ["type"] = "integer", ["description"] = "old docs" } },
        };
        var newSchema = (JObject)oldSchema.DeepClone();
        newSchema["properties"]!["qty"]!["description"] = "new docs";

        var result = AsyncApiDiff.Diff(WrapSchema("E", oldSchema), WrapSchema("E", newSchema));
        Assert.IsNotEmpty(result.Changes);
        Assert.Contains(c => c.Path.EndsWith("qty.description", StringComparison.Ordinal) && !c.Breaking, result.Changes);
        Assert.IsFalse(result.HasBreaking);
    }

    [TestMethod]
    public void Diff_ChangedChannel_MessageRefRemoved_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        ((JObject)updated["channels"]!["StorefrontEndpoint"]!["messages"]!).Remove("OrderPlaced");

        var result = AsyncApiDiff.Diff(baseline, updated);
        Assert.IsTrue(result.HasBreaking);
        Assert.Contains(c => c.Category == "channels" && c.Kind == ChangeKind.Removed && c.Breaking, result.Changes);
    }

    [TestMethod]
    public void Diff_ChangedChannel_MessageRefRetargeted_IsBreaking()
    {
        // A same-key channel message whose $ref is retargeted to a different component message changes
        // the channel/message contract even though the message key is unchanged — must be Changed + breaking,
        // never swallowed as "No differences".
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["channels"]!["StorefrontEndpoint"]!["messages"]!["OrderPlaced"] =
            new JObject { ["$ref"] = "#/components/messages/OrderCancelled" };

        var result = AsyncApiDiff.Diff(baseline, updated);
        Assert.IsTrue(result.HasBreaking);
        Assert.Contains(c => c.Category == "channels" && c.Kind == ChangeKind.Changed && c.Breaking
            && c.Path.EndsWith("messages.OrderPlaced", StringComparison.Ordinal), result.Changes);
    }

    [TestMethod]
    public void Diff_ChangedChannel_BindingsChange_IsNotBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["channels"]!["StorefrontEndpoint"]!["x-servicebus"]!["duplicateDetectionHistoryTimeWindow"] = "PT20M";

        var result = AsyncApiDiff.Diff(baseline, updated);
        Assert.IsFalse(result.HasBreaking);
        Assert.Contains(c => c.Category == "channels" && c.Kind == ChangeKind.Changed && !c.Breaking, result.Changes);
    }

    [TestMethod]
    public void Diff_ChangedOperation_MessageAssociationRemoved_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        ((JArray)updated["operations"]!["StorefrontEndpoint_send_OrderPlaced"]!["messages"]!).Clear();

        Assert.IsTrue(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_ChangedOperation_ActionFlip_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["operations"]!["StorefrontEndpoint_send_OrderPlaced"]!["action"] = "receive";

        Assert.IsTrue(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_ChangedOperation_ChannelRetarget_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["operations"]!["StorefrontEndpoint_send_OrderPlaced"]!["channel"] =
            new JObject { ["$ref"] = "#/channels/BillingEndpoint" };

        Assert.IsTrue(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_ChangedMessage_PayloadRetarget_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["components"]!["messages"]!["OrderPlaced"]!["payload"] =
            new JObject { ["$ref"] = "#/components/schemas/NimBusMessageHeaders" };

        Assert.IsTrue(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_ChangedMessage_RequiresSessionChange_IsBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["components"]!["messages"]!["OrderPlaced"]!["x-servicebus"]!["requiresSession"] = false;

        Assert.IsTrue(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    [TestMethod]
    public void Diff_ChangedMessage_TitleOnly_IsNotBreaking()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        updated["components"]!["messages"]!["OrderPlaced"]!["title"] = "Renamed";

        Assert.IsFalse(AsyncApiDiff.Diff(baseline, updated).HasBreaking);
    }

    // ---------------- enrichment mapping ----------------

    [TestMethod]
    public void Enrichment_FluentValues_SurfaceInDocument()
    {
        var platform = new FakePlatform(new FakeEndpoint("Ep", produces: new[] { typeof(EnrichEvent) }));
        var registry = new AsyncApiEnrichmentRegistry();
        var options = registry.For(typeof(EnrichEvent));
        options.Title = "Enriched";
        options.Summary = "A summary";
        options.Owner = "alice";
        options.Team = "payments";
        options.BusinessCapability = "billing";
        options.Version = "2";
        options.Deprecated = true;
        options.ExternalDocsUrl = "https://docs.example.com/enrich";
        options.Tags.Add("gov");
        options.Examples.Add(new AsyncApiMessageExample { Name = "ex1", Payload = new Dictionary<string, object> { ["id"] = "x" } });
        options.Examples.Add(new AsyncApiMessageExample
        {
            Name = "readonly",
            Payload = new ReadOnlyDictionary<string, object>(
                new Dictionary<string, object> { ["id"] = "ro", ["count"] = 2 }),
        });
        options.Examples.Add(new AsyncApiMessageExample
        {
            Name = "jobject",
            Payload = new JObject
            {
                ["id"] = "j",
                ["nested"] = new JObject { ["ok"] = true },
            },
        });

        var doc = Doc(platform, registry);
        var message = doc["components"]!["messages"]!["EnrichEvent"]!;

        Assert.AreEqual("Enriched", message["title"]!.Value<string>());
        Assert.AreEqual("A summary", message["summary"]!.Value<string>());
        Assert.AreEqual("alice", message["x-nimbus-governance"]!["owner"]!.Value<string>());
        Assert.AreEqual("payments", message["x-nimbus-governance"]!["team"]!.Value<string>());
        Assert.AreEqual("billing", message["x-nimbus-governance"]!["businessCapability"]!.Value<string>());
        Assert.AreEqual("2", message["x-nimbus-governance"]!["version"]!.Value<string>());
        Assert.IsTrue(message["x-nimbus-governance"]!["deprecated"]!.Value<bool>());
        Assert.AreEqual("https://docs.example.com/enrich", message["externalDocs"]!["url"]!.Value<string>());
        Assert.Contains(n => n == "gov", message["tags"]!.Select(t => t["name"]!.Value<string>()));
        Assert.Contains(e => e["name"]!.Value<string>() == "ex1", message["examples"]!);
        var examples = message["examples"]!.Cast<JObject>().ToList();
        Assert.AreEqual("x", ExamplePayload(examples, "ex1")["id"]!.Value<string>());
        Assert.AreEqual("ro", ExamplePayload(examples, "readonly")["id"]!.Value<string>());
        Assert.AreEqual(2, ExamplePayload(examples, "readonly")["count"]!.Value<int>());
        Assert.AreEqual("j", ExamplePayload(examples, "jobject")["id"]!.Value<string>());
        Assert.IsTrue(ExamplePayload(examples, "jobject")["nested"]!["ok"]!.Value<bool>());

        // deprecated marker lives on the schema object, not the message object.
        Assert.IsTrue(doc["components"]!["schemas"]!["EnrichEvent"]!["deprecated"]!.Value<bool>());
        Assert.IsNull(message["deprecated"]);
    }

    [TestMethod]
    public void Enrichment_CustomName_SurfacesOnMessageAndSchemaTitle()
    {
        var platform = new FakePlatform(new FakeEndpoint("Ep", produces: new[] { typeof(EnrichEvent) }));
        var registry = new AsyncApiEnrichmentRegistry();
        registry.For(typeof(EnrichEvent)).Name = "CustomerOnboarded";

        var doc = Doc(platform, registry);

        Assert.AreEqual("CustomerOnboarded", doc["components"]!["messages"]!["EnrichEvent"]!["name"]!.Value<string>());
        Assert.AreEqual("CustomerOnboarded", doc["components"]!["schemas"]!["EnrichEvent"]!["title"]!.Value<string>());
        // Component keys are unchanged so the payload $ref still resolves.
        Assert.AreEqual("#/components/schemas/EnrichEvent", doc["components"]!["messages"]!["EnrichEvent"]!["payload"]!["$ref"]!.Value<string>());
        Assert.IsTrue(AsyncApiValidator.Validate(doc).IsValid);
    }

    [TestMethod]
    public void Enrichment_MergePrecedence_FluentWinsScalars_TagsUnion()
    {
        var platform = new FakePlatform(new FakeEndpoint("Ep", produces: new[] { typeof(AttributedEvent) }));
        var registry = new AsyncApiEnrichmentRegistry();
        var options = registry.For(typeof(AttributedEvent));
        options.Title = "Fluent";
        options.Tags.Add("b");

        var message = Doc(platform, registry)["components"]!["messages"]!["AttributedEvent"]!;

        Assert.AreEqual("Fluent", message["title"]!.Value<string>());
        var tags = message["tags"]!.Select(t => t["name"]!.Value<string>()).ToList();
        Assert.AreSequenceEqual(new[] { "a", "b" }, tags);
    }

    [TestMethod]
    public void Enrichment_ExtendedAttribute_SurfacesWithoutFluent()
    {
        var platform = new FakePlatform(new FakeEndpoint("Ep", produces: new[] { typeof(AttributedEvent) }));
        var message = Doc(platform)["components"]!["messages"]!["AttributedEvent"]!;

        Assert.AreEqual("acme", message["x-nimbus-governance"]!["owner"]!.Value<string>());
        Assert.AreEqual("1.0", message["x-nimbus-governance"]!["version"]!.Value<string>());
        Assert.AreEqual("CustomAttrName", message["name"]!.Value<string>());
    }

    // ---------------- exit-code runner (F2) ----------------

    [TestMethod]
    public void RunValidate_ValidDocument_ReturnsZero()
    {
        var path = WriteTempDoc(ServiceBusAsyncApiExporter.Serialize(new NimBus.PlatformConfiguration(), CoreAsyncApiFormat.Yaml), ".yaml");
        try
        {
            Assert.AreEqual(0, AsyncApiCli.RunValidate(path, new StringWriter()));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void RunValidate_DanglingRef_ReturnsNonZeroAndNamesRef()
    {
        var doc = Doc(new NimBus.PlatformConfiguration());
        doc["components"]!["messages"]!["OrderPlaced"]!["payload"] = new JObject { ["$ref"] = "#/components/schemas/Nope" };
        var path = WriteTempDoc(doc.ToString(), ".json");
        try
        {
            var writer = new StringWriter();
            Assert.AreNotEqual(0, AsyncApiCli.RunValidate(path, writer));
            Assert.Contains("Nope", writer.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [TestMethod]
    public void RunDiff_AdditiveOnly_ReturnsZero()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        ((JObject)updated["channels"]!)["NewEndpoint"] = new JObject { ["address"] = "NewEndpoint" };

        var oldPath = WriteTempDoc(baseline.ToString(), ".json");
        var newPath = WriteTempDoc(updated.ToString(), ".json");
        try
        {
            Assert.AreEqual(0, AsyncApiCli.RunDiff(oldPath, newPath, new StringWriter()));
        }
        finally
        {
            File.Delete(oldPath);
            File.Delete(newPath);
        }
    }

    [TestMethod]
    public void RunDiff_BreakingChange_ReturnsNonZeroAndListsIt()
    {
        var baseline = Doc(new NimBus.PlatformConfiguration());
        var updated = (JObject)baseline.DeepClone();
        ((JObject)updated["channels"]!).Remove("StorefrontEndpoint");

        var oldPath = WriteTempDoc(baseline.ToString(), ".json");
        var newPath = WriteTempDoc(updated.ToString(), ".json");
        try
        {
            var writer = new StringWriter();
            Assert.AreNotEqual(0, AsyncApiCli.RunDiff(oldPath, newPath, writer));
            Assert.Contains("BREAKING", writer.ToString(), StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(oldPath);
            File.Delete(newPath);
        }
    }

    // ---------------- export: fluent-enrichment provider bridge (AC#8 via CLI) ----------------

    [TestMethod]
    public void ProviderLoader_ResolvesNamedPublicProvider_ProducesFluentDocument()
    {
        var provider = AsyncApiProviderLoader.Resolve(
            typeof(AsyncApiGovernanceTests).Assembly,
            typeof(FluentProviderDouble).FullName);

        var doc = provider.GetDocument(CoreAsyncApiFormat.Json);

        // The fluent-registry owner surfaces via x-nimbus-governance, proving the CLI provider bridge
        // carries fluent (Publish<T>(o => o.AsyncApi…)) metadata the static platform export cannot.
        Assert.Contains(FluentProviderDouble.OwnerMarker, doc, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ProviderLoader_ResolvesPublicParameterlessFactory_ProducesFluentDocument()
    {
        // A host that registers its provider through the SDK (a private, DI-backed IAsyncApiDocumentProvider)
        // exposes it to the CLI via a public parameterless IAsyncApiDocumentProviderFactory. The loader
        // must discover the factory and call Create(), not require a public parameterless provider type.
        var provider = AsyncApiProviderLoader.Resolve(
            typeof(AsyncApiGovernanceTests).Assembly,
            typeof(FluentProviderFactoryDouble).FullName);

        var doc = provider.GetDocument(CoreAsyncApiFormat.Json);
        Assert.Contains(FluentProviderDouble.OwnerMarker, doc, StringComparison.Ordinal);
    }

    [TestMethod]
    public void RunExport_WithProviderAssembly_IncludesFluentMetadata()
    {
        var output = Path.Combine(Path.GetTempPath(), $"nimbus-asyncapi-{Guid.NewGuid():N}.json");
        try
        {
            var exit = AsyncApiCli.RunExport(
                output,
                CoreAsyncApiFormat.Json,
                new StringWriter(),
                assemblyPath: typeof(AsyncApiGovernanceTests).Assembly.Location,
                providerType: typeof(FluentProviderDouble).FullName);

            Assert.AreEqual(0, exit);
            var content = File.ReadAllText(output);
            Assert.Contains(FluentProviderDouble.OwnerMarker, content, StringComparison.Ordinal);
            Assert.IsTrue(AsyncApiValidator.Validate(JObject.Parse(content)).IsValid);
        }
        finally
        {
            if (File.Exists(output)) File.Delete(output);
        }
    }

    [TestMethod]
    public void RunExport_WithMissingAssembly_ReturnsNonZeroAndReports()
    {
        var writer = new StringWriter();
        var exit = AsyncApiCli.RunExport(
            Path.Combine(Path.GetTempPath(), $"nimbus-asyncapi-{Guid.NewGuid():N}.json"),
            CoreAsyncApiFormat.Json,
            writer,
            assemblyPath: Path.Combine(Path.GetTempPath(), $"missing-{Guid.NewGuid():N}.dll"));

        Assert.AreNotEqual(0, exit);
        Assert.AreNotEqual(string.Empty, writer.ToString());
    }

    [TestMethod]
    public void RunExport_BuiltInPlatform_StillWritesValidDocument()
    {
        var output = Path.Combine(Path.GetTempPath(), $"nimbus-asyncapi-{Guid.NewGuid():N}.yaml");
        try
        {
            Assert.AreEqual(0, AsyncApiCli.RunExport(output, CoreAsyncApiFormat.Yaml, new StringWriter()));
            Assert.IsTrue(AsyncApiValidator.Validate(AsyncApiDocumentLoader.LoadFile(output)).IsValid);
        }
        finally
        {
            if (File.Exists(output)) File.Delete(output);
        }
    }

    // ---------------- helpers & doubles ----------------

    private static string WriteTempDoc(string content, string extension)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nimbus-asyncapi-{Guid.NewGuid():N}{extension}");
        File.WriteAllText(path, content);
        return path;
    }

    private static JObject WrapSchema(string name, JObject schema) => new()
    {
        ["asyncapi"] = "3.0.0",
        ["components"] = new JObject { ["schemas"] = new JObject { [name] = schema } },
    };

    private static JObject ExamplePayload(IEnumerable<JObject> examples, string name)
    {
        var example = examples.Single(e => e["name"]!.Value<string>() == name);
        return Assert.IsExactInstanceOfType<JObject>(example["payload"]);
    }

    private static JObject SchemaWithEnum(params string[] values) => new()
    {
        ["type"] = "object",
        ["properties"] = new JObject { ["status"] = new JObject { ["type"] = "string", ["enum"] = new JArray(values) } },
    };

    private sealed class FakePlatform : Platform
    {
        public FakePlatform(params FakeEndpoint[] endpoints)
        {
            foreach (var endpoint in endpoints) AddEndpoint(endpoint);
        }
    }

    private sealed class FakeSystem : ISystem
    {
        public FakeSystem(string id) => SystemId = id;

        public string SystemId { get; }
    }

    private sealed class FakeEndpoint : IEndpoint
    {
        public FakeEndpoint(string id, Type[]? produces = null, Type[]? consumes = null)
        {
            Id = id;
            Name = id;
            EventTypesProduced = (produces ?? Array.Empty<Type>()).Select(t => (IEventType)new EventType(t)).ToList();
            EventTypesConsumed = (consumes ?? Array.Empty<Type>()).Select(t => (IEventType)new EventType(t)).ToList();
        }

        public string Id { get; }
        public string Name { get; }
        public string Description => $"{Id} description";
        public string Namespace => "Tests";
        public string SecurityGroupName => string.Empty;
        public ISystem System => new FakeSystem(Id);
        public IEnumerable<IEventType> EventTypesProduced { get; }
        public IEnumerable<IEventType> EventTypesConsumed { get; }
        public IEnumerable<IRoleAssignment> RoleAssignments => Array.Empty<IRoleAssignment>();
    }

    private sealed class EnrichEvent : Event
    {
        [Required]
        public Guid Id { get; set; }
    }

    [AsyncApiMessage(Title = "Attr", Tags = new[] { "a" }, Owner = "acme", Version = "1.0", Name = "CustomAttrName")]
    private sealed class AttributedEvent : Event
    {
        [Required]
        public Guid Id { get; set; }
    }

    // Public (so AsyncApiProviderLoader, which scans exported types, can discover it) with a public
    // parameterless ctor. Simulates a host that recorded fluent enrichment (here via the registry the
    // SDK Publish<T>(o => o.AsyncApi…) path feeds) and exposes its enriched document to the CLI.
    public sealed class FluentProviderDouble : IAsyncApiDocumentProvider
    {
        public const string OwnerMarker = "AF98-Fluent-Owner";

        public string GetDocument(CoreAsyncApiFormat format)
        {
            var platform = new FakePlatform(new FakeEndpoint("Ep", produces: new[] { typeof(EnrichEvent) }));
            var registry = new AsyncApiEnrichmentRegistry();
            registry.For(typeof(EnrichEvent)).Owner = OwnerMarker;
            return ServiceBusAsyncApiExporter.Serialize(platform, format, registry);
        }
    }

    // Public parameterless factory (the CLI-export convention for reaching a DI-backed provider). Simulates
    // a host exposing its enriched document through IAsyncApiDocumentProviderFactory rather than a public
    // parameterless IAsyncApiDocumentProvider.
    public sealed class FluentProviderFactoryDouble : IAsyncApiDocumentProviderFactory
    {
        public IAsyncApiDocumentProvider Create() => new FluentProviderDouble();
    }
}
