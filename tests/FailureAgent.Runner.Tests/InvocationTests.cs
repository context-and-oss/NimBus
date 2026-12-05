#pragma warning disable CA1707, CA2007
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FailureAgent.Runner.Tests;

[TestClass]
public sealed class InvocationTests
{
    private static RunnerOptions Valid() => new()
    {
        McpUrl = "https://nimbus.example.com/mcp",
        Scope = "api://11111111-1111-1111-1111-111111111111/.default",
        WorkingDirectory = Path.Combine(Path.GetTempPath(), "agent-work"),
    };

    [TestMethod]
    public void The_allowed_tools_are_exactly_the_nimbus_server_edits_in_the_working_directory_and_eight_command_prefixes()
        => CollectionAssert.AreEqual(
            new[]
            {
                "mcp__nimbus",
                "Edit(./**)",
                "Bash(git clone *)",
                "Bash(git checkout *)",
                "Bash(git add *)",
                "Bash(git status *)",
                "Bash(git commit *)",
                "Bash(git push origin *)",
                "Bash(gh issue create *)",
                "Bash(gh pr create --draft *)",
            },
            AgentInvocation.AllowedTools.ToArray());

    [TestMethod]
    public void The_disallowed_tools_are_the_five_nimbus_tools_the_web_and_git_directories()
        => CollectionAssert.AreEqual(
            new[]
            {
                "mcp__nimbus__nimbus_skip_message",
                "mcp__nimbus__nimbus_settle_handoff",
                "mcp__nimbus__nimbus_reprocess_deferred",
                "mcp__nimbus__nimbus_skip_deferred_tracking",
                "mcp__nimbus__nimbus_resubmit_with_changes",
                "WebFetch",
                "WebSearch",
                "Edit(**/.git/**)",
            },
            AgentInvocation.DisallowedTools.ToArray());

    [TestMethod]
    public void The_arguments_ignore_inherited_settings_and_load_the_runners_own()
    {
        var arguments = AgentInvocation.Arguments(Valid(), "/private/nimbus-mcp.json", "/private/settings.json").ToList();

        CollectionAssert.Contains(arguments, "-p");
        CollectionAssert.Contains(arguments, "--strict-mcp-config");
        Assert.AreEqual("dontAsk", After(arguments, "--permission-mode"));
        Assert.AreEqual(1, arguments.Count(a => a.StartsWith("--setting-sources", StringComparison.Ordinal)));
        CollectionAssert.Contains(arguments, "--setting-sources=");
        Assert.AreEqual("/private/settings.json", After(arguments, "--settings"));
        Assert.AreEqual(string.Join(",", AgentInvocation.AllowedTools), After(arguments, "--allowedTools"));
    }

    [TestMethod]
    public void The_settings_file_registers_the_gate_for_bash_and_fails_closed()
    {
        var json = AgentInvocation.SettingsJson(AgentInvocation.GateCommand("/opt/runner dir/FailureAgent.Runner", "/opt/runner dir/FailureAgent.Runner.dll", "/tmp/agent work"));

        var preToolUse = JsonDocument.Parse(json).RootElement.GetProperty("hooks").GetProperty("PreToolUse");
        Assert.AreEqual(1, preToolUse.GetArrayLength());
        Assert.AreEqual("Bash", preToolUse[0].GetProperty("matcher").GetString());
        var handlers = preToolUse[0].GetProperty("hooks");
        Assert.AreEqual(1, handlers.GetArrayLength());
        Assert.AreEqual("command", handlers[0].GetProperty("type").GetString());
        Assert.AreEqual("block", handlers[0].GetProperty("onFailure").GetString());
        Assert.AreEqual("'/opt/runner dir/FailureAgent.Runner' gate '/tmp/agent work'", handlers[0].GetProperty("command").GetString());
    }

    [TestMethod]
    public void The_gate_command_runs_the_dll_through_dotnet_and_quotes_single_quotes()
    {
        Assert.AreEqual(
            "'/usr/share/dotnet/dotnet' '/app/FailureAgent.Runner.dll' gate '/tmp/it'\\''s'",
            AgentInvocation.GateCommand("/usr/share/dotnet/dotnet", "/app/FailureAgent.Runner.dll", "/tmp/it's"));
    }

    [TestMethod]
    [DataRow("2.1.295 (Claude Code)", AgentInvocation.MinimumAgentVersion, true)]
    [DataRow("2.1.332 (Claude Code)", AgentInvocation.MinimumAgentVersion, true)]
    [DataRow("2.2.0 (Claude Code)", AgentInvocation.MinimumAgentVersion, true)]
    [DataRow("git version 2.38.0", AgentInvocation.MinimumGitVersion, true)]
    [DataRow("git version 2.43.0.windows.1", AgentInvocation.MinimumGitVersion, true)]
    [DataRow("2.1.294 (Claude Code)", AgentInvocation.MinimumAgentVersion, false)]
    [DataRow("git version 2.34.1", AgentInvocation.MinimumGitVersion, false)]
    [DataRow("no version here", AgentInvocation.MinimumGitVersion, false)]
    [DataRow("", AgentInvocation.MinimumAgentVersion, false)]
    public void The_version_check_compares_the_first_version_in_the_output(string output, string minimum, bool expected)
        => Assert.AreEqual(expected, AgentInvocation.MeetsMinimum(output, minimum));

