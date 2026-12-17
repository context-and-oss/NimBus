using System;
using System.Threading.Tasks;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.WebApp.Services;

/// <summary>
/// Retries conditional <see cref="IEndpointMetadataStore.TrySetEndpointMetadata"/> writes so
/// concurrent ownership, heartbeat and subscription-status writers never overwrite each other.
/// </summary>
public static class EndpointMetadataWriter
{
    /// <summary>Maximum number of conditional write attempts before giving up.</summary>
    public const int MaxAttempts = 5;

    /// <summary>
    /// Runs a read-modify-write loop on <paramref name="endpointId"/> using
    /// <see cref="IEndpointMetadataStore.TrySetEndpointMetadata"/>. Each attempt reads the latest
    /// record (or uses <paramref name="initial"/> on the first attempt when <paramref name="hasInitial"/>
    /// is true), invokes <paramref name="buildCandidate"/>, and stops with <c>false</c> when
    /// <paramref name="buildCandidate"/> returns <c>null</c> or when <see cref="MaxAttempts"/>
    /// attempts fail with a revision conflict.
    /// </summary>
    /// <param name="store">The metadata store.</param>
    /// <param name="endpointId">The endpoint whose metadata is being updated.</param>
    /// <param name="buildCandidate">Builds the metadata record to write from the latest stored copy, or returns null to abort.</param>
    /// <param name="hasInitial">When true, uses <paramref name="initial"/> for the first attempt instead of re-reading.</param>
    /// <param name="initial">The record already read by the caller (may be null when absent).</param>
    /// <returns>True when the conditional write succeeded; false when aborted or out of attempts.</returns>
    public static async Task<bool> TryUpdateAsync(
        IEndpointMetadataStore store,
        string endpointId,
        Func<EndpointMetadata?, EndpointMetadata?> buildCandidate,
        bool hasInitial = false,
        EndpointMetadata? initial = null)
    {
        ArgumentNullException.ThrowIfNull(store);
        ArgumentNullException.ThrowIfNull(buildCandidate);

        for (var attempt = 1; attempt <= MaxAttempts; attempt++)
        {
            var current = attempt == 1 && hasInitial
                ? initial
                : await store.GetEndpointMetadata(endpointId).ConfigureAwait(false);

            var candidate = buildCandidate(current);
            if (candidate is null)
            {
                return false;
            }

            if (await store.TrySetEndpointMetadata(candidate, current?.Revision).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// Persists an already-validated and audited ownership change starting from
    /// <paramref name="initial"/>. On a revision conflict the record is re-read: if its
    /// <see cref="EndpointOwnershipEditor.Version"/> still matches <paramref name="initial"/>,
    /// only non-ownership state (heartbeat or subscription status) changed and the same
    /// <paramref name="patch"/> is re-merged onto the fresh record; if ownership changed, the
    /// write stops and returns <c>false</c>.
    /// </summary>
    /// <param name="store">The metadata store.</param>
    /// <param name="editor">The ownership editor used to normalize re-merged records.</param>
    /// <param name="endpointId">The endpoint being updated.</param>
    /// <param name="initial">The record read before validation and auditing (may be null when absent).</param>
    /// <param name="firstNormalized">The validated and normalized record built from <paramref name="initial"/>.</param>
    /// <param name="patch">The ownership patch to re-apply onto a fresh record after a non-ownership conflict.</param>
    /// <returns>True when the conditional write succeeded; false when ownership changed concurrently or attempts ran out.</returns>
    public static Task<bool> TrySaveOwnershipAsync(
        IEndpointMetadataStore store,
        EndpointOwnershipEditor editor,
        string endpointId,
        EndpointMetadata? initial,
        EndpointMetadata firstNormalized,
        EndpointOwnershipPatch patch)
    {
        ArgumentNullException.ThrowIfNull(editor);
        ArgumentNullException.ThrowIfNull(firstNormalized);
        ArgumentNullException.ThrowIfNull(patch);

        var expectedOwnershipVersion = EndpointOwnershipEditor.Version(initial);
        var isFirst = true;

        return TryUpdateAsync(
            store,
            endpointId,
            current =>
            {
                if (isFirst)
                {
                    isFirst = false;
                    return firstNormalized;
                }

                if (!string.Equals(EndpointOwnershipEditor.Version(current), expectedOwnershipVersion, StringComparison.Ordinal))
                {
                    return null;
                }

                var remerged = EndpointOwnershipEditor.Merge(endpointId, current, patch).Merged;
                return editor.Normalize(remerged);
            },
            hasInitial: true,
            initial: initial);
    }

    /// <summary>
    /// Persists <see cref="EndpointMetadata.SubscriptionStatus"/> on the freshest stored record,
    /// preserving any concurrent ownership or heartbeat changes.
    /// </summary>
    /// <param name="store">The metadata store.</param>
    /// <param name="endpointId">The endpoint whose subscription status is being stored.</param>
    /// <param name="subscriptionStatus">The probed or requested subscription status.</param>
    /// <returns>True when the conditional write succeeded; false when attempts ran out.</returns>
    public static Task<bool> TrySetSubscriptionStatusAsync(
        IEndpointMetadataStore store,
        string endpointId,
        bool subscriptionStatus)
    {
        return TryUpdateAsync(
            store,
            endpointId,
            current =>
            {
                var next = current is null
                    ? new EndpointMetadata { EndpointId = endpointId }
                    : EndpointOwnershipEditor.Merge(endpointId, current, new EndpointOwnershipPatch()).Merged;
                next.SubscriptionStatus = subscriptionStatus;
                return next;
            });
    }
}
