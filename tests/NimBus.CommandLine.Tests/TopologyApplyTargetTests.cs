#pragma warning disable CA1707, CA2007
using Azure;
using Azure.Core;
using Azure.Messaging.ServiceBus;
using Azure.Messaging.ServiceBus.Administration;
using McMaster.Extensions.CommandLineUtils;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.CommandLine.Commands;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// <c>nb topology apply</c> names the Service Bus host it is about to change before making any
/// change in Azure or on the namespace, never leaks keys or raw connection strings, and stops
/// before touching Azure or Service Bus when a connection string and target-naming resource
/// options are both given.
/// </summary>
[TestClass]
public sealed class TopologyApplyTargetTests
{
    private const string ShellHost = "sb-shell.servicebus.windows.net";
    private const string ShellSecret = "ShellSecretKey987=";
    private const string ShellConnectionString =
        $"Endpoint=sb://{ShellHost}/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey={ShellSecret}";

    private const string OptionHost = "sb-option.servicebus.windows.net";
    private const string OptionSecret = "OptionSecretKey654=";
    private const string OptionConnectionString =
        $"Endpoint=sb://{OptionHost}/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey={OptionSecret}";

    private const string RgHost = "sb-acme-dev.servicebus.windows.net";
    private const string RgSecret = "RgSecretKey321=";
    private const string RgConnectionString =
        $"Endpoint=sb://{RgHost}/;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey={RgSecret}";

    private const string EmulatorSecret = "AspireEmulatorSecretKey=";
    private const string EmulatorConnectionString =
        $"Endpoint=sb://localhost:5672;SharedAccessKeyName=RootManageSharedAccessKey;SharedAccessKey={EmulatorSecret};UseDevelopmentEmulator=true;";

    [TestMethod]
    [DataRow("--solution-id", "acme")]
    [DataRow("--environment", "dev")]
    [DataRow("--resource-group", "rg-acme-dev")]
    [DataRow("--service-bus-namespace-name", "sb-acme-dev")]
    [DataRow("--resource-name-postfix", "avk")]
    public async Task EnvVar_WithAnyTargetOption_RefusesBeforeTouchingAzureOrServiceBus(string optionName, string optionValue)
    {
        var harness = new TestHarness(envConnectionString: ShellConnectionString);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync("topology", "apply", optionName, optionValue));

        Assert.Contains(CommandRunner.SbConnectionStringEnvName, error.Message, StringComparison.Ordinal);
        Assert.Contains(ShellHost, error.Message, StringComparison.Ordinal);
        Assert.Contains(optionName, error.Message, StringComparison.Ordinal);
        AssertNoSecret(error.Message, ShellSecret);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    [DataRow("--solution-id", "acme")]
    [DataRow("--environment", "dev")]
    [DataRow("--resource-group", "rg-acme-dev")]
    [DataRow("--service-bus-namespace-name", "sb-acme-dev")]
    [DataRow("--resource-name-postfix", "avk")]
    public async Task Option_WithAnyTargetOption_RefusesBeforeTouchingAzureOrServiceBus(string optionName, string optionValue)
    {
        var harness = new TestHarness();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync("topology", "apply", "--sb-connection-string", OptionConnectionString, optionName, optionValue));

        Assert.Contains("--sb-connection-string", error.Message, StringComparison.Ordinal);
        Assert.Contains(OptionHost, error.Message, StringComparison.Ordinal);
        Assert.Contains(optionName, error.Message, StringComparison.Ordinal);
        AssertNoSecret(error.Message, OptionSecret);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    public async Task EnvVar_WithFullResourceGroupOptions_ListsAllConflictingOptionsAndTouchesNothing()
    {
        var harness = new TestHarness(envConnectionString: ShellConnectionString);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync(
                "topology", "apply",
                "--solution-id", "acme",
                "--environment", "dev",
                "--resource-group", "rg-acme-dev"));