    [TestMethod]
    public void The_minimum_versions_are_pinned()
    {
        Assert.AreEqual("2.1.295", AgentInvocation.MinimumAgentVersion);
        Assert.AreEqual("2.38.0", AgentInvocation.MinimumGitVersion);
        Assert.AreEqual("2.43.0", AgentInvocation.ParseVersion("git version 2.43.0.windows.1")!.ToString());
        Assert.IsNull(AgentInvocation.ParseVersion("git version two"));
    }

    [TestMethod]
    public void The_bearer_token_stays_in_the_private_mcp_config()
    {
        const string token = "eyJ0eXAiOiJKV1QiLCJ-secret-token";
        var options = Valid();
        var privateDirectory = AgentInvocation.CreatePrivateDirectory();
        try
        {
            var configPath = AgentInvocation.WritePrivateFile(privateDirectory, AgentInvocation.McpConfig(options.McpUrl, token));
            var settingsPath = AgentInvocation.WritePrivateFile(privateDirectory, AgentInvocation.SettingsJson("gate"));
            var arguments = AgentInvocation.Arguments(options, configPath, settingsPath);
            var start = AgentInvocation.StartInfo(options, arguments, Parent());

            Assert.IsFalse(arguments.Any(a => a.Contains(token, StringComparison.Ordinal)));
            Assert.IsFalse(start.Environment.Values.Any(v => v?.Contains(token, StringComparison.Ordinal) == true));
            Assert.IsFalse(File.ReadAllText(settingsPath).Contains(token, StringComparison.Ordinal));
            StringAssert.Contains(File.ReadAllText(configPath), token, StringComparison.Ordinal);
            Assert.IsFalse(AgentInvocation.IsSameOrBeneath(configPath, options.WorkingDirectory));
            Assert.IsFalse(AgentInvocation.IsSameOrBeneath(privateDirectory, options.WorkingDirectory));
            if (!OperatingSystem.IsWindows())
            {
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(configPath));
                Assert.AreEqual(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(privateDirectory));
            }

            var disallowed = After(arguments, "--disallowedTools").Split(',');
            CollectionAssert.Contains(disallowed, AgentInvocation.ReadDenyRule(configPath));
            StringAssert.StartsWith(AgentInvocation.ReadDenyRule(configPath), "Read(/", StringComparison.Ordinal);
            StringAssert.Contains(AgentInvocation.ReadDenyRule(configPath), Path.GetFileName(configPath), StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(privateDirectory, recursive: true);
        }
    }

    [TestMethod]
    public void A_read_deny_rule_names_an_absolute_path()
    {
        if (OperatingSystem.IsWindows())
            Assert.AreEqual("Read(//c/Temp/x/nimbus-mcp.json)", AgentInvocation.ReadDenyRule(@"C:\Temp\x\nimbus-mcp.json"));
        else
            Assert.AreEqual("Read(//tmp/x/nimbus-mcp.json)", AgentInvocation.ReadDenyRule("/tmp/x/nimbus-mcp.json"));
    }

