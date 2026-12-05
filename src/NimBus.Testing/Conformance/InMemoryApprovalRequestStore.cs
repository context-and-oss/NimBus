using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;

namespace NimBus.Testing.Conformance;

/// <summary>
/// In-memory <see cref="IApprovalRequestStore"/>. Every read and write copies the request, so no
/// caller holds a stored instance by reference.
/// </summary>
public class InMemoryApprovalRequestStore : IApprovalRequestStore
{
    private readonly object _lock = new();
    private readonly Dictionary<string, ApprovalRequest> _requests = new(StringComparer.Ordinal);

    /// <inheritdoc />
    public virtual Task<ApprovalRequestCreateResult> TryCreateApprovalRequest(ApprovalRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.RequestId);
        lock (_lock)
        {
            if (_requests.TryGetValue(request.RequestId, out var existing))
                return Task.FromResult(new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.Exists, existing.Clone()));

            var pending = _requests.Values.FirstOrDefault(r => r.State == ApprovalRequestState.Pending
                && string.Equals(r.EndpointId, request.EndpointId, StringComparison.OrdinalIgnoreCase)
                && string.Equals(r.EventId, request.EventId, StringComparison.Ordinal));
            if (pending is not null)
                return Task.FromResult(new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.PendingExists, pending.Clone()));

            var stored = request.Clone();
            stored.Version = NewVersion();
            _requests[stored.RequestId] = stored;
            request.Version = stored.Version;
            return Task.FromResult(new ApprovalRequestCreateResult(ApprovalRequestCreateOutcome.Created, stored.Clone()));
        }
    }

    /// <inheritdoc />
    public virtual Task<ApprovalRequest?> GetApprovalRequest(string requestId)
    {
        lock (_lock)
        {
            return Task.FromResult(_requests.TryGetValue(requestId, out var stored) ? stored.Clone() : null);
        }
    }

    /// <inheritdoc />
    public virtual Task<bool> TryUpdateApprovalRequest(ApprovalRequest request, string expectedVersion)
    {
        ArgumentNullException.ThrowIfNull(request);
        lock (_lock)
        {
            if (!_requests.TryGetValue(request.RequestId, out var stored) || stored.Version != expectedVersion)
                return Task.FromResult(false);

            var replacement = request.Clone();
            replacement.Version = NewVersion();
            _requests[replacement.RequestId] = replacement;
            request.Version = replacement.Version;
            return Task.FromResult(true);
        }
    }

    /// <inheritdoc />
    public virtual Task<IReadOnlyList<ApprovalRequest>> ListApprovalRequests(ApprovalRequestQuery query)
    {
        ArgumentNullException.ThrowIfNull(query);
        lock (_lock)
        {
            IReadOnlyList<ApprovalRequest> listed = _requests.Values
                .Where(query.Matches)
                .OrderBy(r => r.CreatedAtUtc)
                .ThenBy(r => r.RequestId, StringComparer.Ordinal)
                .Take(Math.Max(0, query.Limit))
                .Select(r => r.Clone())
                .ToList();
            return Task.FromResult(listed);
        }
    }

    /// <inheritdoc />
    public virtual Task<bool> DeleteApprovalRequest(string requestId)
    {
        lock (_lock)
        {
            return Task.FromResult(_requests.Remove(requestId));
        }
    }

    /// <inheritdoc />
    public virtual Task<int> PurgeExpiredApprovalRequests(DateTime nowUtc, int limit)
    {
        lock (_lock)
        {
            var expired = _requests.Values
                .Where(r => r.PurgeAtUtc < nowUtc)
                .OrderBy(r => r.PurgeAtUtc)
                .Take(Math.Max(0, limit))
                .Select(r => r.RequestId)
                .ToList();
            foreach (var id in expired)
                _requests.Remove(id);
            return Task.FromResult(expired.Count);
        }
    }

    private static string NewVersion() => Guid.NewGuid().ToString("N");
}