        Assert.Contains(CommandRunner.SbConnectionStringEnvName, error.Message, StringComparison.Ordinal);
        Assert.Contains(ShellHost, error.Message, StringComparison.Ordinal);
        Assert.Contains("--solution-id", error.Message, StringComparison.Ordinal);
        Assert.Contains("--environment", error.Message, StringComparison.Ordinal);
        Assert.Contains("--resource-group", error.Message, StringComparison.Ordinal);
        AssertNoSecret(error.Message, ShellSecret);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    public async Task Option_WithFullResourceGroupOptions_ListsAllConflictingOptionsAndTouchesNothing()
    {
        var harness = new TestHarness();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync(
                "topology", "apply",
                "-sbc", OptionConnectionString,
                "--solution-id", "acme",
                "--environment", "dev",
                "--resource-group", "rg-acme-dev"));

        Assert.Contains("--sb-connection-string", error.Message, StringComparison.Ordinal);
        Assert.Contains(OptionHost, error.Message, StringComparison.Ordinal);
        Assert.Contains("--solution-id", error.Message, StringComparison.Ordinal);
        Assert.Contains("--environment", error.Message, StringComparison.Ordinal);
        Assert.Contains("--resource-group", error.Message, StringComparison.Ordinal);
        AssertNoSecret(error.Message, OptionSecret);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    [DataRow(false, "--dns-wait", "5")]
    [DataRow(false, "--storage-provider", "cosmos")]
    [DataRow(true, "--dns-wait", "5")]
    [DataRow(true, "--storage-provider", "cosmos")]
    public async Task ConnectionString_WithNonTargetOptions_SucceedsWithoutEffect(bool useOption, string optionName, string optionValue)
    {
        var harness = useOption
            ? new TestHarness()
            : new TestHarness(envConnectionString: ShellConnectionString);

        string[] args = useOption
            ? ["topology", "apply", "--sb-connection-string", OptionConnectionString, optionName, optionValue]
            : ["topology", "apply", optionName, optionValue];

        var exitCode = await harness.ExecuteAsync(args);

        Assert.AreEqual(0, exitCode);
        Assert.IsEmpty(harness.AzureCli.Commands, "Non-target options must remain without effect when a connection string is used.");
        var expectedHost = useOption ? OptionHost : ShellHost;
        var expectedSource = useOption ? "from --sb-connection-string" : $"from {CommandRunner.SbConnectionStringEnvName}";
        var expectedSecret = useOption ? OptionSecret : ShellSecret;
        AssertTargetLineBeforeServiceBus(harness, $"Applying Service Bus topology to '{expectedHost}' ({expectedSource}).");
        AssertNoSecretInLogs(harness, expectedSecret);
    }

    [TestMethod]
    public async Task OptionOnly_NamesTargetAndSourceBeforeFirstServiceBusCall()
    {
        var harness = new TestHarness();

        var exitCode = await harness.ExecuteAsync("topology", "apply", "--sb-connection-string", OptionConnectionString);

        Assert.AreEqual(0, exitCode);
        Assert.IsEmpty(harness.AzureCli.Commands);
        Assert.AreEqual(OptionConnectionString, Assert.ContainsSingle(harness.ConnectionStringsPassedToAdminClient));
        AssertTargetLineBeforeServiceBus(harness, $"Applying Service Bus topology to '{OptionHost}' (from --sb-connection-string).");
        AssertNoSecretInLogs(harness, OptionSecret);
    }

    [TestMethod]
    public async Task OptionNextToEnvVar_UsesOptionAndNamesOptionAsSource()
    {
        var harness = new TestHarness(envConnectionString: ShellConnectionString);

        var exitCode = await harness.ExecuteAsync("topology", "apply", "-sbc", OptionConnectionString);

        Assert.AreEqual(0, exitCode);
        Assert.IsEmpty(harness.AzureCli.Commands);
        Assert.AreEqual(OptionConnectionString, Assert.ContainsSingle(harness.ConnectionStringsPassedToAdminClient));
        AssertTargetLineBeforeServiceBus(harness, $"Applying Service Bus topology to '{OptionHost}' (from --sb-connection-string).");
        AssertNoSecretInLogs(harness, OptionSecret);
        AssertNoSecretInLogs(harness, ShellSecret);
    }

