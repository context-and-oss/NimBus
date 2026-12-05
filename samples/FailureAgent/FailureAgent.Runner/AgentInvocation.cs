using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace FailureAgent.Runner;

/// <summary>
/// Builds the headless coding-agent invocation. The reference is Claude Code in print mode
/// (<c>claude -p</c>); another agent CLI can be used by changing <see cref="RunnerOptions.AgentCommand"/>
/// and these arguments.
/// </summary>
public static partial class AgentInvocation
{
    /// <summary>The MCP server name in the agent's configuration; tool names are <c>mcp__nimbus__*</c>.</summary>
    public const string ServerName = "nimbus";

    /// <summary>The oldest Claude Code that supports <c>onFailure: block</c>, which makes the command gate fail closed.</summary>
    public const string MinimumAgentVersion = "2.1.295";

    /// <summary>The oldest git that supports <c>safe.bareRepository</c>, one of the fixed git settings.</summary>
    public const string MinimumGitVersion = "2.38.0";

    /// <summary>
    /// Loads none of Claude Code's user, project and local settings files, so a permission rule or
    /// hook saved there cannot widen the run. The runner's own <c>--settings</c> file and
    /// administrator-managed settings still apply.
    /// </summary>
    public const string SettingSourcesArgument = "--setting-sources=";

    /// <summary>
    /// Tools the agent may use without asking: the NimBus server, edits in its working directory, and
    /// eight git and gh command prefixes. These rules match command text by prefix only; the command
    /// gate (<see cref="CommandGate"/>) is what enforces the arguments.
    /// </summary>
    public static readonly IReadOnlyList<string> AllowedTools =
    [
        $"mcp__{ServerName}",
        "Edit(./**)",
        "Bash(git clone *)",
        "Bash(git checkout *)",
        "Bash(git add *)",
        "Bash(git status *)",
        "Bash(git commit *)",
        "Bash(git push origin *)",
        "Bash(gh issue create *)",
        "Bash(gh pr create --draft *)",
    ];

    /// <summary>
    /// Tools the agent may never use. NimBus refuses skip, handoff settlement, deferred recovery
    /// and payload edits for workloads anyway; this is defence in depth. It also keeps the agent off
    /// the web and out of every <c>.git</c> directory, so it cannot write git configuration or hooks.
    /// </summary>
    public static readonly IReadOnlyList<string> DisallowedTools =
    [
        $"mcp__{ServerName}__nimbus_skip_message",
        $"mcp__{ServerName}__nimbus_settle_handoff",
        $"mcp__{ServerName}__nimbus_reprocess_deferred",
        $"mcp__{ServerName}__nimbus_skip_deferred_tracking",
        $"mcp__{ServerName}__nimbus_resubmit_with_changes",
        "WebFetch",
        "WebSearch",
        "Edit(**/.git/**)",
    ];

    /// <summary>
    /// The environment variables the agent inherits by default: what the agent CLI, git, gh and the
    /// command gate (the runner itself) need to start. Everything else is cleared, including
    /// <c>GITHUB_TOKEN</c>, the GitHub OIDC and runtime tokens, <c>AZURE_*</c> and the runner's own
    /// <c>FailureAgent__*</c> settings. <see cref="RunnerOptions.PassThroughEnvironment"/> adds names.
    /// </summary>
    public static readonly IReadOnlyList<string> DefaultEnvironment =
    [
        "PATH", "HOME", "ANTHROPIC_API_KEY", "GH_TOKEN", "DOTNET_ROOT",
        "TMPDIR", "TMP", "TEMP", "LANG", "LC_ALL", "LC_CTYPE",
        "USERPROFILE", "APPDATA", "LOCALAPPDATA", "HOMEDRIVE", "HOMEPATH",
        "SystemRoot", "SystemDrive", "windir", "ComSpec", "PATHEXT",
    ];

    /// <summary>
    /// Git settings the agent always runs with, through <c>GIT_CONFIG_COUNT</c>; git gives them the
    /// precedence of <c>-c</c>, so a repository's own configuration cannot override them. No hooks run,
    /// a bare repository inside a working tree is refused and only the https transport is used.
    /// </summary>
    public static readonly IReadOnlyList<KeyValuePair<string, string>> GitSettings =
    [
        new("core.hooksPath", OperatingSystem.IsWindows() ? "NUL" : "/dev/null"),
        new("safe.bareRepository", "explicit"),
        new("protocol.allow", "never"),
        new("protocol.https.allow", "always"),
    ];

