#pragma warning disable CA1707, CA2007
using System;
using System.Linq;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore.SqlServer;

namespace NimBus.MessageStore.SqlServer.Tests;

/// <summary>
/// Naming rules for the embedded schema scripts. DbUp runs them in ordinal order of their
/// names and journals each under its name, so the four-digit number at the start of a file
/// name is what places a script after the ones it builds on. None of these tests needs a
/// database.
/// </summary>
[TestClass]
public sealed partial class SqlServerSchemaScriptNamingTests
{
    private const string ResourcePrefix = "NimBus.MessageStore.SqlServer.Schema.";

    private static readonly string[] ScriptFileNames = typeof(SqlServerSchemaInitializer).Assembly
        .GetManifestResourceNames()
        .Where(SqlServerSchemaInitializer.IsSchemaScript)
        .Select(name => name.StartsWith(ResourcePrefix, StringComparison.Ordinal) ? name[ResourcePrefix.Length..] : name)
        .Order(StringComparer.Ordinal)
        .ToArray();

    [TestMethod]
    public void Schema_scripts_are_discovered()
    {
        Assert.IsTrue(
            ScriptFileNames.Length >= 37,
            $"Expected the embedded schema scripts, found {ScriptFileNames.Length}.");
    }

    [TestMethod]
    public void Every_schema_script_is_named_with_a_four_digit_number_and_a_name()
    {
        var misnamed = ScriptFileNames.Where(name => !ScriptFileName().IsMatch(name)).ToArray();

        Assert.IsEmpty(
            misnamed,
            "A schema script is named NNNN_Name.sql, the number deciding where it runs: " + string.Join(", ", misnamed));
    }

    [TestMethod]
    public void No_two_schema_scripts_share_a_number()
    {
        var shared = ScriptFileNames
            .Select(name => ScriptFileName().Match(name))
            .Where(match => match.Success)
            .GroupBy(match => match.Groups["number"].Value, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => string.Join(" and ", group.Select(match => match.Value)))
            .ToArray();

        Assert.IsEmpty(
            shared,
            "Scripts that share a number run in the alphabetical order of the rest of their names, " +
            "which is not the order they were written in. Give the newer script the next free number " +
            "(a script no release contains can be renumbered; a released one must keep its name): " +
            string.Join("; ", shared));
    }

    [GeneratedRegex(@"^(?<number>\d{4})_[A-Za-z0-9_]+\.sql$", RegexOptions.CultureInvariant)]
    private static partial Regex ScriptFileName();
}
