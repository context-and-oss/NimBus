using System.Text.Json;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using NimBus.Core.Messages.PII;

namespace NimBus.Shared;

internal static class WrittenDateScrubber
{
    public static IReadOnlyList<string> Collect(string? eventJson, IReadOnlyCollection<string> collected)
    {
        if (string.IsNullOrWhiteSpace(eventJson) || collected.Count == 0) return [];
        var quoted = collected.Where(v => v.Length > 2 && v[0] == '"' && v[^1] == '"').ToHashSet(StringComparer.Ordinal);
        if (quoted.Count == 0) return [];
        try
        {
            using var doc = JsonDocument.Parse(eventJson, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
            var found = new HashSet<string>(StringComparer.Ordinal);
            Walk(doc.RootElement, quoted, found);
            return found.Count == 0 ? [] : [.. found.OrderByDescending(v => v.Length)];
        }
        catch (Exception) { return []; }
    }
    public static string? Scrub(string? text, IReadOnlyCollection<string>? dates, Action? checkTime = null)
    {
        if (string.IsNullOrWhiteSpace(text) || dates is null || dates.Count == 0) return text;
        foreach (var value in dates)
        {
            checkTime?.Invoke();
            text = text.Replace(value, EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal);
            if (value.Contains('/', StringComparison.Ordinal) && text.Contains("\\/", StringComparison.Ordinal))
                text = text.Replace(value.Replace("/", "\\/", StringComparison.Ordinal), EventJsonMasker.DefaultRedactToken, StringComparison.Ordinal);
        }
        return text;
    }
    private static void Walk(JsonElement el, HashSet<string> quoted, HashSet<string> found)
    {
        if (el.ValueKind == JsonValueKind.Object) { var last = new Dictionary<string, JsonElement>(StringComparer.Ordinal); foreach (var p in el.EnumerateObject()) last[p.Name] = p.Value; foreach (var v in last.Values) Walk(v, quoted, found); }
        else if (el.ValueKind == JsonValueKind.Array) { foreach (var item in el.EnumerateArray()) Walk(item, quoted, found); }
        else if (el.ValueKind == JsonValueKind.String && el.GetString() is { Length: >= 9 } s && (s.StartsWith("/Date(", StringComparison.Ordinal) || (s.Length >= 16 && char.IsAsciiDigit(s[0]) && s[4] == '-' && s[10] == 'T'))
            && JToken.Parse(el.GetRawText()) is { Type: JTokenType.Date } t && quoted.Contains(t.ToString(Formatting.None)))
            found.Add(s);
    }
}
