using System.Threading.Tasks;

namespace NimBus.WebApp.Services;

/// <summary>
/// Whether the caller may match a term against stored error text. Error text is shown to callers
/// without PiiReader only after scrubbing: sensitive values of the event and, for every event type,
/// credential-shaped values are replaced. A match is made on the text as stored, so it needs PiiReader.
/// </summary>
internal static class ErrorTextSearchPolicy
{
    /// <summary>The problem's code when a search is refused; the Failed page recognizes the refusal by it.</summary>
    internal const string RefusalCode = "ErrorTextSearchRequiresPiiReader";

    /// <summary>The problem's detail when a search is refused.</summary>
    internal const string RefusalDetail =
        "Searching error text requires PiiReader. A site Owner can grant it on the Access Control page. Clear the error text to continue with your other filters.";

    /// <summary>The problem's detail when an alert-rule error-text match is refused.</summary>
    internal const string AlertRuleRefusalDetail =
        "Matching error text in an alert rule requires PiiReader. A site Owner can grant it on the Access Control page. Clear the error text to continue.";

    /// <summary>True for a PiiReader, and for anyone when <paramref name="term"/> is blank.</summary>
    internal static async Task<bool> IsAllowedAsync(IEndpointAuthorizationService authorization, string? term)
        => string.IsNullOrWhiteSpace(term) || await authorization.CanReadPiiAsync().ConfigureAwait(false);
}
