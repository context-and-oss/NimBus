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

/// <summary>Reads a series in the tool's samples.csv format back into samples.</summary>
internal static class RecordedSeries
{
    public static IReadOnlyList<Sample> Load(string fileName)
    {
        var lines = File.ReadAllLines(Path.Combine(AppContext.BaseDirectory, "RecordedSeries", fileName));
        var header = lines[0].Split(',');
        var queueKeys = header.Skip(9).Where(h => h.EndsWith(" active", StringComparison.Ordinal))
            .Select(h => h[..^" active".Length]).ToList();
        var samples = new List<Sample>();
        foreach (var line in lines.Skip(1).Where(l => l.Length > 0))
        {
            var f = line.Split(',');
            var queues = queueKeys.Select((key, i) =>
            {
                var slash = key.IndexOf('/', StringComparison.Ordinal);
                return new QueueDepth(key[..slash], key[(slash + 1)..], Long(f[9 + (2 * i)]), Long(f[10 + (2 * i)]));
            }).ToList();
            samples.Add(new Sample(
                TimeSpan.FromSeconds(double.Parse(f[0], CultureInfo.InvariantCulture)),
                f[1],
                f[2].Length == 0 ? null : int.Parse(f[2], CultureInfo.InvariantCulture) - 1,
                double.Parse(f[3], CultureInfo.InvariantCulture),
                Long(f[4]), Long(f[5]), Long(f[6]),
                new BrokerSnapshot(queues, new Dictionary<string, long>()),
                f[7].Length == 0 ? null : Long(f[7]),
                null));
        }

        return samples;
    }

    private static long Long(string value) => long.Parse(value, CultureInfo.InvariantCulture);
}

internal static class Samples
{
    public static Sample At(double seconds, IEnumerable<QueueDepth> queues, long? outbox = 0, string phase = "send") =>
        new(TimeSpan.FromSeconds(seconds), phase, phase == "send" ? 0 : null, 1, 0, 0, 0,
            new BrokerSnapshot(queues.ToList(), new Dictionary<string, long>()), outbox, null);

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
