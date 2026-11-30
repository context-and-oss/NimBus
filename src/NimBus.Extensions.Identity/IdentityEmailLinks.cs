using System.Text;

namespace NimBus.Extensions.Identity;

/// <summary>
/// Builds the confirm-email and password-reset links from <see cref="NimBusIdentityOptions.PublicBaseUrl"/>.
/// Nothing from the request (Host, scheme, forwarded headers, path base) contributes, so a forged
/// <c>Host</c> header cannot redirect a genuine mail's link to another site.
/// </summary>
internal static class IdentityEmailLinks
{
    /// <summary>The configuration key operators set, named in log and exception messages.</summary>
    internal const string ConfigurationKey = "NimBusIdentity:PublicBaseUrl";

    /// <summary>True when a base URL is set; null, empty and whitespace count as unset.</summary>
    internal static bool IsConfigured(string? publicBaseUrl) => !string.IsNullOrWhiteSpace(publicBaseUrl);

    /// <summary>
    /// Returns why a configured base URL cannot carry the account path, or null when it can.
    /// The raw value is checked for <c>?</c> and <c>#</c> because <see cref="Uri"/> does not
    /// reliably report an empty query or fragment.
    /// </summary>
    internal static string? Validate(string publicBaseUrl)
    {
        var trimmed = publicBaseUrl.Trim();

        // On Unix a rooted path such as "/nimbus" parses as an absolute file:// URI.
        if (trimmed.StartsWith('/') || !Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            return $"PublicBaseUrl must be an absolute URL, but was '{publicBaseUrl}'.";

        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)
            return $"PublicBaseUrl must use the http or https scheme, but was '{publicBaseUrl}'.";

        if (publicBaseUrl.Contains('?', StringComparison.Ordinal))
            return $"PublicBaseUrl must not contain a query ('?'), because the account path is appended to it, but was '{publicBaseUrl}'.";

        if (publicBaseUrl.Contains('#', StringComparison.Ordinal))
            return $"PublicBaseUrl must not contain a fragment ('#'), because the account path is appended to it, but was '{publicBaseUrl}'.";

        return null;
    }

    /// <summary>
    /// Joins the base URL (trailing slash removed) and <paramref name="path"/>, then appends the
    /// URL-encoded query values.
    /// </summary>
    internal static string Build(string publicBaseUrl, string path, IReadOnlyList<KeyValuePair<string, string>> query)
    {
        var link = new StringBuilder(publicBaseUrl.Trim().TrimEnd('/')).Append(path);
        for (var i = 0; i < query.Count; i++)
        {
            link.Append(i == 0 ? '?' : '&')
                .Append(Uri.EscapeDataString(query[i].Key))
                .Append('=')
                .Append(Uri.EscapeDataString(query[i].Value));
        }

        return link.ToString();
    }
}
