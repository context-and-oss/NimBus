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
    public void A_recorded_series_with_crlf_line_endings_parses_like_one_with_lf()
    {
        // A Windows checkout with core.autocrlf turns the recorded series into CRLF files.
        var path = Path.Combine(AppContext.BaseDirectory, "RecordedSeries", "sustained.csv");
        var lf = File.ReadAllText(path).Replace("\r\n", "\n", StringComparison.Ordinal);
        var crlf = lf.Replace("\n", "\r\n", StringComparison.Ordinal);

        var expected = RecordedSeries.Parse(lf);
        var actual = RecordedSeries.Parse(crlf);

        Assert.HasCount(expected.Count, actual);
        for (var i = 0; i < expected.Count; i++)
        {
            Assert.AreEqual(expected[i].TotalActive, actual[i].TotalActive);
            Assert.AreEqual(expected[i].OutboxParked, actual[i].OutboxParked);
            Assert.AreEqual(expected[i].Endpoints?.Sum(e => e.BlockedSessions), actual[i].Endpoints?.Sum(e => e.BlockedSessions));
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
    [DataRow(0.025000005, "0.025")]
    [DataRow(0.2666674, "0.27")]
    [DataRow(0.0, "0")]
    [DataRow(1.0, "1")]
    [DataRow(12.5, "12.5")]
    public void A_rate_below_one_keeps_two_significant_digits(double rate, string expected) =>
        Assert.AreEqual(expected, ReportWriter.Rate(rate));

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
        StringAssert.Contains(markdown, "| Subscription | Peak backlog | Backlog at send end | Observed drain rate msg/s |", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "It is the subscription's ceiling only when nothing upstream still fed it", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "Messages per transaction, estimated: 6 published, 6 handled.", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "includes any other traffic in those minutes", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "CrmAdapter: sessions 64", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_step_judged_against_the_one_message_minimum_says_so()
    {
        var summary = new RunSummary
        {
            RunId = "s1", Scenario = "ramp", Path = "roundtrip", Profile = "local", Valid = true,
            Steps =
            [
                new StepSummary(0, 0.05, 9, 9, 0, 0, 0.05, new StepVerdict(0, 0.05, true, "Resolver/Resolver", 0.2, 1, 0, 0, 25, [], MinimumLimitApplied: true), null),
                new StepSummary(1, 4, 720, 720, 0, 0, 4, new StepVerdict(1, 4, true, "Resolver/Resolver", 3, 20, 0, 0, 25, []), null),
            ],
        };

        var steps = ReportWriter.Markdown(summary).Split('\n').Where(l => l.StartsWith("| 1 |", StringComparison.Ordinal) || l.StartsWith("| 2 |", StringComparison.Ordinal)).ToList();

        StringAssert.EndsWith(steps[0], "| sustained (one-message minimum limit) |", StringComparison.Ordinal);
        StringAssert.EndsWith(steps[1], "| sustained |", StringComparison.Ordinal);
    }

    [TestMethod]
    public void An_invalid_run_says_the_tool_was_the_limit()
    {
        var summary = new RunSummary
        {
            RunId = "x", Scenario = "steady", Path = "roundtrip", Profile = "local", Valid = false,
            SendLagPercent = 3.5, SchedulerLagPercent = 3.4, LagToleranceMs = 50,
        };

        var markdown = ReportWriter.Markdown(summary);

        StringAssert.Contains(markdown, "**Invalid run**: 3.5% of requests were sent late", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "The tool, not the target, was the limit", StringComparison.Ordinal);
    }

    [TestMethod]
    public void An_invalid_run_that_waited_for_connections_says_so_and_does_not_blame_the_scheduler()
    {
        var summary = new RunSummary
        {
            RunId = "x", Scenario = "steady", Path = "roundtrip", Profile = "local", Valid = false,
            SendLagPercent = 40, SchedulerLagPercent = 0.2, LagToleranceMs = 50,
        };

        var markdown = ReportWriter.Markdown(summary);

        StringAssert.Contains(markdown, "waited for a free connection to crm-api", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "Raise --connections", StringComparison.Ordinal);
        Assert.IsFalse(markdown.Contains("The tool, not the target, was the limit", StringComparison.Ordinal));
        StringAssert.Contains(markdown, "Send lag 40%: 0.2% issued late by the scheduler, the rest waiting for a free connection.", StringComparison.Ordinal);
    }

    [TestMethod]
    public void A_ramp_that_stopped_at_a_step_it_could_not_judge_does_not_report_a_failure_of_the_target()
    {
        var unjudged = new StepVerdict(1, 8, false, null, 0, 40, 0, 0, 25,
            ["the broker was read in only 2 of 25 samples; at least 20 are needed"], Inconclusive: true);
        var summary = new RunSummary
        {
            RunId = "u1", Scenario = "ramp", Path = "roundtrip", Profile = "local", Valid = true,
            LastSustainedRate = 4, StoppedAtRate = 8, StoppedWithoutVerdict = true, StopReasons = unjudged.Reasons,
            Steps =
            [
                new StepSummary(0, 4, 720, 720, 0, 0, 4, new StepVerdict(0, 4, true, "Resolver/Resolver", 3, 20, 0, 0, 25, []), null),
                new StepSummary(1, 8, 1440, 1440, 0, 0, 8, unjudged, null),
            ],
        };

        var markdown = ReportWriter.Markdown(summary);

        StringAssert.Contains(markdown, "**Stopped at 8/s without a verdict**", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "The target did not fail it", StringComparison.Ordinal);
        StringAssert.Contains(markdown, "| **not judged**: the broker was read in only 2 of 25 samples", StringComparison.Ordinal);
        Assert.IsFalse(markdown.Contains("**failed**", StringComparison.Ordinal));
    }

    [TestMethod]
    public void The_csv_has_a_column_pair_per_subscription()
    {
        var csv = ReportWriter.Csv(RecordedSeries.Load("sustained.csv"));
        var lines = csv.TrimEnd().Split('\n');

        StringAssert.StartsWith(lines[0], "elapsed_s,phase,step,target_rate,issued,completed,failed,outbox_pending,outbox_parked,total_active,total_scheduled,", StringComparison.Ordinal);
        StringAssert.Contains(lines[0], "Resolver/Resolver active,Resolver/Resolver dead-letter", StringComparison.Ordinal);
        Assert.HasCount(38, lines);
        Assert.AreEqual(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "RecordedSeries", "sustained.csv")), csv, "The writer reproduces the recorded format exactly.");
    }

    [TestMethod]
    public void The_csv_keeps_scheduled_counts_per_topic_and_the_Monitor_outcomes_per_endpoint()
    {
        var read = new Sample(
            TimeSpan.FromSeconds(5), "send", 0, 4, 20, 18, 1,
            new BrokerSnapshot([Samples.Queue("ErpEndpoint/ErpEndpoint", 7, 1)], new Dictionary<string, long> { ["ErpEndpoint"] = 3, ["Resolver"] = 0 }),
            2, 1,
            [new EndpointOutcome("ErpEndpoint", 4, 6, 1, 2, 3), new EndpointOutcome("CrmEndpoint", 0, 0, 0, 0, null)]);
        var unread = new Sample(TimeSpan.FromSeconds(10), "drain", null, 0, 20, 20, 1, null, null, null, null);

        var lines = ReportWriter.Csv([read, unread]).TrimEnd().Split('\n');

        Assert.AreEqual(
            ReportWriter.CsvFixedColumns +
            ",ErpEndpoint/ErpEndpoint active,ErpEndpoint/ErpEndpoint dead-letter,ErpEndpoint scheduled,Resolver scheduled" +
            ",CrmEndpoint failed,CrmEndpoint deferred,CrmEndpoint pending,CrmEndpoint dead-lettered,CrmEndpoint blocked-sessions" +
            ",ErpEndpoint failed,ErpEndpoint deferred,ErpEndpoint pending,ErpEndpoint dead-lettered,ErpEndpoint blocked-sessions",
            lines[0]);
        Assert.AreEqual("5.0,send,1,4,20,18,1,2,1,7,3,7,1,3,0,0,0,0,0,,4,6,1,2,3", lines[1]);
        Assert.AreEqual("10.0,drain,,0,20,20,1,,,,,,,,,,,,,,,,,,", lines[2], "An observer that gave no answer leaves its cells empty, not zero.");
    }

    [TestMethod]
    public void A_written_series_reads_back_with_its_scheduled_counts_and_outcomes()
    {
        var sample = new Sample(
            TimeSpan.FromSeconds(5), "send", 0, 4, 20, 18, 1,
            new BrokerSnapshot([Samples.Queue("ErpEndpoint/ErpEndpoint", 7, 1)], new Dictionary<string, long> { ["ErpEndpoint"] = 3 }),
            2, 1,
            [new EndpointOutcome("ErpEndpoint", 4, 6, 1, 2, 3)]);

        var read = RecordedSeries.Parse(ReportWriter.Csv([sample])).Single();

        Assert.AreEqual(3, read.TotalScheduled);
        Assert.AreEqual(1, read.OutboxParked);
        Assert.AreEqual(sample.Endpoints![0], read.Endpoints!.Single());
        Assert.AreEqual(sample.Broker!.Queues[0], read.Broker!.Queues.Single());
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

    [TestMethod]
    public async Task The_report_command_prints_a_comparison_without_wrapping_its_rows()
    {
        // Found by the first real comparison: printed through the console library, a row longer
        // than 80 characters was broken in two whenever the output was not a terminal.
        var directory = Path.Combine(Path.GetTempPath(), "crmerp-loadtest-tests", Guid.NewGuid().ToString("N"));
        var a = Ramp();
        var b = new RunSummary
        {
            RunId = "r2", Scenario = "ramp", Path = "roundtrip", Profile = "local", Preset = "shipped", Valid = true,
            AchievedRate = 2, LastSustainedRate = 1, StoppedBy = a.StoppedBy,
        };
        var original = Console.Out;
        using var captured = new StringWriter();
        try
        {
            await ReportWriter.WriteAsync(Path.Combine(directory, "r1"), a, [], CancellationToken.None);
            await ReportWriter.WriteAsync(Path.Combine(directory, "r2"), b, [], CancellationToken.None);
            Console.SetOut(captured);

            var exit = (int)typeof(ReportWriter).Assembly.EntryPoint!
                .Invoke(null, [new[] { "report", "--compare", "r1", "r2", "--output", directory }])!;

            Assert.AreEqual(0, exit);
        }
        finally
        {
            Console.SetOut(original);
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }

        var expected = ReportComparer.Markdown(a, b);
        StringAssert.Contains(expected, "| Stopped by | DataPlatformEndpoint/DataPlatformEndpoint | DataPlatformEndpoint/DataPlatformEndpoint |", StringComparison.Ordinal);
        Assert.AreEqual(expected, captured.ToString());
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
                new CheckResult("exactly one ERP customer per CRM account, and the link names it", true, ""),
                new CheckResult("no dead-lettered messages", true, ""),
                new CheckResult("no Failed messages", false, "1 new Failed, 0 expected"),
            ],
            OutcomesAtEnd = [new EndpointOutcome("ErpEndpoint", 1, 0, 0, 0, 1)],
        };
    }
}
