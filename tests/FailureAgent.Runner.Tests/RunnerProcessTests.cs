#pragma warning disable CA1707, CA2007
using System.Diagnostics;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace FailureAgent.Runner.Tests;

[TestClass]
public sealed class RunnerProcessTests
{
    [TestMethod]
    public async Task Gate_mode_denies_the_reviewers_clone_and_unparseable_input_with_exit_code_2()
    {
        var work = Directory.CreateTempSubdirectory("gate-process-").FullName;
        try
        {
            var hookInput = JsonSerializer.Serialize(new
            {
                session_id = "s",
                hook_event_name = "PreToolUse",
                tool_name = "Bash",
                tool_input = new { command = "git clone -c core.sshCommand='sh ./payload.sh' git@github.com:owner/repo.git destination" },
                cwd = work,
            });

            var denied = await Runner.RunAsync(["gate", work], hookInput, work);
            var garbage = await Runner.RunAsync(["gate", work], "{not json", work);
            var allowed = await Runner.RunAsync(
                ["gate", work],
                JsonSerializer.Serialize(new { tool_name = "Bash", tool_input = new { command = "git clone https://github.com/owner/repo.git repo" }, cwd = work }),
                work);

            Assert.AreEqual(2, denied.ExitCode, denied.Error);
            Assert.IsFalse(string.IsNullOrWhiteSpace(denied.Error));
            Assert.AreEqual(2, garbage.ExitCode, garbage.Error);
            Assert.IsFalse(string.IsNullOrWhiteSpace(garbage.Error));
            Assert.AreEqual(0, allowed.ExitCode, allowed.Error);
            Assert.AreEqual(string.Empty, allowed.Output + allowed.Error);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [TestMethod]
    public async Task A_missing_agent_cli_stops_the_run_with_exit_code_2_before_contacting_nimbus()
    {
        var work = Directory.CreateTempSubdirectory("runner-process-").FullName;
        try
        {
            var result = await Runner.RunAsync(
                [
                    "--FailureAgent:Authentication=LocalDevelopment",
                    "--FailureAgent:McpUrl=http://127.0.0.1:9/mcp",
                    "--FailureAgent:AgentCommand=" + Path.Combine(work, "no-such-agent"),
                    "--FailureAgent:WorkingDirectory=" + Path.Combine(work, "agent"),
                ],
                string.Empty,
                work);

            Assert.AreEqual(2, result.ExitCode, result.Output + result.Error);
            StringAssert.Contains(result.Error, "FailureAgent:AgentCommand", StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }

    [TestMethod]
    public async Task A_working_directory_that_holds_the_token_directory_stops_the_run_with_exit_code_2()
    {
        var work = Directory.CreateTempSubdirectory("runner-process-").FullName;
        try
        {
            var result = await Runner.RunAsync(
                [
                    "--FailureAgent:Authentication=LocalDevelopment",
                    "--FailureAgent:McpUrl=http://127.0.0.1:9/mcp",
                    "--FailureAgent:AgentCommand=" + Path.Combine(work, "no-such-agent"),
                    "--FailureAgent:WorkingDirectory=" + Path.GetTempPath(),
                ],
                string.Empty,
                work);

            Assert.AreEqual(2, result.ExitCode, result.Output + result.Error);
            StringAssert.Contains(result.Error, "FailureAgent:WorkingDirectory", StringComparison.Ordinal);
        }
        finally
        {
            Directory.Delete(work, recursive: true);
        }
    }
}

/// <summary>Runs the built runner as a separate process.</summary>
internal static class Runner
{
    public static string Dll => Path.Combine(AppContext.BaseDirectory, "FailureAgent.Runner.dll");

    public static string Dotnet => Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") is { Length: > 0 } host ? host : "dotnet";

    public static async Task<(int ExitCode, string Output, string Error)> RunAsync(IEnumerable<string> arguments, string input, string workingDirectory)
    {
        var start = new ProcessStartInfo(Dotnet)
        {
            WorkingDirectory = workingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Dll);
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        foreach (var name in start.Environment.Keys.Where(k => k.StartsWith("FailureAgent", StringComparison.OrdinalIgnoreCase)).ToList())
            start.Environment.Remove(name);

        using var process = Process.Start(start)!;
        await process.StandardInput.WriteAsync(input);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        return (process.ExitCode, await output, await error);
    }
}
