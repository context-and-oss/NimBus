using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using NimBus.MessageStore.States;

namespace NimBus.MessageStore.Abstractions;

/// <summary>
/// Stores approval requests (Spec 051 §3): one record per request, with who asked, the suspect
/// fields and their evidence, the state, who decided and with which values, and the operation
/// that carried it out. A separate optional capability (ADR-018): without a registered
/// implementation the WebApp offers no approval requests.
/// </summary>
public interface IApprovalRequestStore
{
    /// <summary>
    /// Stores <paramref name="request"/> as a new request, atomically with two rules: a request
    /// with the same <see cref="ApprovalRequest.RequestId"/> is returned instead
    /// (<see cref="ApprovalRequestCreateOutcome.Exists"/>), and a message
    /// (<see cref="ApprovalRequest.EndpointId"/> and <see cref="ApprovalRequest.EventId"/>) holds at
    /// most one <see cref="ApprovalRequestState.Pending"/> request, which is returned instead
    /// (<see cref="ApprovalRequestCreateOutcome.PendingExists"/>). The same id takes precedence.
    /// The store sets <see cref="ApprovalRequest.Version"/>.
    /// </summary>
    /// <param name="request">The new request, in state Pending.</param>
    Task<ApprovalRequestCreateResult> TryCreateApprovalRequest(ApprovalRequest request);

    /// <summary>The request, or null when it does not exist or was purged.</summary>
    /// <param name="requestId">The request id.</param>
    Task<ApprovalRequest?> GetApprovalRequest(string requestId);

    /// <summary>
    /// Replaces the stored request when its version still equals
    /// <paramref name="expectedVersion"/>; on success <paramref name="request"/> carries the new
    /// version. A request that leaves Pending frees its message for another request.
    /// </summary>
    /// <param name="request">The changed request.</param>
    /// <param name="expectedVersion">The version the caller read.</param>
    /// <returns>False when the request changed or no longer exists; nothing is written.</returns>
    Task<bool> TryUpdateApprovalRequest(ApprovalRequest request, string expectedVersion);

    /// <summary>
    /// The requests matching <paramref name="query"/>, oldest first by
    /// <see cref="ApprovalRequest.CreatedAtUtc"/>, ties by request id compared ordinally, at most
    /// <see cref="ApprovalRequestQuery.Limit"/>.
    /// </summary>
    /// <param name="query">The filter.</param>
    Task<IReadOnlyList<ApprovalRequest>> ListApprovalRequests(ApprovalRequestQuery query);

    /// <summary>Deletes a request, whatever its state.</summary>
    /// <param name="requestId">The request id.</param>
    /// <returns>False when there was none.</returns>
    Task<bool> DeleteApprovalRequest(string requestId);

    /// <summary>
    /// Deletes up to <paramref name="limit"/> requests whose
    /// <see cref="ApprovalRequest.PurgeAtUtc"/> is before <paramref name="nowUtc"/>.
    /// </summary>
    /// <param name="nowUtc">The current time.</param>
    /// <param name="limit">The most requests to delete.</param>
    /// <returns>The number deleted.</returns>
    Task<int> PurgeExpiredApprovalRequests(DateTime nowUtc, int limit);
}