    [TestMethod]
    public async Task EnvVarOnly_AspireFormWithAssemblyAndPlatform_StillWorks()
    {
        var harness = new TestHarness(envConnectionString: EmulatorConnectionString);

        var exitCode = await harness.ExecuteAsync(
            "topology", "apply",
            "--assembly", typeof(PlatformLoaderTests).Assembly.Location,
            "--platform", nameof(PublicLoaderTestPlatform));

        Assert.AreEqual(0, exitCode);
        Assert.IsEmpty(harness.AzureCli.Commands);
        Assert.AreEqual(EmulatorConnectionString, Assert.ContainsSingle(harness.ConnectionStringsPassedToAdminClient));
        AssertTargetLineBeforeServiceBus(harness, $"Applying Service Bus topology to 'localhost' (from {CommandRunner.SbConnectionStringEnvName}).");
        AssertNoSecretInLogs(harness, EmulatorSecret);
    }

    [TestMethod]
    public async Task ResourceGroupMode_NamesTargetBeforeFirstChangeInAzureOrServiceBus()
    {
        var harness = new TestHarness();
        harness.ConfigureResourceGroupLookup("rg-acme-dev", RgConnectionString);

        var exitCode = await harness.ExecuteAsync(
            "topology", "apply",
            "--solution-id", "acme",
            "--environment", "dev",
            "--resource-group", "rg-acme-dev");

        Assert.AreEqual(0, exitCode);
        var expectedLine = $"Applying Service Bus topology to '{RgHost}' (resource group 'rg-acme-dev').";
        var targetIndex = AssertTargetLineBeforeServiceBus(harness, expectedLine);

        var firstAzureWriteIndex = harness.Timeline.FindIndex(entry => entry.StartsWith("az-write:", StringComparison.Ordinal));
        Assert.IsTrue(firstAzureWriteIndex >= 0, "Expected per-endpoint Cosmos container creation in resource-group mode.");
        Assert.IsTrue(targetIndex < firstAzureWriteIndex, "Target line must be printed before any write in Azure.");
        AssertNoSecretInLogs(harness, RgSecret);
    }

    [TestMethod]
    public async Task TopologyStepUsedBySetup_NamesTargetBeforeFirstServiceBusChange()
    {
        var harness = new TestHarness();
        harness.ConfigureResourceGroupLookup("rg-acme-dev", RgConnectionString);
        var provisioner = new ServiceBusTopologyProvisioner(
            harness.AzureCli,
            () => new PublicLoaderTestPlatform(),
            harness.CreateAdminClient,
            harness.RecordLog);

        await provisioner.ApplyAsync(new TopologyOptions("acme", "dev", "rg-acme-dev"), CancellationToken.None);

        AssertTargetLineBeforeServiceBus(harness, $"Applying Service Bus topology to '{RgHost}' (resource group 'rg-acme-dev').");
        AssertNoSecretInLogs(harness, RgSecret);
    }

    [TestMethod]
    public async Task SharedAccessSignatureConnectionString_NamesHostWithoutLeakingToken()
    {
        const string sasToken = "SharedAccessSignature sr=sb%3A%2F%2Fsb-sas.servicebus.windows.net&sig=TopSecretSig123&se=9999999999&skn=Root";
        const string sasConnectionString = $"Endpoint=sb://sb-sas.servicebus.windows.net/;SharedAccessSignature={sasToken}";
        var harness = new TestHarness();

        var exitCode = await harness.ExecuteAsync("topology", "apply", "--sb-connection-string", sasConnectionString);

        Assert.AreEqual(0, exitCode);
        Assert.IsEmpty(harness.AzureCli.Commands);
        AssertTargetLineBeforeServiceBus(harness, "Applying Service Bus topology to 'sb-sas.servicebus.windows.net' (from --sb-connection-string).");
        foreach (var line in harness.Logs)
        {
            Assert.DoesNotContain("TopSecretSig123", line, StringComparison.Ordinal);
            Assert.DoesNotContain("SharedAccessSignature", line, StringComparison.Ordinal);
        }
    }

