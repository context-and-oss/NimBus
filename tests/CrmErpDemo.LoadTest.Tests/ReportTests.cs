#pragma warning disable CA1707, CA2007

using CrmErpDemo.LoadTest.Analysis;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;
using CrmErpDemo.LoadTest.Reporting;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.LoadTest.Tests;

[TestClass]
public sealed class ReportTests
{
    [TestMethod]
    public async Task A_run_is_written_and_read_back()
    {
        var directory = Path.Combine(Path.GetTempPath(), "crmerp-loadtest-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var summary = Ramp();
            await ReportWriter.WriteAsync(directory, summary, RecordedSeries.Load("sustained.csv"), CancellationToken.None);

            var read = await ReportWriter.ReadAsync(directory, CancellationToken.None);

            Assert.IsTrue(File.Exists(Path.Combine(directory, ReportWriter.MarkdownFile)));
            Assert.IsTrue(File.Exists(Path.Combine(directory, ReportWriter.SamplesFile)));
            Assert.AreEqual(summary.RunId, read.RunId);
            Assert.AreEqual(summary.LastSustainedRate, read.LastSustainedRate);
            Assert.AreEqual(summary.RoundTripLatency, read.RoundTripLatency);
            Assert.HasCount(summary.Steps.Count, read.Steps);
            Assert.AreEqual(summary.Steps[1].Verdict!.GrowingSeries, read.Steps[1].Verdict!.GrowingSeries);
            Assert.AreEqual(summary.Checks[0], read.Checks[0]);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public async Task A_burst_rate_of_infinity_survives_the_json()
    {
        var directory = Path.Combine(Path.GetTempPath(), "crmerp-loadtest-tests", Guid.NewGuid().ToString("N"));
        try
        {
            var burst = new RunSummary
            {
                RunId = "b1", Scenario = "burst", Path = "roundtrip", Profile = "local", Valid = true,
                Steps = [new StepSummary(0, double.PositiveInfinity, 500, 500, 0, 0, 125, null, null)],
            };
            await ReportWriter.WriteAsync(directory, burst, [], CancellationToken.None);

            var read = await ReportWriter.ReadAsync(directory, CancellationToken.None);

            Assert.IsTrue(double.IsPositiveInfinity(read.Steps[0].Rate));
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
    }

    [TestMethod]
    public void The_markdown_states_the_result_the_steps_and_the_checks()
    {
        var markdown = ReportWriter.Markdown(Ramp());

        StringAssert.Contains(markdown, "| Preset | tuned |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "**Last sustained rate: 4 transactions/s.**", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "Stopped at 8/s; the series that grew most was `DataPlatformEndpoint/DataPlatformEndpoint`", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| Round trip: account created → linked (crm-api clock) | 3 | 200 | 900 | 900 | 900 |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| created = linked | pass |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| no Failed messages | **FAIL** |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| `DataPlatformEndpoint/DataPlatformEndpoint` | 66 | 60 | 0.5 | 0 |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "Messages per transaction (Monitor feed): 6 published, 6 handled.", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "CrmAdapter: sessions 64", StringComparison.Ordinal);
    }

    [TestMethod]
    public void An_invalid_run_says_the_tool_was_the_limit()
    {
        var summary = new RunSummary { RunId = "x", Scenario = "steady", Path = "roundtrip", Profile = "local", Valid = false, SendLagPercent = 3.5, LagToleranceMs = 50 };

        StringAssert.Contains(ReportWriter.Markdown(summary), "the tool, not the target, was the limit", StringComparison.Ordinal);
    }

    [TestMethod]
    public void The_csv_has_a_column_pair_per_subscription()
    {
        var csv = ReportWriter.Csv(RecordedSeries.Load("sustained.csv"));
        var lines = csv.TrimEnd().Split('\n');

        StringAssert.StartsWith(lines[0], "elapsed_s,phase,step,target_rate,issued,completed,failed,outbox_pending,total_active,", StringComparison.Ordinal);
        StringAssert.Contains(lines[0], "Resolver/Resolver active,Resolver/Resolver dead-letter", StringComparison.Ordinal);
        Assert.HasCount(38, lines);
        Assert.AreEqual(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "RecordedSeries", "sustained.csv")), csv, "The writer reproduces the recorded format exactly.");
    }

    [TestMethod]
    public void A_comparison_shows_both_runs_and_the_change()
    {
        var a = Ramp();
        var b = new RunSummary
        {
            RunId = "r2", Scenario = "ramp", Path = "roundtrip", Profile = "local", Preset = "shipped", Valid = true,
            AchievedRate = 2, LastSustainedRate = 1, RoundTripLatency = new LatencySummary(10, 1000, 6000, 9000, 9000, 1500),
        };

        var rows = ReportComparer.Compare(a, b).ToDictionary(r => r.Metric);

        Assert.AreEqual("tuned", rows["Preset"].A);
        Assert.AreEqual("shipped", rows["Preset"].B);
        Assert.AreEqual("4", rows["Last sustained rate /s"].A);
        Assert.AreEqual("-75%", rows["Last sustained rate /s"].Change);
        Assert.AreEqual("+566.7%", rows["Round trip p95 ms"].Change);
        Assert.AreEqual("5/6", rows["Checks passed"].A);
        StringAssert.Contains(ReportComparer.Markdown(a, b), "| Preset | tuned | shipped |", StringComparison.Ordinal);
    }

    private static RunSummary Ramp()
    {
        var failing = new StepVerdict(1, 8, false, "DataPlatformEndpoint/DataPlatformEndpoint", 48, 40, 0, 0, 25,
            ["DataPlatformEndpoint/DataPlatformEndpoint grew by 48 messages; the limit is 40"]);
        return new RunSummary
        {
            RunId = "r1",
            Scenario = "ramp",
            Path = "roundtrip",
            Profile = "local",
            Preset = "tuned",
            Settings = "CrmAdapter: sessions 64, idle 00:00:01, prefetch 0\nOutbox: batch 250, poll as shipped",
            Broker = "emulator",
            StoreProvider = "sqlserver",
            Valid = true,
            Issued = 2160,
            Accepted = 2160,
            AchievedRate = 6,
            LastSustainedRate = 4,
            StoppedAtRate = 8,
            StoppedBy = failing.GrowingSeries,
            StopReasons = failing.Reasons,
            Steps =
            [
                new StepSummary(0, 4, 720, 720, 0, 0, 4, new StepVerdict(0, 4, true, "Resolver/Resolver", 3, 20, 0, 0, 25, []), null),
                new StepSummary(1, 8, 1440, 1440, 0, 0, 8, failing, null),
            ],
            PublishedPerTransaction = 6,
            HandledPerTransaction = 6,
            RoundTripLatency = Percentiles.Summarize([200, 150, 900]),
            Queues = [new QueueSummary("DataPlatformEndpoint/DataPlatformEndpoint", 66, 0, 60, 0.5)],
            PeakOutbox = 12,
            Checks =
            [
                new CheckResult("created = linked", true, "created 2160, linked 2160"),
                new CheckResult("drained", true, ""),
                new CheckResult("every accepted request created an account", true, ""),
                new CheckResult("exactly one ERP customer per CRM account", true, ""),
                new CheckResult("no dead-lettered messages", true, ""),
                new CheckResult("no Failed messages", false, "1 new Failed, 0 expected"),
            ],
            OutcomesAtEnd = [new EndpointOutcome("ErpEndpoint", 1, 0, 0, 0, 1)],
        };
    }
}