    /// <summary>The agent's arguments, with the prompt sent on standard input.</summary>
    /// <param name="options">The runner's settings.</param>
    /// <param name="mcpConfigPath">The private MCP configuration file.</param>
    /// <param name="settingsPath">The private settings file that registers the command gate.</param>
    public static IReadOnlyList<string> Arguments(RunnerOptions options, string mcpConfigPath, string settingsPath)
    {
        ArgumentNullException.ThrowIfNull(options);
        var arguments = new List<string>
        {
            "-p",
            SettingSourcesArgument,
            "--settings", settingsPath,
            "--strict-mcp-config",
            "--mcp-config", mcpConfigPath,
            "--permission-mode", "dontAsk",
            "--allowedTools", string.Join(",", AllowedTools),
            "--disallowedTools", string.Join(",", [.. DisallowedTools, ReadDenyRule(mcpConfigPath)]),
            "--output-format", "json",
            "--max-budget-usd", options.MaxBudgetUsd.ToString(CultureInfo.InvariantCulture),
            "--no-session-persistence",
        };
        if (!string.IsNullOrWhiteSpace(options.Model))
            arguments.AddRange(["--model", options.Model]);
        if (!string.IsNullOrWhiteSpace(options.AppendSystemPrompt))
            arguments.AddRange(["--append-system-prompt", options.AppendSystemPrompt]);
        return arguments;
    }

