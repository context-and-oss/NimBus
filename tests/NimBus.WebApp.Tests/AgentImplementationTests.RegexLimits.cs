#pragma warning disable CA1707, CA2007

using System;
using System.Diagnostics;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.WebApp.ManagementApi;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Regular expressions an agent supplies must not be able to hold a request thread. A JSON
/// Schema <c>pattern</c> is evaluated on every publish, and NJsonSchema runs it with no time
/// limit; a pattern such as <c>^(a+)+$</c> on a 40-character payload value never returns. The
/// same holds for a regular-expression filter in a <c>sessionKeyPath</c>.
/// </summary>
public partial class AgentImplementationTests
{
    // Backtracks 2^n times on n 'a's followed by a character that cannot match.
    private const string CatastrophicPattern = "^(a+)+$";

    // Long enough that the unlimited evaluation outlives the test's own timeout by many orders.
    private static readonly string CatastrophicInput = new string('a', 60) + "!";

    // If the limit regresses, the test fails after this long instead of hanging the run.
    private const int HangGuardMilliseconds = 30_000;

    private const string PatternTimeoutBody =
        "Payload could not be validated: a pattern in the registered schema for 'crm.slow.v1' took too long to evaluate.";

    [TestMethod]
    [Timeout(HangGuardMilliseconds)]
    public async Task PostAgentPublish_catastrophic_schema_pattern_is_refused_in_bounded_time()
    {
        var (impl, store, publisher) = BuildWithPublisher();
        await SeedSchema(store, "crm.slow.v1",
            "{\"type\":\"object\",\"properties\":{\"name\":{\"type\":\"string\",\"pattern\":\"" + CatastrophicPattern + "\"}}}");

        var clock = Stopwatch.StartNew();
        var result = await impl.PostAgentPublishAsync(new AgentPublishRequest
        {
            EventTypeId = "crm.slow.v1",
            Payload = "{\"name\":\"" + CatastrophicInput + "\"}",
        });
        clock.Stop();

        Assert.AreEqual(PatternTimeoutBody, BodyOf(result));
        Assert.AreEqual(0, publisher.CallCount, "A payload that could not be validated must not be published");
        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(10), $"Took {clock.Elapsed}");
    }

    [TestMethod]
    [Timeout(HangGuardMilliseconds)]
    public async Task PostAgentPublish_catastrophic_pattern_in_a_nested_schema_is_refused()
    {
        // Under anyOf and array items the validator recurses; every level has to be limited.
        var (impl, store, publisher) = BuildWithPublisher();
        await SeedSchema(store, "crm.slow.v1",
            "{\"type\":\"object\",\"properties\":{\"tags\":{\"type\":\"array\",\"items\":"
            + "{\"anyOf\":[{\"type\":\"integer\"},{\"type\":\"string\",\"pattern\":\"" + CatastrophicPattern + "\"}]}}}}");

        var result = await impl.PostAgentPublishAsync(new AgentPublishRequest
        {
            EventTypeId = "crm.slow.v1",
            Payload = "{\"tags\":[1,\"" + CatastrophicInput + "\"]}",
        });

        Assert.AreEqual(PatternTimeoutBody, BodyOf(result));
        Assert.AreEqual(0, publisher.CallCount);
    }

    [TestMethod]
    [Timeout(HangGuardMilliseconds)]
    public async Task PostAgentPublish_catastrophic_patternProperties_key_is_refused()
    {
        // patternProperties matches its keys against the payload's property names.
        var (impl, store, publisher) = BuildWithPublisher();
        await SeedSchema(store, "crm.slow.v1",
            "{\"type\":\"object\",\"patternProperties\":{\"" + CatastrophicPattern + "\":{\"type\":\"string\"}}}");

        var result = await impl.PostAgentPublishAsync(new AgentPublishRequest
        {
            EventTypeId = "crm.slow.v1",
            Payload = "{\"" + CatastrophicInput + "\":\"x\"}",
        });

        Assert.AreEqual(PatternTimeoutBody, BodyOf(result));
        Assert.AreEqual(0, publisher.CallCount);
    }

    [TestMethod]
    public async Task PostAgentPublish_ordinary_schema_pattern_still_validates()
    {
        var (impl, store, publisher) = BuildWithPublisher();
        await SeedSchema(store, "crm.order.v1",
            "{\"type\":\"object\",\"required\":[\"orderNo\"],\"properties\":{\"orderNo\":{\"type\":\"string\",\"pattern\":\"^[A-Z]{2}-[0-9]+$\"}},"
            + "\"patternProperties\":{\"^x-\":{\"type\":\"string\"}}}");

        var mismatch = await impl.PostAgentPublishAsync(new AgentPublishRequest
        {
            EventTypeId = "crm.order.v1",
            Payload = "{\"orderNo\":\"12-AB\"}",
        });
        var wrongExtension = await impl.PostAgentPublishAsync(new AgentPublishRequest
        {
            EventTypeId = "crm.order.v1",
            Payload = "{\"orderNo\":\"AB-12\",\"x-note\":5}",
        });
        var match = await impl.PostAgentPublishAsync(new AgentPublishRequest
        {
            EventTypeId = "crm.order.v1",
            Payload = "{\"orderNo\":\"AB-12\",\"x-note\":\"ok\"}",
        });

        var errors = ((BadRequestObjectResult)mismatch).Value as System.Collections.Generic.List<string>;
        Assert.IsNotNull(errors, "A pattern mismatch keeps its list of validation errors");
        Assert.IsTrue(errors.Exists(e => e.Contains("PatternMismatch", StringComparison.Ordinal)), string.Join("; ", errors));
        Assert.IsInstanceOfType<BadRequestObjectResult>(wrongExtension);
        Assert.IsInstanceOfType<OkResult>(match);
        Assert.AreEqual(1, publisher.CallCount);
    }

    [TestMethod]
    public async Task Payload_validation_counts_pattern_time_across_the_whole_payload()
    {
        // No single match is slow here. Each takes a moment, and an attacker repeats it: the
        // limit is on the validation as a whole, or a long array would multiply it.
        var schema = await NJsonSchema.JsonSchema.FromJsonAsync(
            "{\"type\":\"array\",\"items\":{\"type\":\"string\",\"pattern\":\"" + CatastrophicPattern + "\"}}");
        var slowish = "\"" + new string('a', 15) + "!\"";
        var one = "[" + slowish + "]";
        var many = "[" + string.Join(",", Enumerable.Repeat(slowish, 4000)) + "]";
        var budget = TimeSpan.FromMilliseconds(250);

        var single = AgentPayloadValidator.Validate(schema, one, budget);

        Assert.AreEqual(1, single.Count, "One item fits in the budget and is reported as a mismatch");
        var clock = Stopwatch.StartNew();
        Assert.ThrowsExactly<RegexMatchTimeoutException>(() => AgentPayloadValidator.Validate(schema, many, budget));
        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(10), $"Took {clock.Elapsed}");
    }

    [TestMethod]
    public async Task Payload_validation_returns_the_same_errors_as_the_plain_validator()
    {
        var schema = await NJsonSchema.JsonSchema.FromJsonAsync(
            "{\"type\":\"object\",\"required\":[\"id\"],\"additionalProperties\":false,"
            + "\"properties\":{\"id\":{\"type\":\"string\",\"pattern\":\"^[0-9]+$\"},\"when\":{\"type\":\"string\",\"format\":\"date-time\"},"
            + "\"lines\":{\"type\":\"array\",\"items\":{\"oneOf\":[{\"type\":\"string\",\"pattern\":\"^L\"},{\"type\":\"integer\"}]}}},"
            + "\"patternProperties\":{\"^x-\":{\"type\":\"integer\"}}}");
        string[] payloads =
        [
            "{\"id\":\"42\",\"when\":\"2026-12-05T10:00:00Z\",\"lines\":[\"L1\",2],\"x-a\":1}",
            "{\"id\":\"abc\",\"when\":\"not a date\",\"lines\":[\"M1\",true],\"x-a\":\"no\",\"other\":1}",
            "{}",
            "[]",
        ];

        foreach (var payload in payloads)
        {
            var expected = schema.Validate(payload).Select(e => $"{e.Path}: {e.Kind}").ToList();
            var actual = AgentPayloadValidator.Validate(schema, payload).Select(e => $"{e.Path}: {e.Kind}").ToList();

            CollectionAssert.AreEqual(expected, actual, payload);
        }
    }

    [TestMethod]
    [DataRow("$.items[?(@.name =~ /^(a+)+$/)].id")]
    [DataRow("$..[?(@.k=~/x/)]")]
    public async Task PostAgentEventTypes_sessionKeyPath_with_a_regex_filter_returns_400(string sessionKeyPath)
    {
        var (impl, store) = Build();

        var result = await impl.PostAgentEventTypesAsync(new DefineEventTypeRequest
        {
            EventTypeId = "crm.contact.v1",
            JsonSchema = "{\"type\":\"object\"}",
            SessionKeyPath = sessionKeyPath,
        });

        Assert.AreEqual(
            "sessionKeyPath must not use the regular-expression operator '=~'.",
            BodyOf(result.Result));
        Assert.IsNull(await store.GetSchema("crm.contact.v1"), "A rejected schema must not be stored");
    }

    [TestMethod]
    public async Task PostAgentEventTypes_sessionKeyPath_with_a_comparison_filter_is_accepted_and_used()
    {
        var (impl, store, publisher) = BuildWithPublisher();

        var defined = await impl.PostAgentEventTypesAsync(new DefineEventTypeRequest
        {
            EventTypeId = "crm.contact.v1",
            JsonSchema = "{\"type\":\"object\"}",
            SessionKeyPath = "$.ids[?(@.primary == true)].value",
        });
        var published = await impl.PostAgentPublishAsync(new AgentPublishRequest
        {
            EventTypeId = "crm.contact.v1",
            Payload = "{\"ids\":[{\"primary\":false,\"value\":\"b\"},{\"primary\":true,\"value\":\"a\"}]}",
        });

        Assert.IsInstanceOfType<OkObjectResult>(defined.Result);
        Assert.IsNotNull(await store.GetSchema("crm.contact.v1"));
        Assert.IsInstanceOfType<OkResult>(published);
        Assert.AreEqual("a", publisher.Published?.SessionId);
    }

    [TestMethod]
    [Timeout(HangGuardMilliseconds)]
    public async Task PostAgentPublish_stored_sessionKeyPath_with_a_regex_filter_is_not_evaluated()
    {
        // A path stored before the rule above. It is not run; the publish goes out on a random
        // session, as it does for any path that yields no key.
        var (impl, store, publisher) = BuildWithPublisher();
        await SeedSchema(store, "crm.contact.v1", ContactSchema,
            sessionKeyPath: "$..[?(@.contactId =~ /" + CatastrophicPattern + "/)].contactId");

        var clock = Stopwatch.StartNew();
        var result = await impl.PostAgentPublishAsync(new AgentPublishRequest
        {
            EventTypeId = "crm.contact.v1",
            Payload = "{\"contactId\":\"" + CatastrophicInput + "\"}",
        });
        clock.Stop();

        Assert.IsInstanceOfType<OkResult>(result);
        Assert.AreEqual(1, publisher.CallCount);
        Assert.IsTrue(Guid.TryParse(publisher.Published?.SessionId, out _), "The session falls back to a random GUID");
        Assert.IsTrue(clock.Elapsed < TimeSpan.FromSeconds(10), $"Took {clock.Elapsed}");
    }
}
