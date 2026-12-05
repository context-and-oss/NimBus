#pragma warning disable CA1707, CA2007

using System.Diagnostics.Metrics;
using System.Reflection;
using System.Text.RegularExpressions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core.Diagnostics;

namespace NimBus.CommandLine.Tests;

/// <summary>
/// The platform alerts and the workbook query NimBus's own OpenTelemetry metrics by name in
/// customMetrics (hardening part 2). Renaming an instrument in <see cref="NimBusMeters"/>, or a tag
/// the queries filter or split on, would leave those queries silently empty, so it fails here.
/// </summary>
[TestClass]
public sealed partial class MonitorMetricNameSyncTests
{
    [TestMethod]
    public void Every_metric_the_alerts_and_workbook_query_is_a_NimBus_instrument()
    {
        var instruments = InstrumentNames();
        var used = Sources().SelectMany(source => MetricNames(source.Text).Select(name => (source.Name, name))).ToList();

        Assert.IsNotEmpty(used, "No metric names found in the alert and workbook queries.");
        foreach (var (source, name) in used)
        {
            Assert.Contains(name, instruments, $"{source} queries '{name}', which NimBusMeters does not define.");
        }
    }

    [TestMethod]
    public void Every_dimension_the_queries_use_is_a_tag_the_code_records()
    {
        var coreSources = string.Join('\n', Directory.GetFiles(Path.Combine(SiteHardeningTests.RepositoryRoot(), "src", "NimBus.Core"), "*.cs", SearchOption.AllDirectories)
            .Select(File.ReadAllText));

        foreach (var (source, text) in Sources())
        {
            foreach (Match match in Dimension().Matches(text))
            {
                var tag = match.Groups["tag"].Value;
                Assert.Contains($"\"{tag}\"", coreSources, StringComparison.Ordinal, $"{source} reads customDimensions['{tag}'], which no NimBus.Core code records.");
            }
        }
    }

    [TestMethod]
    public void Every_nimbus_token_in_the_queries_is_a_metric_or_a_tag()
    {
        var instruments = InstrumentNames();
        foreach (var (source, text) in Sources())
        {
            var tags = Dimension().Matches(text).Select(m => m.Groups["tag"].Value).ToHashSet(StringComparer.Ordinal);
            foreach (Match match in NimBusToken().Matches(text))
            {
                var token = match.Groups["token"].Value;
                Assert.IsTrue(instruments.Contains(token) || tags.Contains(token),
                    $"{source} mentions '{token}', which is neither a NimBusMeters instrument nor a dimension it reads.");
            }
        }
    }

    private static HashSet<string> InstrumentNames() =>
        typeof(NimBusMeters).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Select(field => field.GetValue(null))
            .OfType<Instrument>()
            .Select(instrument => instrument.Name)
            .ToHashSet(StringComparer.Ordinal);

    /// <summary>Metric names in <c>name == '...'</c>, <c>metric: '...'</c> and <c>name in ('...', ...)</c>.</summary>
    private static IEnumerable<string> MetricNames(string text)
    {
        foreach (Match match in SingleName().Matches(text))
        {
            yield return match.Groups["name"].Value;
        }

        foreach (Match list in NameList().Matches(text))
        {
            foreach (Match item in Regex.Matches(list.Groups["list"].Value, @"'(?<name>[^']+)'"))
            {
                yield return item.Groups["name"].Value;
            }
        }
    }

    private static IEnumerable<(string Name, string Text)> Sources()
    {
        var root = SiteHardeningTests.RepositoryRoot();
        yield return ("monitorAlerts.bicep", SiteHardeningTests.Template("templates", "monitorAlerts.bicep").Replace("\\'", "'", StringComparison.Ordinal));
        foreach (var path in Directory.GetFiles(Path.Combine(root, "deploy", "workbooks"), "*.json"))
        {
            yield return (Path.GetFileName(path), File.ReadAllText(path));
        }
    }

    [GeneratedRegex(@"(?:name ==|metric:) '(?<name>nimbus\.[a-z0-9_.]+)'")]
    private static partial Regex SingleName();

    [GeneratedRegex(@"name in \((?<list>[^)]*)\)")]
    private static partial Regex NameList();

    [GeneratedRegex(@"customDimensions\['(?<tag>[^']+)'\]")]
    private static partial Regex Dimension();

    [GeneratedRegex(@"'(?<token>nimbus\.[a-z0-9_.]+)'")]
    private static partial Regex NimBusToken();
}
