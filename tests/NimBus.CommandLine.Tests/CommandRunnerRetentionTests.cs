#pragma warning disable CA1707, CA2007
using McMaster.Extensions.CommandLineUtils;
using NimBus.MessageStore;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// `nb container resubmit` rewrites the whole tracking document, so the CLI must stamp
/// the same retention the hosts are configured with — otherwise resubmission silently
/// disables expiry on every row it touches.
/// </summary>
/// <remarks>
/// These cases mutate a process-wide environment variable, so the class never runs in
/// parallel with other tests.
/// </remarks>
[DoNotParallelize]
[TestClass]
public sealed class CommandRunnerRetentionTests
{
    [TestMethod]
    public void No_flag_and_no_environment_means_unlimited()
    {
        using var env = RetentionEnvironment.Set(null);

        Assert.AreEqual(-1, CommandRunner.ResolveStoreOptions(null).UnresolvedRetentionDays);
    }

    [TestMethod]
    public void The_environment_variable_is_the_fallback()
    {
        using var env = RetentionEnvironment.Set("180");

        Assert.AreEqual(180, CommandRunner.ResolveStoreOptions(null).UnresolvedRetentionDays);
    }

    [TestMethod]
    public void The_flag_wins_over_the_environment_variable()
    {
        using var env = RetentionEnvironment.Set("180");

        Assert.AreEqual(365, CommandRunner.ResolveStoreOptions(OptionWithValue("365")).UnresolvedRetentionDays);
    }

    [TestMethod]
    public void The_flag_can_ask_for_unlimited()
    {
        using var env = RetentionEnvironment.Set("180");

        Assert.AreEqual(-1, CommandRunner.ResolveStoreOptions(OptionWithValue("-1")).UnresolvedRetentionDays);
    }

    [TestMethod]
    [DataRow("")]
    [DataRow("   ")]
    public void Whitespace_in_the_environment_variable_is_treated_as_unset(string raw)
    {
        using var env = RetentionEnvironment.Set(raw);

        Assert.AreEqual(-1, CommandRunner.ResolveStoreOptions(null).UnresolvedRetentionDays);
    }

    [TestMethod]
    public void A_non_numeric_environment_value_is_rejected()
    {
        using var env = RetentionEnvironment.Set("abc");

        var ex = Assert.ThrowsExactly<InvalidOperationException>(() => CommandRunner.ResolveStoreOptions(null));

        Assert.Contains("--unresolved-retention-days", ex.Message, StringComparison.Ordinal);
        Assert.Contains(CommandRunner.UnresolvedRetentionEnvName, ex.Message, StringComparison.Ordinal);
        Assert.Contains("abc", ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_non_numeric_flag_value_is_rejected()
    {
        using var env = RetentionEnvironment.Set(null);

        var ex = Assert.ThrowsExactly<InvalidOperationException>(
            () => CommandRunner.ResolveStoreOptions(OptionWithValue("abc")));

        Assert.Contains("abc", ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow("0")]
    [DataRow("366")]
    public void An_out_of_range_flag_value_is_rejected(string raw)
    {
        using var env = RetentionEnvironment.Set(null);

        var ex = Assert.ThrowsExactly<ArgumentOutOfRangeException>(
            () => CommandRunner.ResolveStoreOptions(OptionWithValue(raw)));

        Assert.Contains(nameof(CosmosDbMessageStoreOptions.UnresolvedRetentionDays), ex.Message, StringComparison.Ordinal);
        Assert.Contains(raw, ex.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public void An_out_of_range_environment_value_is_rejected()
    {
        using var env = RetentionEnvironment.Set("400");

        Assert.ThrowsExactly<ArgumentOutOfRangeException>(() => CommandRunner.ResolveStoreOptions(null));
    }

    /// <summary>
    /// McMaster's <c>TryParse</c> takes "the value that follows after the flag" — the parser
    /// has already stripped <c>--unresolved-retention-days=</c>. The guard assertions make a
    /// wrong construction fail here rather than silently falling through to the environment
    /// fallback and passing for the wrong reason.
    /// </summary>
    private static CommandOption OptionWithValue(string value)
    {
        var option = new CommandOption("--unresolved-retention-days", CommandOptionType.SingleValue);
        Assert.IsTrue(option.TryParse(value));
        Assert.IsTrue(option.HasValue());
        Assert.AreEqual(value, option.Value());
        return option;
    }

    private sealed class RetentionEnvironment : IDisposable
    {
        private readonly string? _original;

        private RetentionEnvironment(string? original) => _original = original;

        public static RetentionEnvironment Set(string? value)
        {
            var original = Environment.GetEnvironmentVariable(CommandRunner.UnresolvedRetentionEnvName);
            Environment.SetEnvironmentVariable(CommandRunner.UnresolvedRetentionEnvName, value);
            return new RetentionEnvironment(original);
        }

        public void Dispose() =>
            Environment.SetEnvironmentVariable(CommandRunner.UnresolvedRetentionEnvName, _original);
    }
}