    /// <summary>A <c>Read</c> deny rule for one absolute path, in Claude Code's <c>//path</c> form.</summary>
    /// <param name="path">The file.</param>
    public static string ReadDenyRule(string path)
    {
        var full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows() && full.Length > 2 && full[1] == ':')
            full = "/" + char.ToLowerInvariant(full[0]) + full[2..].Replace('\\', '/');
        return $"Read(/{full})";
    }

    /// <summary>
    /// The Claude Code settings that register the command gate: one <c>PreToolUse</c> hook for Bash
    /// that blocks the call when the gate crashes, cannot start or times out.
    /// </summary>
    /// <param name="gateCommand">The shell command that runs the gate (<see cref="GateCommand"/>).</param>
    public static string SettingsJson(string gateCommand)
    {
        var handler = new JsonObject
        {
            ["type"] = "command",
            ["command"] = gateCommand,
            ["timeout"] = 60,
            ["onFailure"] = "block",
        };
        var hook = new JsonObject { ["matcher"] = "Bash", ["hooks"] = new JsonArray(handler) };
        return new JsonObject { ["hooks"] = new JsonObject { ["PreToolUse"] = new JsonArray(hook) } }
            .ToJsonString(new JsonSerializerOptions { WriteIndented = true });
    }

    /// <summary>The shell command that re-invokes this runner in gate mode for <paramref name="workingDirectory"/>.</summary>
    /// <param name="processPath">The running executable: the runner's apphost, or the dotnet host.</param>
    /// <param name="assemblyPath">The runner's assembly, used when <paramref name="processPath"/> is the dotnet host.</param>
    /// <param name="workingDirectory">The agent's working directory.</param>
    public static string GateCommand(string processPath, string assemblyPath, string workingDirectory)
    {
        var host = string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet", StringComparison.OrdinalIgnoreCase);
        var program = host ? $"{Quote(processPath)} {Quote(assemblyPath)}" : Quote(processPath);
        return $"{program} {CommandGate.Mode} {Quote(workingDirectory)}";
    }

    private static string Quote(string value) => "'" + value.Replace("'", "'\\''", StringComparison.Ordinal) + "'";

    /// <summary>The gate command for this process.</summary>
    /// <param name="workingDirectory">The agent's working directory.</param>
    public static string CurrentGateCommand(string workingDirectory)
        => GateCommand(
            Environment.ProcessPath ?? throw new InvalidOperationException("The runner's executable path is unknown."),
            typeof(AgentInvocation).Assembly.Location,
            Path.GetFullPath(workingDirectory));

    /// <summary>The first <c>major.minor.patch</c> in a <c>--version</c> output, or null.</summary>
    /// <param name="output">For example <c>2.1.332 (Claude Code)</c> or <c>git version 2.43.0.windows.1</c>.</param>
    public static Version? ParseVersion(string? output)
    {
        var match = output is null ? Match.Empty : VersionPattern().Match(output);
        return match.Success && Version.TryParse(match.Value, out var version) ? version : null;
    }

    /// <summary>Whether a <c>--version</c> output names at least <paramref name="minimum"/>.</summary>
    /// <param name="output">The tool's output.</param>
    /// <param name="minimum">For example <see cref="MinimumAgentVersion"/>.</param>
    public static bool MeetsMinimum(string? output, string minimum)
        => ParseVersion(output) is { } version && version >= Version.Parse(minimum);

    /// <summary>
    /// Runs <c><paramref name="command"/> --version</c> with the agent's environment and returns the
    /// problem, or null when the version is at least <paramref name="minimum"/>.
    /// </summary>
    /// <param name="command">The executable.</param>
    /// <param name="name">The setting or tool to name in the problem.</param>
    /// <param name="minimum">The version required.</param>
    /// <param name="environment">The child environment (<see cref="ChildEnvironment"/>).</param>
    public static async Task<string?> VersionProblemAsync(string command, string name, string minimum, IReadOnlyDictionary<string, string> environment)
    {
        ArgumentNullException.ThrowIfNull(environment);
        var start = new ProcessStartInfo(command)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add("--version");
        start.Environment.Clear();
        foreach (var (key, value) in environment)
            start.Environment[key] = value;

        Process? process;
        try
        {
            process = Process.Start(start);
        }
        catch (Exception exception) when (exception is System.ComponentModel.Win32Exception or IOException or InvalidOperationException)
        {
            return $"{name}: '{command} --version' could not be started ({exception.Message}). Version {minimum} or later is required.";
        }

        if (process is null)
            return $"{name}: '{command} --version' could not be started. Version {minimum} or later is required.";
        using (process)
        {
            var output = process.StandardOutput.ReadToEndAsync();
            _ = process.StandardError.ReadToEndAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                process.Kill(entireProcessTree: true);
                return $"{name}: '{command} --version' did not finish within 30 seconds. Version {minimum} or later is required.";
            }

            if (process.ExitCode != 0)
                return $"{name}: '{command} --version' exited with code {process.ExitCode}. Version {minimum} or later is required.";
            var text = await output.ConfigureAwait(false);
            return ParseVersion(text) switch
            {
                null => $"{name}: no version found in the output of '{command} --version'. Version {minimum} or later is required.",
                var found when found < Version.Parse(minimum) => $"{name}: version {found} found, version {minimum} or later is required.",
                _ => null,
            };
        }
    }

    /// <summary>The runner's own environment, for <see cref="StartInfo"/>.</summary>
    public static Dictionary<string, string?> CurrentEnvironment()
    {
        var environment = new Dictionary<string, string?>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (System.Collections.DictionaryEntry entry in Environment.GetEnvironmentVariables())
            environment[(string)entry.Key] = entry.Value as string;
        return environment;
    }

    /// <summary>
    /// The agent's environment: the allowlisted variables of <paramref name="parent"/>
    /// (<see cref="DefaultEnvironment"/> plus <see cref="RunnerOptions.PassThroughEnvironment"/>),
    /// without any inherited <c>GIT_CONFIG*</c> variable, and then the fixed <see cref="GitSettings"/>.
    /// </summary>
    /// <param name="options">The runner's settings.</param>
    /// <param name="parent">The runner's environment.</param>
    public static IReadOnlyDictionary<string, string> ChildEnvironment(RunnerOptions options, IReadOnlyDictionary<string, string?> parent)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(parent);
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var allowed = new HashSet<string>(DefaultEnvironment.Concat(options.PassThroughEnvironment), comparer);
        var environment = new Dictionary<string, string>(comparer);
        foreach (var (name, value) in parent)
        {
            if (value is not null && allowed.Contains(name) && !name.StartsWith("GIT_CONFIG", StringComparison.OrdinalIgnoreCase))
                environment[name] = value;
        }

        environment["GIT_CONFIG_COUNT"] = GitSettings.Count.ToString(CultureInfo.InvariantCulture);
        for (var i = 0; i < GitSettings.Count; i++)
        {
            environment[$"GIT_CONFIG_KEY_{i}"] = GitSettings[i].Key;
            environment[$"GIT_CONFIG_VALUE_{i}"] = GitSettings[i].Value;
        }

        return environment;
    }

    /// <summary>
    /// How to start the agent: in the working directory, with only <see cref="ChildEnvironment"/>
    /// (the inherited environment is cleared first) and the prompt on standard input.
    /// </summary>
    /// <param name="options">The runner's settings.</param>
    /// <param name="arguments">The agent's arguments (<see cref="Arguments"/>).</param>
    /// <param name="parent">The runner's environment.</param>
    public static ProcessStartInfo StartInfo(RunnerOptions options, IEnumerable<string> arguments, IReadOnlyDictionary<string, string?> parent)
    {
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(arguments);
        var start = new ProcessStartInfo(options.AgentCommand)
        {
            WorkingDirectory = Path.GetFullPath(options.WorkingDirectory),
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment.Clear();
        foreach (var (name, value) in ChildEnvironment(options, parent))
            start.Environment[name] = value;
        return start;
    }

    /// <summary>A new path for the private directory that holds the MCP configuration; nothing is created.</summary>
    public static string NewPrivateDirectoryPath()
        => Path.Combine(Path.GetTempPath(), $"nimbus-failure-agent-{Guid.NewGuid():N}");

    /// <summary>Creates the private directory (owner-only on Unix) and returns its path.</summary>
    /// <param name="path">Where; a new path under the temp directory when null.</param>
    public static string CreatePrivateDirectory(string? path = null)
    {
        path ??= NewPrivateDirectoryPath();
        if (OperatingSystem.IsWindows())
            Directory.CreateDirectory(path);
        else
            Directory.CreateDirectory(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        return path;
    }

    /// <summary>
    /// Whether <paramref name="path"/> is <paramref name="directory"/> or beneath it, after following
    /// symbolic links. The runner refuses a working directory that contains its private directory.
    /// </summary>
    /// <param name="path">The inner path.</param>
    /// <param name="directory">The outer directory.</param>
    public static bool IsSameOrBeneath(string path, string directory)
    {
        return PathRules.IsSameOrBeneath(OnDisk(path), OnDisk(directory));

        // Made absolute without Path.GetFullPath, which would drop "link/.." as text before the
        // link is followed. The text form is only the fallback for a path with a dangling link.
        static string OnDisk(string value)
        {
            var absolute = Path.IsPathFullyQualified(value) ? value : Path.Combine(Directory.GetCurrentDirectory(), value);
            return PathRules.Resolve(absolute) ?? Path.GetFullPath(absolute);
        }
    }

    /// <summary>The agent's MCP configuration: the NimBus server over HTTP, with the bearer token when there is one.</summary>
    /// <param name="mcpUrl">The operator MCP endpoint.</param>
    /// <param name="accessToken">The app-only token, or null in local development.</param>
    public static string McpConfig(string mcpUrl, string? accessToken)
    {
        var server = new JsonObject { ["type"] = "http", ["url"] = mcpUrl };
        if (!string.IsNullOrEmpty(accessToken))
            server["headers"] = new JsonObject { ["Authorization"] = "Bearer " + accessToken };
        return new JsonObject { ["mcpServers"] = new JsonObject { [ServerName] = server } }.ToJsonString();
    }

    /// <summary>
    /// Writes <paramref name="content"/> to a new file only the current user can read, and returns
    /// its path. The file holds a bearer token: delete it when the run ends.
    /// </summary>
    /// <param name="directory">Where to write it.</param>
    /// <param name="content">The configuration.</param>
    /// <param name="prefix">The file name's prefix.</param>
    public static string WritePrivateFile(string directory, string content, string prefix = "nimbus-mcp")
    {
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, $"{prefix}-{Guid.NewGuid():N}.json");
        var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write };
        if (!OperatingSystem.IsWindows())
            options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var stream = new FileStream(path, options))
        using (var writer = new StreamWriter(stream))
            writer.Write(content);
        return path;
    }

    /// <summary>The run's summary from the agent's JSON output.</summary>
    /// <param name="output">The agent's standard output.</param>
    public static RunSummary Summarize(string output)
    {
        try
        {
            using var document = JsonDocument.Parse(output);
            var root = document.RootElement;
            var isError = root.TryGetProperty("is_error", out var error) && error.ValueKind == JsonValueKind.True;
            var result = root.TryGetProperty("result", out var text) ? text.GetString() : null;
            decimal? cost = root.TryGetProperty("total_cost_usd", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetDecimal() : null;
            return new RunSummary(!isError, result, cost);
        }
        catch (JsonException)
        {
            return new RunSummary(false, output.Length > 4000 ? output[..4000] : output, null);
        }
    }

    [GeneratedRegex(@"\d+\.\d+\.\d+", RegexOptions.CultureInvariant)]
    private static partial Regex VersionPattern();
}

/// <summary>What a run produced.</summary>
/// <param name="Succeeded">Whether the agent finished without an error.</param>
/// <param name="Result">The agent's final message: its summary table.</param>
/// <param name="CostUsd">What the run cost, when the agent reports it.</param>
public sealed record RunSummary(bool Succeeded, string? Result, decimal? CostUsd);
