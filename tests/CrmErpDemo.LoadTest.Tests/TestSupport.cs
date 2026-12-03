#pragma warning disable CA1707, CA2007

using System.Globalization;
using CrmErpDemo.LoadTest.Engine;
using CrmErpDemo.LoadTest.Observation;

namespace CrmErpDemo.LoadTest.Tests;

/// <summary>A clock that moves only when the scheduler waits or a test advances it.</summary>
internal sealed class ManualClock : ILoadClock
{
    public TimeSpan Elapsed { get; private set; }

    public List<TimeSpan> Waits { get; } = [];

    public void Advance(TimeSpan by) => Elapsed += by;

    public ValueTask WaitUntilAsync(TimeSpan due, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        Waits.Add(due);
        if (due > Elapsed) Elapsed = due;
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Reads a series in the tool's samples.csv format back into samples, by column name, so a file
/// copied from a real run's results directory loads as it is.
/// </summary>
internal static class RecordedSeries
{
    public static IReadOnlyList<Sample> Load(string fileName) =>
        Parse(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "RecordedSeries", fileName)));

    public static IReadOnlyList<Sample> Parse(string csv)
    {
        // A Windows checkout with core.autocrlf gives the recorded files CRLF line endings.
        var lines = csv.Split('\n').Select(l => l.TrimEnd('\r')).ToArray();
        var header = lines[0].Split(',');
        var column = header.Select((name, index) => (name, index)).ToDictionary(c => c.name, c => c.index, StringComparer.Ordinal);
        var queueKeys = Suffixed(header, " active");
        var topics = Suffixed(header, " scheduled");
        var endpoints = Suffixed(header, " failed");
        var samples = new List<Sample>();
        foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
        {
            var f = line.Split(',');
            string Cell(string name) => f[column[name]];
            long? Number(string name) => Cell(name).Length == 0 ? null : long.Parse(Cell(name), CultureInfo.InvariantCulture);

            // An unread broker leaves total_active empty; an unread Monitor feed leaves every endpoint's cells empty.
            BrokerSnapshot? broker = null;
            if (Number("total_active") is not null)
            {
                var queues = queueKeys.Select(key =>
                {
                    var slash = key.IndexOf('/', StringComparison.Ordinal);
                    return new QueueDepth(key[..slash], key[(slash + 1)..], Number($"{key} active") ?? 0, Number($"{key} dead-letter") ?? 0);
                }).ToList();
                var scheduled = topics.Where(t => Number($"{t} scheduled") is not null)
                    .ToDictionary(t => t, t => Number($"{t} scheduled")!.Value, StringComparer.Ordinal);
                broker = new BrokerSnapshot(queues, scheduled);
            }

            var outcomes = endpoints.Where(e => Number($"{e} failed") is not null)
                .Select(e => new EndpointOutcome(
                    e, Number($"{e} failed")!.Value, Number($"{e} deferred") ?? 0, Number($"{e} pending") ?? 0,
                    Number($"{e} dead-lettered") ?? 0, Number($"{e} blocked-sessions")))
                .ToList();

            samples.Add(new Sample(
                TimeSpan.FromSeconds(double.Parse(Cell("elapsed_s"), CultureInfo.InvariantCulture)),
                Cell("phase"),
                Number("step") is { } step ? (int)step - 1 : null,
                double.Parse(Cell("target_rate"), CultureInfo.InvariantCulture),
                Number("issued") ?? 0, Number("completed") ?? 0, Number("failed") ?? 0,
                broker,
                Number("outbox_pending"),
                Number("outbox_parked"),
                outcomes.Count > 0 ? outcomes : null));
        }

        return samples;
    }

    private static List<string> Suffixed(string[] header, string suffix) =>
        header.Where(h => h.EndsWith(suffix, StringComparison.Ordinal)).Select(h => h[..^suffix.Length]).ToList();
}

internal static class Samples
{
    public static Sample At(double seconds, IEnumerable<QueueDepth> queues, long? outbox = 0, string phase = "send", long? parked = 0) =>
        new(TimeSpan.FromSeconds(seconds), phase, phase == "send" ? 0 : null, 1, 0, 0, 0,
            new BrokerSnapshot(queues.ToList(), new Dictionary<string, long>()), outbox, parked, null);

    public static QueueDepth Queue(string key, long active, long deadLetter = 0)
    {
        var slash = key.IndexOf('/', StringComparison.Ordinal);
        return new QueueDepth(key[..slash], key[(slash + 1)..], active, deadLetter);
    }
}

/// <summary>An HTTP handler that answers from a function and remembers the requests.</summary>
internal sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
{
    public List<(HttpMethod Method, string Path, string? Body)> Requests { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? null : await request.Content.ReadAsStringAsync(cancellationToken);
        lock (Requests) Requests.Add((request.Method, request.RequestUri!.AbsolutePath, body));
        return respond(request);
    }
}