    [TestMethod]
    [DataRow(false, "SharedAccessKey=TopSecretLeakedValue999=;not-an-endpoint")]
    [DataRow(true, "SharedAccessKey=TopSecretLeakedValue999=;not-an-endpoint")]
    [DataRow(false, "TopSecretLeakedValue999")]
    [DataRow(true, "TopSecretLeakedValue999")]
    [DataRow(false, "Endpoint=private-marker")]
    [DataRow(true, "Endpoint=private-marker")]
    [DataRow(false, "Endpoint=sb://private-marker/;SharedAccessKeyName=RootManageSharedAccessKey")]
    [DataRow(true, "Endpoint=sb://private-marker/;SharedAccessKeyName=RootManageSharedAccessKey")]
    public async Task MalformedOrIncompleteConnectionString_OnRefusal_WritesTargetCouldNotBeReadWithoutLeakingValue(bool useOption, string malformedValue)
    {
        var harness = useOption
            ? new TestHarness()
            : new TestHarness(envConnectionString: malformedValue);

        string[] args = useOption
            ? ["topology", "apply", "--sb-connection-string", malformedValue, "--resource-group", "rg-acme-dev"]
            : ["topology", "apply", "--resource-group", "rg-acme-dev"];

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => harness.ExecuteAsync(args));

        Assert.Contains("target could not be read", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecretLeakedValue999", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SharedAccessKey", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not-an-endpoint", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-marker", error.Message, StringComparison.Ordinal);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    [DataRow(false, "SharedAccessKey=TopSecretLeakedValue999=;not-an-endpoint")]
    [DataRow(true, "SharedAccessKey=TopSecretLeakedValue999=;not-an-endpoint")]
    [DataRow(false, "TopSecretLeakedValue999")]
    [DataRow(true, "TopSecretLeakedValue999")]
    [DataRow(false, "Endpoint=private-marker")]
    [DataRow(true, "Endpoint=private-marker")]
    [DataRow(false, "Endpoint=sb://private-marker/;SharedAccessKeyName=RootManageSharedAccessKey")]
    [DataRow(true, "Endpoint=sb://private-marker/;SharedAccessKeyName=RootManageSharedAccessKey")]
    public async Task MalformedOrIncompleteConnectionString_DirectRun_WritesTargetCouldNotBeReadWithoutLeakingValueInLogOrError(bool useOption, string malformed)
    {
        var harness = useOption
            ? new TestHarness(useRealAdminClientFactory: true)
            : new TestHarness(envConnectionString: malformed, useRealAdminClientFactory: true);

        string[] args = useOption
            ? ["topology", "apply", "--sb-connection-string", malformed]
            : ["topology", "apply"];

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => harness.ExecuteAsync(args));

