#pragma warning disable CA1707, CA2007
using System.Diagnostics;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Options;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using ModelContextProtocol;
using NimBus.MessageStore.States;
using NimBus.WebApp.Mcp.Access;
using NimBus.WebApp.Mcp.Operations;
using NimBus.WebApp.RateLimiting;

namespace NimBus.WebApp.Tests.Mcp;

/// <summary>
/// Direct tests for <see cref="OperatorMutationLimiter"/>: the per-caller cap on MCP tools that
/// change a message.
/// </summary>
[TestClass]
public class OperatorMutationLimiterTests
{
    [TestMethod]
    public void Acquire_never_throws_when_rate_limiting_is_disabled()
    {
        using var limiter = Create(new RateLimitOptions { Enabled = false, McpMutations = new() { PermitLimit = 1, WindowSeconds = 60 } });
        var context = Caller("alice");

        for (var i = 0; i < 10; i++)
            limiter.Acquire(context);
    }

    [TestMethod]
    public void Acquire_allows_exactly_the_permit_limit_then_throws_RateLimited()
    {
        using var limiter = Create(Enabled(permits: 3, windowSeconds: 60));
        var context = Caller("alice");

        for (var i = 0; i < 3; i++)
            limiter.Acquire(context);

        var exception = Assert.ThrowsExactly<McpException>(() => limiter.Acquire(context));
        Assert.StartsWith("[RateLimited]", exception.Message);
        Assert.Contains("At most 3 changes per 60 seconds", exception.Message);
    }

    [TestMethod]
    [DataRow("bob", "client-a", "tenant-a", DisplayName = "Different user")]
    [DataRow("alice", "client-b", "tenant-a", DisplayName = "Different client application")]
    [DataRow("alice", "client-a", "tenant-b", DisplayName = "Different tenant")]
    public void One_caller_exhausting_its_permits_does_not_limit_another(string user, string client, string tenant)
    {
        using var limiter = Create(Enabled(permits: 1, windowSeconds: 60));
        var first = Caller("alice", "client-a", "tenant-a");
        limiter.Acquire(first);
        Assert.ThrowsExactly<McpException>(() => limiter.Acquire(first));

        limiter.Acquire(Caller(user, client, tenant));
    }

    [TestMethod]
    public void A_policy_mutation_limit_overrides_the_configured_limit_and_a_changed_limit_starts_a_new_window()
    {
        var options = Enabled(permits: 5, windowSeconds: 60);
        var policies = new Policies { Current = PolicyWithMutationLimit(2, options) };
        using var limiter = new OperatorMutationLimiter(Options.Create(options), policies);
        var context = Caller("alice");

        limiter.Acquire(context);
        limiter.Acquire(context);
        var exception = Assert.ThrowsExactly<McpException>(() => limiter.Acquire(context));
        Assert.Contains("At most 2 changes", exception.Message);

        // The limit is part of the partition key, so a new limit gets a fresh window.
        policies.Current = PolicyWithMutationLimit(1, options);
        limiter.Acquire(context);
        Assert.ThrowsExactly<McpException>(() => limiter.Acquire(context));
    }

    [TestMethod]
    [Timeout(5000, CooperativeCancellation = true)]
    public void Permits_are_available_again_after_the_window_elapses()
    {
        // Time control: the limiter builds a real FixedWindowRateLimiter with no TimeProvider seam,
        // so this uses the shortest window the options allow (1 s) and polls until the partitioned
        // limiter's replenishment timer refreshes it. That keeps the test under about 1.5 s.
        using var limiter = Create(Enabled(permits: 1, windowSeconds: 1));
        var context = Caller("alice");
        limiter.Acquire(context);
        Assert.ThrowsExactly<McpException>(() => limiter.Acquire(context));

        var stopwatch = Stopwatch.StartNew();
        while (true)
        {
            try
            {
                limiter.Acquire(context);
                break;
            }
            catch (McpException) when (stopwatch.Elapsed < TimeSpan.FromSeconds(2))
            {
                Thread.Sleep(50);
            }
        }

        Assert.IsLessThan(TimeSpan.FromSeconds(2), stopwatch.Elapsed);
    }

    [TestMethod]
    public void Acquire_with_a_null_context_throws_ArgumentNullException()
    {
        using var limiter = Create(Enabled(permits: 1, windowSeconds: 60));

        Assert.ThrowsExactly<ArgumentNullException>(() => limiter.Acquire(null!));
    }

    private static RateLimitOptions Enabled(int permits, int windowSeconds)
        => new() { Enabled = true, McpMutations = new() { PermitLimit = permits, WindowSeconds = windowSeconds } };

    private static OperatorMutationLimiter Create(RateLimitOptions options)
        => new(Options.Create(options), new Policies());

    private static McpAccessPolicy PolicyWithMutationLimit(int limit, RateLimitOptions options)
        => McpAccessPolicy.From(new McpAccessSettings { Limits = new() { MutationsPerWindow = limit } }, options);

    private static DefaultHttpContext Caller(string user, string client = "client-a", string tenant = "tenant-a")
        => new()
        {
            User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("oid", user), new Claim("azp", client), new Claim("tid", tenant)], "Bearer")),
        };

    private sealed class Policies : IMcpAccessPolicyProvider
    {
        public McpAccessPolicy? Current { get; set; }

        public Task<McpAccessPolicy?> GetAsync() => Task.FromResult(Current);

        public void Accept(McpAccessSettings settings) => throw new NotSupportedException();
    }
}
