#pragma warning disable CA1707, CA2007
using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.MessageStore;
using NimBus.WebApp.Controllers.ApiContract;
using NimBus.WebApp.Services;
using NimBus.WebApp.Services.AzureCost;
using Api = NimBus.WebApp.ManagementApi;

namespace NimBus.WebApp.Tests.AzureCost;

[TestClass]
public class CostApiTests
{
    [TestMethod]
    public async Task AllEndpoints_ForbidNonSiteOwners()
    {
        var auth = new FakeAuthService(isSiteOwner: false);
        var impl = new CostImplementation(new FakeSnapshotService(), auth);

        var statusRes = await impl.GetAdminCostStatusAsync();
        var summaryRes = await impl.GetAdminCostSummaryAsync();
        var refreshRes = await impl.PostAdminCostRefreshAsync();

        Assert.IsInstanceOfType<ForbidResult>(statusRes.Result);
        Assert.IsInstanceOfType<ForbidResult>(summaryRes.Result);
        Assert.IsInstanceOfType<ForbidResult>(refreshRes.Result);
    }

    [TestMethod]
    public async Task GetStatusAndSummary_SucceedForSiteOwner()
    {
        var auth = new FakeAuthService(isSiteOwner: true);
        var impl = new CostImplementation(new FakeSnapshotService(), auth);

        var statusRes = await impl.GetAdminCostStatusAsync();
        var statusObj = AssertOk<Api.AzureCostFeatureStatus>(statusRes);
        Assert.IsTrue(statusObj.Enabled);
        Assert.AreEqual("rg-nimbus-prod", statusObj.ResourceGroupName);

        var summaryRes = await impl.GetAdminCostSummaryAsync();
        var summaryObj = AssertOk<Api.AzureCostSummary>(summaryRes);
        Assert.AreEqual("ok", summaryObj.Status);
        Assert.AreEqual("USD", summaryObj.Currency);
        Assert.AreEqual(144.75, summaryObj.MonthToDate);
    }

    [TestMethod]
    public async Task PostRefresh_Returns409ConflictWithNextRefreshWhenCooldownActive()
    {
        var retryAt = new DateTimeOffset(2026, 12, 11, 8, 15, 0, TimeSpan.Zero);
        var svc = new FakeSnapshotService(cooldownUntil: retryAt);
        var impl = new CostImplementation(svc, new FakeAuthService(isSiteOwner: true));

        var res = await impl.PostAdminCostRefreshAsync();

        var conflict = res.Result as ConflictObjectResult;
        Assert.IsNotNull(conflict);
        var payload = conflict.Value as Api.AzureCostRefreshConflict;
        Assert.IsNotNull(payload);
        Assert.AreEqual(409, payload.Status);
        Assert.AreEqual(retryAt.UtcDateTime, payload.NextRefreshAllowedAtUtc);
    }

    private static T AssertOk<T>(ActionResult<T> actionResult)
    {
        var ok = actionResult.Result as OkObjectResult;
        Assert.IsNotNull(ok);
        Assert.IsInstanceOfType<T>(ok.Value);
        return (T)ok.Value!;
    }

    private sealed class FakeAuthService(bool isSiteOwner) : IEndpointAuthorizationService
    {
        public string? GetCurrentUserName() => "owner@example.com";
        public Task<bool> HasRoleAsync(AccessRole required, string? endpointId = null) =>
            Task.FromResult(isSiteOwner && required == AccessRole.Owner);
        public Task<bool> CanReadPiiAsync() => Task.FromResult(false);
        public Task<CurrentUserAccess> GetCurrentUserAccessAsync() =>
            Task.FromResult(new CurrentUserAccess { SiteRole = isSiteOwner ? AccessRole.Owner : AccessRole.Reader });
    }

    private sealed class FakeSnapshotService(DateTimeOffset? cooldownUntil = null) : IAzureCostSnapshotService
    {
        private static readonly AzureCostSnapshot Sample = new(
            AzureCostStatusKind.Ok,
            Message: null,
            HasData: true,
            Truncated: false,
            Currency: "USD",
            CostType: "ActualCost",
            Scope: new AzureCostScope("11111111-2222-3333-4444-555555555555", "rg-nimbus-prod"),
            FetchedAtUtc: new DateTimeOffset(2026, 12, 11, 8, 0, 0, TimeSpan.Zero),
            ExpiresAtUtc: new DateTimeOffset(2026, 12, 11, 14, 0, 0, TimeSpan.Zero),
            NextRefreshAllowedAtUtc: new DateTimeOffset(2026, 12, 11, 8, 15, 0, TimeSpan.Zero),
            Stale: false,
            StaleReason: null,
            MonthToDate: 144.75m,
            ForecastMonthEnd: 408.20m,
            Last30DaysTotal: 396.20m,
            SettledWindowDays: 28,
            HandledMessagesSettledWindow: 12_480_000,
            CostPerMillionMessages: 29.18m,
            UnitCostUnavailableReason: null,
            DailySeries: [],
            ByService: [],
            ByResource: []);

        public AzureCostFeatureStatus GetStatus() => new(true, true, 6, "rg-nimbus-prod");
        public Task<AzureCostSnapshot> GetSummaryAsync(CancellationToken cancellationToken) => Task.FromResult(Sample);
        public Task<AzureCostRefreshResult> RefreshAsync(CancellationToken cancellationToken) =>
            Task.FromResult(cooldownUntil is { } next
                ? new AzureCostRefreshResult(true, next, null)
                : new AzureCostRefreshResult(false, Sample.NextRefreshAllowedAtUtc, Sample));
    }
}