        var expectedSource = useOption ? "from --sb-connection-string" : $"from {CommandRunner.SbConnectionStringEnvName}";
        Assert.Contains(
            line => line.Contains("target could not be read", StringComparison.Ordinal) && line.Contains(expectedSource, StringComparison.Ordinal),
            harness.Logs);
        Assert.Contains("target could not be read", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("TopSecretLeakedValue999", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("SharedAccessKey", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("not-an-endpoint", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("private-marker", error.Message, StringComparison.Ordinal);
        foreach (var line in harness.Logs)
        {
            Assert.DoesNotContain("TopSecretLeakedValue999", line, StringComparison.Ordinal);
            Assert.DoesNotContain("SharedAccessKey", line, StringComparison.Ordinal);
            Assert.DoesNotContain("not-an-endpoint", line, StringComparison.Ordinal);
            Assert.DoesNotContain("private-marker", line, StringComparison.Ordinal);
        }

        Assert.IsEmpty(harness.AzureCli.Commands);
    }

    [TestMethod]
    public async Task EntraNamespaceInEnvVar_WithResourceGroup_RefusesNamingHostAndTouchesNothing()
    {
        var harness = new TestHarness(envConnectionString: ShellHost);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync("topology", "apply", "--resource-group", "rg-acme-dev"));

        Assert.Contains(CommandRunner.SbConnectionStringEnvName, error.Message, StringComparison.Ordinal);
        Assert.Contains(ShellHost, error.Message, StringComparison.Ordinal);
        Assert.Contains("--resource-group", error.Message, StringComparison.Ordinal);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task BareNamespace_DirectRun_FailsWithTruthfulMessage(bool useOption)
    {
        var harness = useOption
            ? new TestHarness(useRealAdminClientFactory: true)
            : new TestHarness(envConnectionString: ShellHost, useRealAdminClientFactory: true);

        string[] args = useOption
            ? ["topology", "apply", "--sb-connection-string", ShellHost]
            : ["topology", "apply"];

        var error = await Assert.ThrowsExactlyAsync<CommandException>(() => harness.ExecuteAsync(args));

        var expectedSource = useOption ? "from --sb-connection-string" : $"from {CommandRunner.SbConnectionStringEnvName}";
        Assert.Contains(
            line => string.Equals(line, $"Applying Service Bus topology to '{ShellHost}' ({expectedSource}).", StringComparison.Ordinal),
            harness.Logs);
        Assert.Contains(ShellHost, error.Message, StringComparison.Ordinal);
        Assert.Contains(expectedSource, error.Message, StringComparison.Ordinal);
        Assert.Contains("is only a namespace name", error.Message, StringComparison.Ordinal);
        Assert.Contains("shared access key or signature", error.Message, StringComparison.Ordinal);
        Assert.Contains("--resource-group", error.Message, StringComparison.Ordinal);
        Assert.DoesNotContain("target could not be read", error.Message, StringComparison.Ordinal);
        Assert.IsEmpty(harness.AzureCli.Commands);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    public async Task EmptySbConnectionString_WithResourceGroupOptionsAndNoEnvVar_RunsResourceGroupMode(string emptyValue)
    {
        var harness = new TestHarness();
        harness.ConfigureResourceGroupLookup("rg-acme-dev", RgConnectionString);

        var exitCode = await harness.ExecuteAsync(
            "topology", "apply",
            "--sb-connection-string", emptyValue,
            "--solution-id", "acme",
            "--environment", "dev",
            "--resource-group", "rg-acme-dev");

        Assert.AreEqual(0, exitCode);
        AssertTargetLineBeforeServiceBus(harness, $"Applying Service Bus topology to '{RgHost}' (resource group 'rg-acme-dev').");
        AssertNoSecretInLogs(harness, RgSecret);
    }

    [TestMethod]
    public async Task EmptySbConnectionString_WithoutTargetOptionsAndNoEnvVar_StopsWithClearMessage()
    {
        var harness = new TestHarness();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync("topology", "apply", "--sb-connection-string", " "));

        Assert.Contains("--sb-connection-string", error.Message, StringComparison.Ordinal);
        Assert.Contains("--resource-group", error.Message, StringComparison.Ordinal);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    public async Task EmptySbConnectionString_WithPartialTargetOptionsAndNoEnvVar_StopsWithClearMessage()
    {
        var harness = new TestHarness();

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync("topology", "apply", "--sb-connection-string", "", "--resource-group", "rg-acme-dev"));

        Assert.Contains("--sb-connection-string", error.Message, StringComparison.Ordinal);
        Assert.Contains("--solution-id", error.Message, StringComparison.Ordinal);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    public async Task EmptySbConnectionString_WithEnvVarAndNoTargetOptions_StopsWithoutFallingBackToEnvVar()
    {
        var harness = new TestHarness(envConnectionString: ShellConnectionString);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync("topology", "apply", "--sb-connection-string", " "));

        Assert.Contains("--sb-connection-string", error.Message, StringComparison.Ordinal);
        Assert.Contains(CommandRunner.SbConnectionStringEnvName, error.Message, StringComparison.Ordinal);
        Assert.Contains(ShellHost, error.Message, StringComparison.Ordinal);
        AssertNoSecret(error.Message, ShellSecret);
        AssertNothingContacted(harness);
    }

    [TestMethod]
    public async Task EmptySbConnectionString_WithEnvVarAndTargetOptions_StopsWithoutFallingBackOrIgnoringEnvVar()
    {
        var harness = new TestHarness(envConnectionString: ShellConnectionString);

        var error = await Assert.ThrowsExactlyAsync<CommandException>(
            () => harness.ExecuteAsync(
                "topology", "apply",
                "--sb-connection-string", "",
                "--solution-id", "acme",
                "--environment", "dev",
                "--resource-group", "rg-acme-dev"));

        Assert.Contains("--sb-connection-string", error.Message, StringComparison.Ordinal);
        Assert.Contains(CommandRunner.SbConnectionStringEnvName, error.Message, StringComparison.Ordinal);
        Assert.Contains(ShellHost, error.Message, StringComparison.Ordinal);
        AssertNoSecret(error.Message, ShellSecret);
        AssertNothingContacted(harness);
    }

    private static void AssertNothingContacted(TestHarness harness)
    {
        Assert.IsEmpty(harness.AzureCli.Commands, "No az command may run on refusal.");
        Assert.IsEmpty(harness.ConnectionStringsPassedToAdminClient, "No Service Bus client may be created on refusal.");
        Assert.AreEqual(0, harness.AdminClient.CallCount, "No Service Bus call may run on refusal.");
        Assert.IsEmpty(harness.Logs, "No target line should be printed when the command refuses.");
    }

    private static int AssertTargetLineBeforeServiceBus(TestHarness harness, string expectedLine)
    {
        var targetIndex = harness.Timeline.FindIndex(entry => string.Equals(entry, $"log:{expectedLine}", StringComparison.Ordinal));
        Assert.IsTrue(
            targetIndex >= 0,
            $"Expected target line '{expectedLine}'. Actual logs:{Environment.NewLine}{string.Join(Environment.NewLine, harness.Logs)}");

        var firstServiceBusIndex = harness.Timeline.FindIndex(entry => entry.StartsWith("sb:", StringComparison.Ordinal));
        Assert.IsTrue(firstServiceBusIndex >= 0, "Expected at least one Service Bus call.");
        Assert.IsTrue(targetIndex < firstServiceBusIndex, "Target line must come before the first Service Bus call.");
        return targetIndex;
    }

    private static void AssertNoSecret(string text, string secret)
    {
        Assert.DoesNotContain(secret, text, StringComparison.Ordinal);
        Assert.DoesNotContain("SharedAccessKey", text, StringComparison.Ordinal);
    }

    private static void AssertNoSecretInLogs(TestHarness harness, string secret)
    {
        foreach (var line in harness.Logs)
        {
            AssertNoSecret(line, secret);
        }
    }

    private sealed class TestHarness
    {
        private readonly string? _envConnectionString;
        private readonly bool _useRealAdminClientFactory;

        public TestHarness(string? envConnectionString = null, bool useRealAdminClientFactory = false)
        {
            _envConnectionString = envConnectionString;
            _useRealAdminClientFactory = useRealAdminClientFactory;
            AzureCli = new RecordingAzureCliRunner
            {
                OnCommand = args => Timeline.Add($"az-write:{string.Join(' ', args)}"),
            };
            AdminClient = new TimelineAdministrationClient(Timeline);
        }

        public RecordingAzureCliRunner AzureCli { get; }

        public TimelineAdministrationClient AdminClient { get; }

        public List<string> Logs { get; } = new();

        public List<string> Timeline { get; } = new();

        public List<string> ConnectionStringsPassedToAdminClient { get; } = new();

        public void RecordLog(string line)
        {
            Logs.Add(line);
            Timeline.Add($"log:{line}");
        }

        public ServiceBusAdministrationClient CreateAdminClient(string connectionString)
        {
            ConnectionStringsPassedToAdminClient.Add(connectionString);
            return _useRealAdminClientFactory
                ? new ServiceBusAdministrationClient(connectionString)
                : AdminClient;
        }

        public void ConfigureResourceGroupLookup(string resourceGroupName, string serviceBusConnectionString)
        {
            AzureCli.Responder = args =>
            {
                if (args.Contains("group", StringComparer.Ordinal))
                {
                    return $$"""{"id":"{{RecordingAzureCliRunner.ResourceGroupIdPrefix}}{{resourceGroupName}}","tags":null}""";
                }

                if (args.Contains("servicebus", StringComparer.Ordinal) && args.Contains("list", StringComparer.Ordinal))
                {
                    return serviceBusConnectionString;
                }

                if (args.Contains("cosmosdb", StringComparer.Ordinal) && args.Contains("list", StringComparer.Ordinal))
                {
                    return "[]";
                }

                return null;
            };
        }

        public async Task<int> ExecuteAsync(params string[] args)
        {
            using var app = new CommandLineApplication { Name = "nb" };
            app.Out = TextWriter.Null;
            app.Error = TextWriter.Null;

            var sbConnectionString = new CommandOption("-sbc|--sb-connection-string", CommandOptionType.SingleValue);
            var dependencies = new TopologyApplyDependencies(
                () => AzureCli,
                CreateAdminClient,
                name => string.Equals(name, CommandRunner.SbConnectionStringEnvName, StringComparison.Ordinal) ? _envConnectionString : null,
                RecordLog);

            TopologyCommands.Register(app, sbConnectionString, dependencies);
            return await app.ExecuteAsync(args);
        }
    }

    private sealed class TimelineAdministrationClient : ServiceBusAdministrationClient
    {
        private readonly List<string> _timeline;
        private readonly HashSet<string> _topics = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Topic, string Subscription), SubscriptionProperties> _subscriptions = new();
        private readonly Dictionary<(string Topic, string Subscription, string Rule), RuleProperties> _rules = new();

        public TimelineAdministrationClient(List<string> timeline)
        {
            _timeline = timeline;
        }

        public int CallCount { get; private set; }

        private void Record(string operation)
        {
            CallCount++;
            _timeline.Add($"sb:{operation}");
        }

        public override Task<Response<bool>> TopicExistsAsync(string topicName, CancellationToken cancellationToken = default)
        {
            Record($"topic-exists:{topicName}");
            return Task.FromResult(Response.FromValue(_topics.Contains(topicName), FakeResponse.Instance));
        }

        public override Task<Response<TopicProperties>> CreateTopicAsync(CreateTopicOptions options, CancellationToken cancellationToken = default)
        {
            Record($"create-topic:{options.Name}");
            _topics.Add(options.Name);
            var topic = ServiceBusModelFactory.TopicProperties(
                options.Name,
                defaultMessageTimeToLive: options.DefaultMessageTimeToLive,
                autoDeleteOnIdle: options.AutoDeleteOnIdle,
                duplicateDetectionHistoryTimeWindow: options.DuplicateDetectionHistoryTimeWindow,
                maxSizeInMegabytes: options.MaxSizeInMegabytes);
            return Task.FromResult(Response.FromValue(topic, FakeResponse.Instance));
        }

        public override Task<Response<SubscriptionProperties>> GetSubscriptionAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        {
            Record($"get-subscription:{topicName}/{subscriptionName}");
            if (_subscriptions.TryGetValue((topicName, subscriptionName), out var existing))
            {
                return Task.FromResult(Response.FromValue(existing, FakeResponse.Instance));
            }

            throw new RequestFailedException(404, "Not found");
        }

        public override Task<Response<SubscriptionProperties>> CreateSubscriptionAsync(CreateSubscriptionOptions options, CancellationToken cancellationToken = default)
        {
            Record($"create-subscription:{options.TopicName}/{options.SubscriptionName}");
            var subscription = BuildSubscription(options);
            _subscriptions[(options.TopicName, options.SubscriptionName)] = subscription;
            _rules[(options.TopicName, options.SubscriptionName, "$Default")] =
                ServiceBusModelFactory.RuleProperties("$Default", new TrueRuleFilter());
            return Task.FromResult(Response.FromValue(subscription, FakeResponse.Instance));
        }

        public override Task<Response<SubscriptionProperties>> CreateSubscriptionAsync(CreateSubscriptionOptions options, CreateRuleOptions rule, CancellationToken cancellationToken = default)
        {
            Record($"create-subscription:{options.TopicName}/{options.SubscriptionName}");
            var subscription = BuildSubscription(options);
            _subscriptions[(options.TopicName, options.SubscriptionName)] = subscription;
            _rules[(options.TopicName, options.SubscriptionName, rule.Name)] =
                ServiceBusModelFactory.RuleProperties(rule.Name, rule.Filter, rule.Action);
            return Task.FromResult(Response.FromValue(subscription, FakeResponse.Instance));
        }

        public override Task<Response<SubscriptionProperties>> UpdateSubscriptionAsync(SubscriptionProperties subscription, CancellationToken cancellationToken = default)
        {
            Record($"update-subscription:{subscription.TopicName}/{subscription.SubscriptionName}");
            _subscriptions[(subscription.TopicName, subscription.SubscriptionName)] = subscription;
            return Task.FromResult(Response.FromValue(subscription, FakeResponse.Instance));
        }

        public override Task<Response> DeleteSubscriptionAsync(string topicName, string subscriptionName, CancellationToken cancellationToken = default)
        {
            Record($"delete-subscription:{topicName}/{subscriptionName}");
            _subscriptions.Remove((topicName, subscriptionName));
            return Task.FromResult<Response>(FakeResponse.Instance);
        }

        public override Task<Response<RuleProperties>> GetRuleAsync(string topicName, string subscriptionName, string ruleName, CancellationToken cancellationToken = default)
        {
            Record($"get-rule:{topicName}/{subscriptionName}/{ruleName}");
            if (_rules.TryGetValue((topicName, subscriptionName, ruleName), out var rule))
            {
                return Task.FromResult(Response.FromValue(rule, FakeResponse.Instance));
            }

            throw new RequestFailedException(404, "Not found");
        }

        public override Task<Response<RuleProperties>> CreateRuleAsync(string topicName, string subscriptionName, CreateRuleOptions ruleOptions, CancellationToken cancellationToken = default)
        {
            Record($"create-rule:{topicName}/{subscriptionName}/{ruleOptions.Name}");
            var rule = ServiceBusModelFactory.RuleProperties(ruleOptions.Name, ruleOptions.Filter, ruleOptions.Action);
            _rules[(topicName, subscriptionName, ruleOptions.Name)] = rule;
            return Task.FromResult(Response.FromValue(rule, FakeResponse.Instance));
        }

        public override Task<Response<RuleProperties>> UpdateRuleAsync(string topicName, string subscriptionName, RuleProperties rule, CancellationToken cancellationToken = default)
        {
            Record($"update-rule:{topicName}/{subscriptionName}/{rule.Name}");
            _rules[(topicName, subscriptionName, rule.Name)] = rule;
            return Task.FromResult(Response.FromValue(rule, FakeResponse.Instance));
        }

        public override Task<Response> DeleteRuleAsync(string topicName, string subscriptionName, string ruleName, CancellationToken cancellationToken = default)
        {
            Record($"delete-rule:{topicName}/{subscriptionName}/{ruleName}");
            _rules.Remove((topicName, subscriptionName, ruleName));
            return Task.FromResult<Response>(FakeResponse.Instance);
        }

        private static SubscriptionProperties BuildSubscription(CreateSubscriptionOptions options) =>
            ServiceBusModelFactory.SubscriptionProperties(
                options.TopicName,
                options.SubscriptionName,
                lockDuration: TimeSpan.FromMinutes(1),
                requiresSession: options.RequiresSession,
                defaultMessageTimeToLive: options.DefaultMessageTimeToLive,
                autoDeleteOnIdle: TimeSpan.MaxValue,
                deadLetteringOnMessageExpiration: options.DeadLetteringOnMessageExpiration,
                maxDeliveryCount: 10,
                enableBatchedOperations: true,
                status: EntityStatus.Active,
                forwardTo: options.ForwardTo,
                forwardDeadLetteredMessagesTo: string.Empty,
                userMetadata: string.Empty);
    }

    private sealed class FakeResponse : Response
    {
        public static FakeResponse Instance { get; } = new();

        public override int Status => 200;
        public override string ReasonPhrase => "OK";
        public override Stream? ContentStream { get; set; }
        public override string ClientRequestId { get; set; } = string.Empty;

        public override void Dispose()
        {
        }

        protected override bool ContainsHeader(string name) => false;

        protected override IEnumerable<HttpHeader> EnumerateHeaders()
        {
            yield break;
        }

        protected override bool TryGetHeader(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out string? value)
        {
            value = null;
            return false;
        }

        protected override bool TryGetHeaderValues(string name, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IEnumerable<string>? values)
        {
            values = null;
            return false;
        }
    }
}