    [TestMethod]
    public void A_working_directory_that_contains_the_private_directory_is_detected()
    {
        var temp = Path.GetTempPath();
        var privateDirectory = Path.Combine(temp, "nimbus-failure-agent-0123");

        Assert.IsTrue(AgentInvocation.IsSameOrBeneath(privateDirectory, temp), "containing");
        Assert.IsTrue(AgentInvocation.IsSameOrBeneath(privateDirectory, Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(temp))!), "containing parent");
        Assert.IsTrue(AgentInvocation.IsSameOrBeneath(privateDirectory, privateDirectory), "equal");
        Assert.IsFalse(AgentInvocation.IsSameOrBeneath(privateDirectory, Path.Combine(temp, "nimbus-failure-agent")), "sibling with a shared prefix");
        Assert.IsFalse(AgentInvocation.IsSameOrBeneath(privateDirectory, Path.Combine(temp, "elsewhere")), "unrelated");
    }

    [TestMethod]
    public void The_child_gets_only_the_allowlisted_environment_and_the_fixed_git_settings()
    {
        var start = AgentInvocation.StartInfo(Valid(), [], Parent());
        var environment = start.Environment;

        Assert.AreEqual("/usr/bin:/bin", environment["PATH"]);
        Assert.AreEqual("/home/runner", environment["HOME"]);
        Assert.AreEqual("sk-ant", environment["ANTHROPIC_API_KEY"]);
        Assert.AreEqual("ghs_adapter", environment["GH_TOKEN"]);
        foreach (var name in new[]
                 {
                     "GITHUB_TOKEN", "ACTIONS_ID_TOKEN_REQUEST_TOKEN", "ACTIONS_ID_TOKEN_REQUEST_URL",
                     "ACTIONS_RUNTIME_TOKEN", "AZURE_CLIENT_SECRET", "FailureAgent__Scope", "FOO", "GIT_CONFIG_KEY_5",
                 })
        {
            Assert.IsFalse(environment.ContainsKey(name), name);
        }

        Assert.AreEqual("4", environment["GIT_CONFIG_COUNT"]);
        var settings = Enumerable.Range(0, 4).ToDictionary(i => environment[$"GIT_CONFIG_KEY_{i}"]!, i => environment[$"GIT_CONFIG_VALUE_{i}"]);
        Assert.AreEqual(OperatingSystem.IsWindows() ? "NUL" : "/dev/null", settings["core.hooksPath"]);
        Assert.AreEqual("explicit", settings["safe.bareRepository"]);
        Assert.AreEqual("never", settings["protocol.allow"]);
        Assert.AreEqual("always", settings["protocol.https.allow"]);
        Assert.AreEqual(4 + (2 * 4) + 1, environment.Count, string.Join(",", environment.Keys));
        Assert.AreEqual(Path.GetFullPath(Valid().WorkingDirectory), start.WorkingDirectory);
        Assert.IsFalse(start.UseShellExecute);
    }

    [TestMethod]
    public void Pass_through_names_reach_the_child_and_cannot_replace_the_git_settings()
    {
        var options = Valid();
        options.PassThroughEnvironment = ["FOO", "GIT_CONFIG_COUNT"];
        var defaults = AgentInvocation.StartInfo(Valid(), [], Parent()).Environment;

        var environment = AgentInvocation.StartInfo(options, [], Parent()).Environment;

        Assert.AreEqual("bar", environment["FOO"]);
        Assert.AreEqual("4", environment["GIT_CONFIG_COUNT"]);
        Assert.AreEqual(defaults.Count + 1, environment.Count);
        foreach (var (name, value) in defaults)
            Assert.AreEqual(value, environment[name], name);
    }

    [TestMethod]
    public void The_default_environment_allowlist_is_pinned()
        => CollectionAssert.AreEqual(
            new[]
            {
                "PATH", "HOME", "ANTHROPIC_API_KEY", "GH_TOKEN", "DOTNET_ROOT",
                "TMPDIR", "TMP", "TEMP", "LANG", "LC_ALL", "LC_CTYPE",
                "USERPROFILE", "APPDATA", "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH",
                "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATHEXT",
            },
            AgentInvocation.DefaultEnvironment.ToArray());

    [TestMethod]
    public void Pass_through_environment_binds_from_configuration_and_is_validated()
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["FailureAgent:McpUrl"] = "https://nimbus.example.com/mcp",
            ["FailureAgent:Scope"] = "api://x/.default",
            ["FailureAgent:PassThroughEnvironment:0"] = "AZURE_DEVOPS_EXT_PAT",
            ["FailureAgent:PassThroughEnvironment:1"] = "NODE_EXTRA_CA_CERTS",
        }).Build();
        var options = configuration.GetSection(RunnerOptions.Section).Get<RunnerOptions>()!;

        CollectionAssert.AreEqual(new[] { "AZURE_DEVOPS_EXT_PAT", "NODE_EXTRA_CA_CERTS" }, options.PassThroughEnvironment.ToArray());
        Assert.AreEqual(0, options.Validate().Count);
        Assert.AreEqual(0, new RunnerOptions { McpUrl = "https://n/mcp", Scope = "s" }.PassThroughEnvironment.Count);

        options.PassThroughEnvironment = ["A=B"];
        Assert.IsTrue(options.Validate().Any(p => p.Contains("PassThroughEnvironment", StringComparison.Ordinal)));
    }

    private static Dictionary<string, string?> Parent() => new(StringComparer.Ordinal)
    {
        ["PATH"] = "/usr/bin:/bin",
        ["HOME"] = "/home/runner",
        ["ANTHROPIC_API_KEY"] = "sk-ant",
        ["GH_TOKEN"] = "ghs_adapter",
        ["GITHUB_TOKEN"] = "ghs_workflow",
        ["ACTIONS_ID_TOKEN_REQUEST_TOKEN"] = "oidc",
        ["ACTIONS_ID_TOKEN_REQUEST_URL"] = "https://oidc",
        ["ACTIONS_RUNTIME_TOKEN"] = "runtime",
        ["AZURE_CLIENT_SECRET"] = "azure",
        ["FailureAgent__Scope"] = "api://x/.default",
        ["GIT_CONFIG_COUNT"] = "9",
        ["GIT_CONFIG_KEY_5"] = "core.sshCommand",
        ["FOO"] = "bar",
    };

    private static string After(IReadOnlyList<string> arguments, string flag) => arguments[arguments.ToList().IndexOf(flag) + 1];
}
