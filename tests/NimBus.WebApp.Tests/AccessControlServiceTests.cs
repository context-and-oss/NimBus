#pragma warning disable CA1707, CA2007
using System.Collections.Generic;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.Azure.Cosmos;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using System;
using Microsoft.Extensions.Time.Testing;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.Core;
using NimBus.Core.Endpoints;
using NimBus.Core.Events;
using NimBus.MessageStore.Abstractions;
using NimBus.MessageStore.States;
using NimBus.Testing.Conformance;
using NimBus.WebApp.Services;

namespace NimBus.WebApp.Tests;

/// <summary>
/// Role resolution from the storage-backed ACLs unioned with
/// claim-based compat grants. Uses the real snapshot provider over the
/// in-memory store, so cache invalidation is exercised end-to-end.
/// </summary>
[TestClass]
public class AccessControlServiceTests
{
    private const string UserEmail = "user@example.com";
    private const string OtherEmail = "other@example.com";
    private const string UserOid = "11111111-1111-1111-1111-111111111111";

    private InMemoryMessageStore _store = null!;
    private AccessControlSnapshotProvider _snapshotProvider = null!;

    [TestInitialize]
    public void Init()
    {
        _store = new InMemoryMessageStore();
        _snapshotProvider = new AccessControlSnapshotProvider(_store, NullLogger<AccessControlSnapshotProvider>.Instance);
    }

    [TestCleanup]
    public void Cleanup() => _snapshotProvider.Dispose();

    private EndpointAuthorizationService CreateService(
        ClaimsPrincipal principal,
        IAccessControlSnapshotProvider? snapshotProvider = null,
        Dictionary<string, string?>? config = null,
        string[]? roleAssignmentEndpoints = null,
        ILogger<EndpointAuthorizationService>? logger = null)
    {
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { User = principal } };
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(config ?? new Dictionary<string, string?>())
            .Build();
        var platform = new FakePlatform(
            new[] { "Storefront", "Billing", "Warehouse" },
            roleAssignmentEndpoints ?? System.Array.Empty<string>(),
            UserOid);

        return new EndpointAuthorizationService(
            accessor,
            platform,
            logger ?? NullLogger<EndpointAuthorizationService>.Instance,
            configuration,
            snapshotProvider ?? _snapshotProvider);
    }

    private static ClaimsPrincipal Principal(params Claim[] claims)
        => new ClaimsPrincipal(new ClaimsIdentity(claims, authenticationType: "Test"));

    private static ClaimsPrincipal EmailPrincipal(string email = UserEmail, string? oid = null)
    {
        var claims = new List<Claim> { new(ClaimTypes.Email, email) };
        if (oid != null) claims.Add(new Claim("oid", oid));
        return Principal(claims.ToArray());
    }

    private Task SeedSite(
        string[]? readers = null, string[]? contributors = null, string[]? owners = null, string[]? piiReaders = null)
        => _store.SetSiteAccessControl(new AccessControlList
        {
            Readers = (readers ?? System.Array.Empty<string>()).ToList(),
            Contributors = (contributors ?? System.Array.Empty<string>()).ToList(),
            Owners = (owners ?? System.Array.Empty<string>()).ToList(),
            PiiReaders = (piiReaders ?? System.Array.Empty<string>()).ToList(),
        });

    // ───────── Store-granted roles ─────────

    [TestMethod]
    public async Task SiteReader_grants_reader_everywhere_but_not_contributor()
    {
        await SeedSite(readers: new[] { UserEmail });
        var sut = CreateService(EmailPrincipal());

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Reader, "Storefront"));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Contributor, "Storefront"));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Owner));
    }

    [TestMethod]
    public async Task Ladder_higher_role_implies_lower()
    {
        await SeedSite(owners: new[] { UserEmail });
        var sut = CreateService(EmailPrincipal());

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Contributor));
        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner));
    }

    [TestMethod]
    public async Task EndpointGrant_applies_only_to_that_endpoint()
    {
        await _store.SetEndpointAccessControl("Storefront", new AccessControlList
        {
            Contributors = new List<string> { UserEmail },
        });
        var sut = CreateService(EmailPrincipal());

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Contributor, "Storefront"));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Contributor, "Billing"));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
    }

    [TestMethod]
    public async Task EndpointGrant_raises_above_site_role()
    {
        // Deliberate improvement over DIS's site-role short-circuit: a site Reader
        // holding an endpoint Owner grant IS Owner on that endpoint.
        await SeedSite(readers: new[] { UserEmail });
        await _store.SetEndpointAccessControl("Storefront", new AccessControlList
        {
            Owners = new List<string> { UserEmail },
        });
        var sut = CreateService(EmailPrincipal());

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner, "Storefront"));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Owner, "Billing"));
    }

    // ───────── Identity matching ─────────

    [TestMethod]
    public async Task Matching_is_case_insensitive_and_trimmed()
    {
        await SeedSite(owners: new[] { "  USER@Example.COM  " });
        var sut = CreateService(EmailPrincipal("User@example.com"));

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner));
    }

    [TestMethod]
    public async Task ObjectId_entry_matches_oid_claim()
    {
        await SeedSite(owners: new[] { UserOid });
        var sut = CreateService(Principal(new Claim("oid", UserOid)));

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner));
    }

    [TestMethod]
    public async Task Upn_claim_matches_email_entry()
    {
        await SeedSite(contributors: new[] { UserEmail });
        var sut = CreateService(Principal(new Claim(ClaimTypes.Upn, UserEmail.ToUpperInvariant())));

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Contributor));
    }

    [TestMethod]
    public async Task NonEmail_name_claim_does_not_match()
    {
        // A bare display name ("Alvin") must never match an ACL entry — only
        // email-shaped claim values participate in matching.
        await SeedSite(owners: new[] { "Alvin" });
        var sut = CreateService(Principal(new Claim(ClaimTypes.Name, "Alvin")));

        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Owner));
    }

    [TestMethod]
    public async Task Display_name_that_is_someone_elses_email_grants_nothing()
    {
        // The display name ("name") is free text: whoever creates or invites an account picks
        // it. Matching it let an account named after an Owner's email inherit that Owner's grants.
        const string ownerEmail = "owner@example.com";
        await SeedSite(owners: new[] { ownerEmail }, piiReaders: new[] { ownerEmail });
        await _store.SetEndpointAccessControl("Storefront", new AccessControlList
        {
            Contributors = new List<string> { ownerEmail },
        });
        var sut = CreateService(Principal(
            new Claim("name", ownerEmail),
            new Claim("preferred_username", "guest@example.net"),
            new Claim("oid", "22222222-2222-2222-2222-222222222222")));

        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader, "Storefront"));
        Assert.IsFalse(await sut.CanReadPiiAsync());
        var access = await sut.GetCurrentUserAccessAsync();
        Assert.AreEqual(AccessRole.None, access.SiteRole);
        Assert.AreEqual(0, access.EndpointRoles.Count);
    }

    [TestMethod]
    public void ResolveIdentifiers_leaves_the_display_name_out()
    {
        var identifiers = EndpointAuthorizationService.ResolveIdentifiers(Principal(
            new Claim("name", "owner@example.com"),
            new Claim("preferred_username", "Guest@Example.net"),
            new Claim("oid", UserOid)));

        CollectionAssert.AreEquivalent(new[] { "guest@example.net", UserOid }, identifiers.ToList());
    }

    [TestMethod]
    [DataRow(ClaimTypes.Email)]
    [DataRow("email")]
    [DataRow(ClaimTypes.Upn)]
    [DataRow("upn")]
    [DataRow("preferred_username")]
    [DataRow(ClaimTypes.Name)]
    public async Task Sign_in_name_and_email_claims_still_match_an_email_entry(string claimType)
    {
        // ClaimTypes.Name is the Identity user name (the account's email) and Entra's unique_name:
        // the identity system sets it, the user does not.
        await SeedSite(contributors: new[] { UserEmail });
        var sut = CreateService(Principal(new Claim(claimType, UserEmail)));

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Contributor));
    }

    [TestMethod]
    public async Task Identity_user_matches_by_account_email_not_by_the_display_name_it_chose()
    {
        // An Identity sign-in after NimBusClaimsTransformation, for an account whose stored
        // "DisplayName" claim is another person's email.
        await SeedSite(owners: new[] { "owner@example.com" }, readers: new[] { UserEmail });
        var identity = new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "identity-user-1"),
                new Claim(ClaimTypes.Name, UserEmail),
                new Claim(ClaimTypes.Email, UserEmail),
                new Claim("DisplayName", "owner@example.com"),
            },
            Microsoft.AspNetCore.Identity.IdentityConstants.ApplicationScheme);
        var principal = await new NimBus.Extensions.Identity.Services.NimBusClaimsTransformation()
            .TransformAsync(new ClaimsPrincipal(identity));
        Assert.AreEqual("owner@example.com", principal.FindFirst("name")?.Value, "The transformation carries the display name");

        var sut = CreateService(principal);

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Contributor));
    }

    // ───────── Compat union (bootstrap) ─────────

    [TestMethod]
    public async Task AdminMarkerClaim_grants_site_owner_with_empty_store()
    {
        var sut = CreateService(Principal(
            new Claim(ClaimTypes.Email, UserEmail),
            new Claim("groups", "EIP_Management")));

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner));
        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner, "Storefront"));
    }

    [TestMethod]
    public async Task StoreGrant_cannot_reduce_compat_owner()
    {
        await SeedSite(readers: new[] { UserEmail });
        var sut = CreateService(Principal(
            new Claim(ClaimTypes.Email, UserEmail),
            new Claim("groups", "EIP_Management")));

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner));
    }

    [TestMethod]
    public async Task RoleAssignment_oid_grants_endpoint_owner()
    {
        var sut = CreateService(
            EmailPrincipal(oid: UserOid),
            roleAssignmentEndpoints: new[] { "Billing" });

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner, "Billing"));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader, "Storefront"));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Owner));
    }

    [TestMethod]
    public async Task Bypass_config_grants_site_owner()
    {
        var logger = new BypassLogger();
        var sut = CreateService(
            EmailPrincipal(),
            config: new Dictionary<string, string?> { ["BypassEndpointAuthorization"] = "true" }, logger: logger);

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner));
        Assert.IsFalse(logger.Levels.Any(l => l >= LogLevel.Warning));
        Assert.IsTrue(logger.Levels.Contains(LogLevel.Debug));
    }

    // ───────── PiiReader ─────────

    [TestMethod]
    public async Task Owner_does_not_imply_pii_reader()
    {
        await SeedSite(owners: new[] { UserEmail });
        var sut = CreateService(EmailPrincipal());

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Owner));
        Assert.IsFalse(await sut.CanReadPiiAsync());
    }

    [TestMethod]
    public async Task AdminMarker_does_not_imply_pii_reader()
    {
        var sut = CreateService(Principal(
            new Claim(ClaimTypes.Email, UserEmail),
            new Claim("groups", "EIP_Management")));

        Assert.IsFalse(await sut.CanReadPiiAsync());
    }

    [TestMethod]
    public async Task Stored_pii_reader_grant_is_honored()
    {
        await SeedSite(piiReaders: new[] { UserEmail });
        var sut = CreateService(EmailPrincipal());

        Assert.IsTrue(await sut.CanReadPiiAsync());
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
    }

    [TestMethod]
    public async Task Entra_pii_reader_role_claim_is_honored()
    {
        var sut = CreateService(Principal(
            new Claim(ClaimTypes.Email, UserEmail),
            new Claim(ClaimTypes.Role, "PiiReader")));

        Assert.IsTrue(await sut.CanReadPiiAsync());
    }

    // ───────── Cache invalidation + fault behavior ─────────

    [TestMethod]
    public async Task Grant_takes_effect_immediately_after_invalidate()
    {
        var sut = CreateService(EmailPrincipal());
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));

        await SeedSite(readers: new[] { UserEmail });
        _snapshotProvider.Invalidate();

        // A NEW scoped service (new request) sees the grant immediately.
        var next = CreateService(EmailPrincipal());
        Assert.IsTrue(await next.HasRoleAsync(AccessRole.Reader));
    }

    [TestMethod]
    public async Task Fresh_check_honors_a_revocation_the_cached_snapshot_still_grants()
    {
        await SeedSite(contributors: new[] { UserEmail });
        var warm = CreateService(EmailPrincipal());
        Assert.IsTrue(await warm.HasRoleAsync(AccessRole.Contributor, "Storefront"));

        // Revoked directly in the store, as another instance would: this instance's cache
        // still grants it until the TTL, which operator commands must not rely on.
        await SeedSite();
        var cached = CreateService(EmailPrincipal());
        Assert.IsTrue(await cached.HasRoleAsync(AccessRole.Contributor, "Storefront"));

        var fresh = CreateService(EmailPrincipal());
        Assert.IsFalse(await fresh.HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));
    }

    [TestMethod]
    public async Task Fresh_check_fails_closed_on_a_store_fault_but_keeps_compat()
    {
        await SeedSite(contributors: new[] { UserEmail });
        var faultingStore = new FaultableStore(_store);
        using var provider = new AccessControlSnapshotProvider(faultingStore, NullLogger<AccessControlSnapshotProvider>.Instance);
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor, "Storefront"));

        faultingStore.Fail = true;

        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider)
            .HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));
        var admin = Principal(new Claim("groups", EndpointAuthorizationService.AdminMarkerClaimValue));
        Assert.IsTrue(await CreateService(admin, snapshotProvider: provider)
            .HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));
    }

    [TestMethod]
    public async Task Failed_fresh_check_leaves_another_persons_ordinary_access_in_place()
    {
        await SeedSite(contributors: new[] { UserEmail });
        var store = new FaultableStore(_store);
        using var provider = CreateProvider(store, new HookedTimeProvider());
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor));

        store.Fail = true;
        Assert.IsFalse(await CreateService(EmailPrincipal(OtherEmail), snapshotProvider: provider)
            .HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));

        var reads = store.SiteReads;
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor));
        Assert.AreEqual(reads, store.SiteReads, "The ordinary request needs no read of its own.");
    }

    [TestMethod]
    [DataRow(UserEmail, DisplayName = "the person whose role was revoked")]
    [DataRow("norole@example.com", DisplayName = "a person without a role")]
    public async Task Refused_fresh_check_that_read_the_list_publishes_it_for_ordinary_requests(string caller)
    {
        await SeedSite(contributors: new[] { UserEmail, OtherEmail });
        var store = new FaultableStore(_store);
        using var provider = CreateProvider(store, new HookedTimeProvider());
        await provider.GetSnapshotAsync();
        await SeedSite(contributors: new[] { OtherEmail });

        Assert.IsFalse(await CreateService(EmailPrincipal(caller), snapshotProvider: provider)
            .HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));

        var reads = store.SiteReads;
        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor));
        Assert.IsTrue(await CreateService(EmailPrincipal(OtherEmail), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor));
        Assert.AreEqual(reads, store.SiteReads);
    }

    [TestMethod]
    public async Task Fresh_check_neither_uses_nor_changes_what_the_request_resolved_before()
    {
        await SeedSite(contributors: new[] { UserEmail });
        var sut = CreateService(EmailPrincipal());
        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Contributor));

        await SeedSite();

        Assert.IsFalse(await sut.HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));
        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Contributor), "The request keeps the answer it resolved first.");
    }

    [TestMethod]
    public async Task Fresh_check_does_not_fill_what_the_request_resolves_later()
    {
        await SeedSite(contributors: new[] { UserEmail });
        var store = new FaultableStore(_store);
        using var provider = CreateProvider(store, new HookedTimeProvider());
        await provider.GetSnapshotAsync();
        store.Fail = true;
        var sut = CreateService(EmailPrincipal(), snapshotProvider: provider);

        Assert.IsFalse(await sut.HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));
        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Contributor));
    }

    [TestMethod]
    public async Task Fresh_check_keeps_grants_that_do_not_come_from_the_store_when_it_cannot_be_read()
    {
        var store = new FaultableStore(_store) { Fail = true };
        using var provider = CreateProvider(store, new HookedTimeProvider());

        var admin = Principal(new Claim("groups", EndpointAuthorizationService.AdminMarkerClaimValue));
        Assert.IsTrue(await CreateService(admin, snapshotProvider: provider).HasRoleFreshAsync(AccessRole.Owner, "Storefront"));

        var codeOwner = CreateService(
            EmailPrincipal(oid: UserOid), snapshotProvider: provider, roleAssignmentEndpoints: new[] { "Billing" });
        Assert.IsTrue(await codeOwner.HasRoleFreshAsync(AccessRole.Owner, "Billing"));
        Assert.IsFalse(await codeOwner.HasRoleFreshAsync(AccessRole.Reader, "Storefront"));

        var bypass = CreateService(
            EmailPrincipal(), snapshotProvider: provider, config: new Dictionary<string, string?> { ["BypassEndpointAuthorization"] = "true" });
        Assert.IsTrue(await bypass.HasRoleFreshAsync(AccessRole.Owner, "Storefront"));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "waiting for the lock")]
    [DataRow(false, DisplayName = "waiting for the store")]
    public async Task Fresh_check_that_times_out_is_refused_and_leaves_the_shared_list_and_its_lifetime(bool lockHeld)
    {
        await SeedSite(contributors: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();

        if (lockHeld)
        {
            using var block = new BlockedRead(store);
            var holder = Task.Run(() => FreshAsync());
            await block.Started.WaitAsync(Guard);
            var waiting = FreshAsync();
            clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);
            Assert.IsFalse(await waiting.WaitAsync(Guard));
            store.Fail = true;
            block.Release();
            Assert.IsFalse(await holder.WaitAsync(Guard));
        }
        else
        {
            var pause = store.PauseNextSiteRead();
            try
            {
                var check = FreshAsync();
                await pause.Started.WaitAsync(Guard);
                clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);
                Assert.IsFalse(await check.WaitAsync(Guard), "The check is refused while the store still has not answered.");
                store.Fail = true;
            }
            finally
            {
                pause.Release();
            }
        }

        // The list was read at 0 s and it is 10 s now: it is used without a read until 45 s.
        clock.Advance(TimeSpan.FromSeconds(34));
        var reads = store.SiteReads;
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor));
        Assert.AreEqual(reads, store.SiteReads);
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor));
        Assert.AreEqual(reads + 1, store.SiteReads);

        Task<bool> FreshAsync() => CreateService(EmailPrincipal(), snapshotProvider: provider)
            .HasRoleFreshAsync(AccessRole.Contributor, "Storefront");
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Fresh_check_interrupted_by_a_revoke_on_this_instance_is_refused(bool storeFails)
    {
        await SeedSite(contributors: new[] { UserEmail });
        var store = new FaultableStore(_store);
        using var provider = CreateProvider(store, new HookedTimeProvider());
        await provider.GetSnapshotAsync();

        // The revoke lands between the two reads of the check, after the site list was read.
        store.AfterSiteRead = () =>
        {
            store.AfterSiteRead = null;
            _store.SetSiteAccessControl(new AccessControlList()).GetAwaiter().GetResult();
            provider.Invalidate();
            store.Fail = storeFails;
        };

        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider)
            .HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));
        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor));
    }

    [TestMethod]
    [DataRow(false, false, DisplayName = "two checks, both read")]
    [DataRow(false, true, DisplayName = "two checks, the second fails")]
    [DataRow(true, false, DisplayName = "a connection and a check, both read")]
    [DataRow(true, true, DisplayName = "a connection and a check, the check fails")]
    public async Task Overlapping_fresh_check_reads_the_store_itself_and_never_replaces_a_success_with_a_failure(
        bool connectionFirst, bool secondFails)
    {
        await SeedSite(contributors: new[] { OtherEmail });
        var store = new FaultableStore(_store);
        using var provider = CreateProvider(store, new HookedTimeProvider());
        await provider.GetSnapshotAsync();
        await SeedSite(contributors: new[] { UserEmail });
        var before = store.SiteReads;

        var pause = store.PauseNextSiteRead();
        var first = connectionFirst ? ConnectionReadAsync() : FreshAsync();
        await pause.Started.WaitAsync(Guard);
        var second = FreshAsync();
        if (secondFails)
            store.FailAfterReads = 1;
        pause.Release();

        Assert.IsTrue(await first.WaitAsync(Guard));
        Assert.AreEqual(!secondFails, await second.WaitAsync(Guard));
        Assert.AreEqual(before + 2, store.SiteReads);
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Contributor));
        Assert.AreEqual(before + 2, store.SiteReads);

        // What admission of a live-update connection reads.
        async Task<bool> ConnectionReadAsync()
            => (await provider.GetFreshSnapshotAsync()).Site!.Contributors.Contains(UserEmail);

        Task<bool> FreshAsync() => CreateService(EmailPrincipal(), snapshotProvider: provider)
            .HasRoleFreshAsync(AccessRole.Contributor, "Storefront");
    }

    [TestMethod]
    public async Task Each_fresh_check_reads_the_store_and_a_successful_one_starts_the_45_seconds_again()
    {
        await SeedSite(contributors: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(40));

        for (var check = 1; check <= 3; check++)
        {
            Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider)
                .HasRoleFreshAsync(AccessRole.Contributor, "Storefront"));
            Assert.AreEqual(1 + check, store.SiteReads);
        }

        clock.Advance(TimeSpan.FromSeconds(44));
        await provider.GetSnapshotAsync();
        Assert.AreEqual(4, store.SiteReads);
        clock.Advance(TimeSpan.FromSeconds(1));
        await provider.GetSnapshotAsync();
        Assert.AreEqual(5, store.SiteReads);
    }

    [TestMethod]
    public async Task Failed_fresh_read_returns_empty_and_keeps_the_grants_of_new_ordinary_requests()
    {
        await SeedSite(readers: new[] { UserEmail });
        await _store.SetEndpointAccessControl("Storefront", new AccessControlList { Contributors = [UserEmail] });
        var faultingStore = new FaultableStore(_store);
        using var provider = new AccessControlSnapshotProvider(faultingStore, NullLogger<AccessControlSnapshotProvider>.Instance);
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));

        faultingStore.Fail = true;
        var fresh = await provider.GetFreshSnapshotAsync();

        Assert.IsNull(fresh.Site, "The caller of the failed fresh read gets no stored grants.");
        Assert.AreEqual(0, fresh.Endpoints.Count, "The caller of the failed fresh read gets no stored grants.");
        var ordinary = CreateService(EmailPrincipal(), snapshotProvider: provider);
        Assert.IsTrue(await ordinary.HasRoleAsync(AccessRole.Reader), "A new ordinary request keeps the site grant.");
        Assert.IsTrue(await ordinary.HasRoleAsync(AccessRole.Contributor, "Storefront"), "A new ordinary request keeps the endpoint grant.");
    }

    [TestMethod]
    public async Task Failed_fresh_read_without_a_list_read_before_keeps_ordinary_access_closed_until_a_read_succeeds()
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store) { Fail = true };
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);

        Assert.IsNull((await provider.GetFreshSnapshotAsync()).Site);
        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));

        store.Fail = false;
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));
    }

    [TestMethod]
    public async Task Invalidated_list_is_served_by_neither_path_after_a_failed_fresh_read()
    {
        await SeedSite(readers: new[] { UserEmail, OtherEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));

        await SeedSite(readers: new[] { OtherEmail });
        provider.Invalidate();
        store.Fail = true;

        Assert.IsNull((await provider.GetFreshSnapshotAsync()).Site);
        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));

        store.Fail = false;
        clock.Advance(TimeSpan.FromSeconds(5));
        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader), "The revoke holds after recovery.");
        Assert.IsTrue(await CreateService(EmailPrincipal(OtherEmail), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));
    }

    [TestMethod]
    public async Task Failed_fresh_reads_neither_renew_nor_extend_the_list_read_last_in_a_long_outage()
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();
        store.Fail = true;

        // A failed fresh read at 40 s does not restart the 45 s of the list read at 0 s.
        clock.Advance(TimeSpan.FromSeconds(40));
        await provider.GetFreshSnapshotAsync();
        await AssertOrdinaryAsync(expectedReads: 0);
        clock.Advance(TimeSpan.FromSeconds(5));
        await AssertOrdinaryAsync(expectedReads: 1);

        // The fallback is reused for 5 s, and a failed fresh read does not restart those either.
        clock.Advance(TimeSpan.FromSeconds(4));
        await provider.GetFreshSnapshotAsync();
        await AssertOrdinaryAsync(expectedReads: 0);
        clock.Advance(TimeSpan.FromSeconds(1));
        await AssertOrdinaryAsync(expectedReads: 1);

        // There is no limit on how long the list read last is kept.
        clock.Advance(TimeSpan.FromDays(1));
        await provider.GetFreshSnapshotAsync();
        await AssertOrdinaryAsync(expectedReads: 1);

        async Task AssertOrdinaryAsync(int expectedReads)
        {
            var before = store.SiteReads;
            Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));
            Assert.AreEqual(expectedReads, store.SiteReads - before);
        }
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task Successful_fresh_read_that_sees_a_revoke_replaces_the_shared_list(bool nothingLeft)
    {
        await SeedSite(readers: new[] { UserEmail, OtherEmail });
        var store = new FaultableStore(_store);
        using var provider = CreateProvider(store, new HookedTimeProvider());
        await provider.GetSnapshotAsync();

        // Another instance revokes, so nothing invalidates the list of this one.
        await SeedSite(readers: nothingLeft ? null : new[] { OtherEmail });
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));

        await provider.GetFreshSnapshotAsync();
        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));

        store.Fail = true;
        await provider.GetFreshSnapshotAsync();
        Assert.IsFalse(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));
        Assert.AreEqual(!nothingLeft, await CreateService(EmailPrincipal(OtherEmail), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));
    }

    [TestMethod]
    [DataRow(true, DisplayName = "fresh read first")]
    [DataRow(false, DisplayName = "ordinary refresh first")]
    public async Task Fresh_read_that_fails_after_another_read_succeeded_leaves_that_result(bool freshFirst)
    {
        await SeedSite(readers: new[] { OtherEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(46));
        await SeedSite(readers: new[] { UserEmail });

        var pause = store.PauseNextSiteRead();
        var first = freshFirst ? provider.GetFreshSnapshotAsync() : provider.GetSnapshotAsync();
        await pause.Started.WaitAsync(Guard);
        var second = provider.GetFreshSnapshotAsync();
        store.FailAfterReads = 1;
        pause.Release();

        CollectionAssert.Contains((await first.WaitAsync(Guard)).Site!.Readers, UserEmail);
        Assert.IsNull((await second.WaitAsync(Guard)).Site);
        var reads = store.SiteReads;
        Assert.IsTrue(await CreateService(EmailPrincipal(), snapshotProvider: provider).HasRoleAsync(AccessRole.Reader));
        Assert.AreEqual(reads, store.SiteReads, "The list of the successful read is still the shared one.");
    }

    [TestMethod]
    [DataRow(true, false, DisplayName = "fresh read fails")]
    [DataRow(false, false, DisplayName = "ordinary read fails")]
    [DataRow(true, true, DisplayName = "fresh read times out")]
    [DataRow(false, true, DisplayName = "ordinary read times out")]
    public async Task Invalidation_while_a_read_is_paused_keeps_the_old_list_out(bool fresh, bool timeOut)
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(46));

        var pause = store.PauseNextSiteRead();
        var read = fresh ? provider.GetFreshSnapshotAsync() : provider.GetSnapshotAsync();
        await pause.Started.WaitAsync(Guard);
        store.Fail = true;
        provider.Invalidate();
        if (timeOut)
            clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);
        else
            pause.Release();

        Assert.IsNull((await read.WaitAsync(Guard)).Site);
        Assert.IsNull((await provider.GetSnapshotAsync()).Site);
        pause.Release();
    }

    [TestMethod]
    public async Task Invalidation_while_an_ordinary_request_waits_for_the_lock_keeps_the_old_list_out()
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(46));

        var pause = store.PauseNextSiteRead();
        var holder = provider.GetFreshSnapshotAsync();
        await pause.Started.WaitAsync(Guard);
        var waiting = provider.GetSnapshotAsync();
        provider.Invalidate();
        store.Fail = true;
        clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);

        Assert.IsNull((await waiting.WaitAsync(Guard)).Site);
        Assert.IsNull((await holder.WaitAsync(Guard)).Site);
        pause.Release();
    }

    [TestMethod]
    public async Task List_kept_after_a_lock_timeout_is_reused_for_5_seconds_whatever_a_fresh_read_does()
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(46));

        using var block = new BlockedRead(store);
        var holder = Task.Run(() => provider.GetFreshSnapshotAsync());
        await block.Started.WaitAsync(Guard);
        var waiting = provider.GetSnapshotAsync();
        clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);
        CollectionAssert.Contains((await waiting.WaitAsync(Guard)).Site!.Readers, UserEmail);

        var next = provider.GetSnapshotAsync();
        Assert.IsTrue(next.IsCompletedSuccessfully, "The next request does not wait for the lock again.");
        CollectionAssert.Contains((await next).Site!.Readers, UserEmail);

        // The fresh read that held the lock fails after 4 s, and one more fails right after it.
        clock.Advance(TimeSpan.FromSeconds(4));
        store.Fail = true;
        block.Release();
        Assert.IsNull((await holder.WaitAsync(Guard)).Site);
        Assert.IsNull((await provider.GetFreshSnapshotAsync()).Site);

        var reads = store.SiteReads;
        CollectionAssert.Contains((await provider.GetSnapshotAsync()).Site!.Readers, UserEmail);
        Assert.AreEqual(reads, store.SiteReads, "The 5 s are not shortened.");
        clock.Advance(TimeSpan.FromSeconds(1));
        CollectionAssert.Contains((await provider.GetSnapshotAsync()).Site!.Readers, UserEmail);
        Assert.AreEqual(reads + 1, store.SiteReads, "The 5 s are not renewed.");
    }

    [TestMethod]
    public async Task List_kept_after_a_lock_timeout_does_not_replace_a_list_published_meanwhile()
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        var logger = new CapturingLogger();
        using var provider = CreateProvider(store, clock, logger);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(46));
        await SeedSite(readers: new[] { OtherEmail });

        using var block = new BlockedRead(store);
        var holder = Task.Run(() => provider.GetFreshSnapshotAsync());
        await block.Started.WaitAsync(Guard);
        var waiting = provider.GetSnapshotAsync();

        // The timed-out request has picked up the old list when the fresh read publishes the new one.
        logger.OnLog = () => clock.OnNextRead(() =>
        {
            block.Release();
            Assert.IsTrue(holder.Wait(Guard));
        });
        clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);

        CollectionAssert.AreEqual(new[] { OtherEmail }, (await waiting.WaitAsync(Guard)).Site!.Readers);
        clock.Advance(TimeSpan.FromSeconds(44));
        var reads = store.SiteReads;
        CollectionAssert.AreEqual(new[] { OtherEmail }, (await provider.GetSnapshotAsync()).Site!.Readers);
        Assert.AreEqual(reads, store.SiteReads, "The published list keeps its own 45 s.");
    }

    [TestMethod]
    public async Task List_kept_after_a_lock_timeout_does_not_survive_an_invalidation()
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(46));

        using var block = new BlockedRead(store);
        var holder = Task.Run(() => provider.GetFreshSnapshotAsync());
        await block.Started.WaitAsync(Guard);
        var waiting = provider.GetSnapshotAsync();
        clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);
        CollectionAssert.Contains((await waiting.WaitAsync(Guard)).Site!.Readers, UserEmail);

        provider.Invalidate();
        store.Fail = true;
        block.Release();
        await holder.WaitAsync(Guard);
        Assert.IsNull((await provider.GetSnapshotAsync()).Site);
    }

    [TestMethod]
    public async Task Invalidation_while_the_ordinary_fallback_is_stored_keeps_the_old_list_out()
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        using var provider = CreateProvider(store, clock);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(46));

        // After the failed read, the provider reads the clock once more: to store its fallback.
        store.Fail = true;
        store.OnSiteRead = () => clock.OnNextRead(provider.Invalidate);

        Assert.IsNull((await provider.GetSnapshotAsync()).Site);
    }

    [TestMethod]
    public async Task Invalidation_when_the_deadline_passes_before_an_ordinary_read_starts_keeps_the_old_list_out()
    {
        await SeedSite(readers: new[] { UserEmail });
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        var logger = new CapturingLogger();
        using var provider = CreateProvider(store, clock, logger);
        await provider.GetSnapshotAsync();
        clock.Advance(TimeSpan.FromSeconds(46));

        // The clock is read before the lock is taken and again behind it, where the deadline passes.
        // The warning that follows is the last thing before the fallback is picked.
        clock.OnNextRead(() => clock.OnNextRead(() => clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout)));
        logger.OnLog = provider.Invalidate;
        var reads = store.SiteReads;

        Assert.IsNull((await provider.GetSnapshotAsync()).Site);
        Assert.IsNull((await provider.GetSnapshotAsync()).Site);
        Assert.AreEqual(reads, store.SiteReads, "No read starts after the deadline, and the empty list is kept for 5 s.");
        Assert.AreEqual(1, logger.Entries.Count);
    }

    [TestMethod]
    [DataRow(true, "fresh")]
    [DataRow(false, "ordinary")]
    public async Task Failed_read_warns_with_the_path_the_types_and_the_store_code_only(bool fresh, string path)
    {
        var store = new FaultableStore(_store)
        {
            Fail = true,
            Error = new InvalidOperationException(
                $"outer {UserEmail}",
                new CosmosException($"inner {UserEmail}", System.Net.HttpStatusCode.ServiceUnavailable, 0, "activity", 0)),
        };
        var logger = new CapturingLogger();
        using var provider = CreateProvider(store, new HookedTimeProvider(), logger);

        await (fresh ? provider.GetFreshSnapshotAsync() : provider.GetSnapshotAsync());

        var entry = logger.TakeSingle();
        Assert.AreEqual(LogLevel.Warning, entry.Level);
        Assert.IsNull(entry.Exception);
        StringAssert.Contains(
            entry.Message,
            $"({path} read, store error, InvalidOperationException from CosmosException, error code 503)",
            StringComparison.Ordinal);
        Assert.IsFalse(entry.Message.Contains(UserEmail, StringComparison.OrdinalIgnoreCase), entry.Message);
        StringAssert.EndsWith(
            entry.Message,
            FailureEffect,
            StringComparison.Ordinal);
    }

    [TestMethod]
    [DataRow(true, "fresh")]
    [DataRow(false, "ordinary")]
    public async Task Read_that_gets_no_answer_warns_with_the_path_and_timeout(bool fresh, string path)
    {
        var store = new FaultableStore(_store);
        var clock = new HookedTimeProvider();
        var logger = new CapturingLogger();
        using var provider = CreateProvider(store, clock, logger);

        // The store does not answer within the read's deadline.
        var pause = store.PauseNextSiteRead();
        var read = ReadAsync();
        await pause.Started.WaitAsync(Guard);
        clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);
        await read.WaitAsync(Guard);
        pause.Release();
        AssertSingleWarning($"({path} read, timeout, TaskCanceledException, ");

        // The list is invalidated during a read that ends with the deadline, so no further read starts.
        clock.Advance(TimeSpan.FromSeconds(5));
        store.OnSiteRead = () =>
        {
            provider.Invalidate();
            clock.Advance(AccessControlSnapshotProvider.DefaultFreshReadTimeout);
        };
        await ReadAsync().WaitAsync(Guard);
        AssertSingleWarning($"({path} read, timeout after 00:00:10)");

        Task<AccessControlSnapshot> ReadAsync() => fresh ? provider.GetFreshSnapshotAsync() : provider.GetSnapshotAsync();

        void AssertSingleWarning(string expected)
        {
            var entry = logger.TakeSingle();
            Assert.AreEqual(LogLevel.Warning, entry.Level);
            Assert.IsNull(entry.Exception);
            StringAssert.Contains(entry.Message, expected, StringComparison.Ordinal);
            StringAssert.EndsWith(
                entry.Message,
                FailureEffect,
                StringComparison.Ordinal);
        }
    }

    [TestMethod]
    public async Task Invalidate_during_in_flight_refresh_does_not_cache_stale_snapshot()
    {
        var store = new PausableAccessControlStore(new AccessControlList
        {
            Readers = new List<string> { UserEmail },
        });
        using var provider = new AccessControlSnapshotProvider(
            store,
            NullLogger<AccessControlSnapshotProvider>.Instance);

        var refresh = provider.GetSnapshotAsync();
        await store.FirstRefreshPaused;

        store.RevokeSiteReaders();
        provider.Invalidate();
        store.ResumeFirstRefresh();

        var refreshedSnapshot = await refresh;
        var snapshot = await provider.GetSnapshotAsync();

        Assert.AreEqual(
            2,
            store.SiteReadCount,
            "The snapshot invalidated during refresh must be reloaded instead of receiving the success TTL.");
        Assert.IsFalse(
            refreshedSnapshot.Site?.Readers.Contains(UserEmail) ?? false,
            "The in-flight caller must not receive the revoked grant.");
        Assert.IsFalse(snapshot.Site?.Readers.Contains(UserEmail) ?? false);
    }

    [TestMethod]
    public async Task Store_fault_after_invalidate_fails_closed_and_keeps_compat()
    {
        await SeedSite(readers: new[] { UserEmail });
        var faultingStore = new FaultableStore(_store);
        using var provider = new AccessControlSnapshotProvider(faultingStore, NullLogger<AccessControlSnapshotProvider>.Instance);

        var warm = CreateService(EmailPrincipal(), snapshotProvider: provider);
        Assert.IsTrue(await warm.HasRoleAsync(AccessRole.Reader));

        faultingStore.Fail = true;
        provider.Invalidate();

        // Explicit invalidation means a mutation may have revoked this grant;
        // a failed reload must not promote the old snapshot to the new generation.
        var invalidated = CreateService(EmailPrincipal(), snapshotProvider: provider);
        Assert.IsFalse(await invalidated.HasRoleAsync(AccessRole.Reader));

        // A fresh provider with a faulting store has no last-known-good: store
        // roles fail closed, but the compat marker claim still grants Owner.
        using var coldProvider = new AccessControlSnapshotProvider(faultingStore, NullLogger<AccessControlSnapshotProvider>.Instance);
        var denied = CreateService(EmailPrincipal(), snapshotProvider: coldProvider);
        Assert.IsFalse(await denied.HasRoleAsync(AccessRole.Reader));

        var compatAdmin = CreateService(
            Principal(new Claim(ClaimTypes.Email, UserEmail), new Claim("groups", "EIP_Management")),
            snapshotProvider: coldProvider);
        Assert.IsTrue(await compatAdmin.HasRoleAsync(AccessRole.Owner));
    }

    [TestMethod]
    public async Task Unauthenticated_principal_has_no_access()
    {
        await SeedSite(owners: new[] { UserEmail });
        var sut = CreateService(new ClaimsPrincipal(new ClaimsIdentity()));

        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsFalse(await sut.CanReadPiiAsync());
    }

    [TestMethod]
    public async Task Unauthenticated_principal_with_admin_marker_has_no_access()
    {
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim("groups", EndpointAuthorizationService.AdminMarkerClaimValue) }));
        var sut = CreateService(principal);

        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsFalse(await sut.CanReadPiiAsync());
    }

    [TestMethod]
    public async Task Unauthenticated_principal_with_matching_acl_email_has_no_access()
    {
        await SeedSite(owners: new[] { UserEmail }, piiReaders: new[] { UserEmail });
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.Email, UserEmail) }));
        var sut = CreateService(principal);

        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsFalse(await sut.CanReadPiiAsync());
    }

    // ───────── Test doubles ─────────

    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(10);

    private const string FailureEffect = "; unless a retry succeeds, a fresh read gives its caller no stored roles "
        + "and leaves the cached list as it is, and an ordinary read keeps the list read last, or gives no stored roles "
        + "if there is none or access was changed on this instance since";

    private static AccessControlSnapshotProvider CreateProvider(
        IAccessControlStore store, TimeProvider clock, ILogger<AccessControlSnapshotProvider>? logger = null)
        => new(
            store,
            logger ?? NullLogger<AccessControlSnapshotProvider>.Instance,
            AccessControlSnapshotProvider.DefaultFreshReadTimeout,
            clock);

    /// <summary>A manual clock that can run one action when it is read next.</summary>
    private sealed class HookedTimeProvider : FakeTimeProvider
    {
        private Action? _onNextRead;

        public void OnNextRead(Action action) => _onNextRead = action;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref _onNextRead, null)?.Invoke();
            return base.GetUtcNow();
        }
    }

    private sealed class CapturingLogger : ILogger<AccessControlSnapshotProvider>
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<(LogLevel Level, string Message, Exception? Exception)> _entries = new();

        public IReadOnlyCollection<(LogLevel Level, string Message, Exception? Exception)> Entries => _entries;

        public (LogLevel Level, string Message, Exception? Exception) TakeSingle()
        {
            var entry = _entries.Single();
            _entries.Clear();
            return entry;
        }

        public Action? OnLog { get; set; }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            _entries.Enqueue((logLevel, formatter(state, exception), exception));
            OnLog?.Invoke();
        }
    }

    /// <summary>
    /// Holds the next site read inside the store call, so that the reader keeps the lock past its own deadline.
    /// </summary>
    private sealed class BlockedRead : IDisposable
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim _released = new();
        private volatile bool _guardRanOut;

        public BlockedRead(FaultableStore store) => store.OnSiteRead = () =>
        {
            store.OnSiteRead = null;
            _started.TrySetResult();
            if (!_released.Wait(Guard))
            {
                _guardRanOut = true;
                throw new TimeoutException("The blocked read was not released in time.");
            }
        };

        public Task Started => _started.Task;

        // The provider handles the exception above like any failed read, so the test has to fail here.
        public void Release()
        {
            Assert.IsFalse(_guardRanOut, "The blocked read went on before it was released.");
            _released.Set();
        }

        public void Dispose() => _released.Dispose();
    }

    private sealed class ReadPause
    {
        private readonly TaskCompletionSource _started = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task Started => _started.Task;

        public void Release() => _released.TrySetResult();

        public Task WaitAsync()
        {
            _started.TrySetResult();
            return _released.Task;
        }
    }

    private sealed class PausableAccessControlStore : IAccessControlStore
    {
        private readonly TaskCompletionSource<bool> _firstRefreshPaused =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource<bool> _resumeFirstRefresh =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        private AccessControlList _site;
        private int _endpointReadCount;
        private int _siteReadCount;

        public PausableAccessControlStore(AccessControlList site) => _site = site;

        public Task FirstRefreshPaused => _firstRefreshPaused.Task;

        public int SiteReadCount => Volatile.Read(ref _siteReadCount);

        public Task<AccessControlList?> GetSiteAccessControl()
        {
            Interlocked.Increment(ref _siteReadCount);
            return Task.FromResult<AccessControlList?>(Volatile.Read(ref _site));
        }

        public Task SetSiteAccessControl(AccessControlList accessControl)
        {
            Volatile.Write(ref _site, accessControl);
            return Task.CompletedTask;
        }

        public Task<AccessControlList?> GetEndpointAccessControl(string endpointId)
            => Task.FromResult<AccessControlList?>(null);

        public async Task<IReadOnlyList<AccessControlList>> GetEndpointAccessControls()
        {
            if (Interlocked.Increment(ref _endpointReadCount) == 1)
            {
                _firstRefreshPaused.TrySetResult(true);
                await _resumeFirstRefresh.Task;
            }

            return System.Array.Empty<AccessControlList>();
        }

        public Task SetEndpointAccessControl(string endpointId, AccessControlList accessControl)
            => Task.CompletedTask;

        public void RevokeSiteReaders() => Volatile.Write(ref _site, new AccessControlList());

        public void ResumeFirstRefresh() => _resumeFirstRefresh.TrySetResult(true);
    }

    private sealed class FaultableStore : IAccessControlStore
    {
        private readonly IAccessControlStore _inner;
        public FaultableStore(IAccessControlStore inner) => _inner = inner;

        private ReadPause? _pause;
        private int _siteReads;

        public bool Fail { get; set; }

        public Exception Error { get; set; } = new System.InvalidOperationException("store down");

        /// <summary>Lets this many more site reads succeed, then fails every later one.</summary>
        public int? FailAfterReads { get; set; }

        public Action? OnSiteRead { get; set; }

        /// <summary>Runs when a site read has its answer, before the endpoint lists are read.</summary>
        public Action? AfterSiteRead { get; set; }

        public int SiteReads => Volatile.Read(ref _siteReads);

        public ReadPause PauseNextSiteRead() => _pause = new ReadPause();

        public async Task<AccessControlList?> GetSiteAccessControl()
        {
            Interlocked.Increment(ref _siteReads);
            OnSiteRead?.Invoke();
            if (Interlocked.Exchange(ref _pause, null) is { } pause)
                await pause.WaitAsync();
            if (Fail || FailAfterReads-- <= 0)
                throw Error;
            var site = await _inner.GetSiteAccessControl();
            AfterSiteRead?.Invoke();
            return site;
        }

        public Task SetSiteAccessControl(AccessControlList accessControl) => _inner.SetSiteAccessControl(accessControl);

        public Task<AccessControlList?> GetEndpointAccessControl(string endpointId)
            => Fail ? throw new System.InvalidOperationException("store down") : _inner.GetEndpointAccessControl(endpointId);

        public Task<IReadOnlyList<AccessControlList>> GetEndpointAccessControls()
            => Fail ? throw Error : _inner.GetEndpointAccessControls();

        public Task SetEndpointAccessControl(string endpointId, AccessControlList accessControl)
            => _inner.SetEndpointAccessControl(endpointId, accessControl);
    }

    private sealed class BypassLogger : ILogger<EndpointAuthorizationService>
    {
        public List<LogLevel> Levels { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => Levels.Add(logLevel);
    }

    private sealed class FakePlatform : IPlatform
    {
        private readonly List<IEndpoint> _endpoints;

        public FakePlatform(IEnumerable<string> endpointIds, string[] roleAssignmentEndpoints, string principalId)
        {
            _endpoints = endpointIds
                .Select(id => (IEndpoint)new FakeEndpoint(
                    id,
                    roleAssignmentEndpoints.Contains(id) ? principalId : null))
                .ToList();
        }

        public IEnumerable<IEndpoint> Endpoints => _endpoints;

        public IEnumerable<IEventType> EventTypes => Enumerable.Empty<IEventType>();

        public IEnumerable<IEndpoint> GetConsumers(IEventType eventType) => Enumerable.Empty<IEndpoint>();

        public IEnumerable<IEndpoint> GetProducers(IEventType eventType) => Enumerable.Empty<IEndpoint>();
    }

    private sealed class FakeEndpoint : IEndpoint
    {
        private readonly string? _assignedPrincipalId;

        public FakeEndpoint(string id, string? assignedPrincipalId)
        {
            Id = id;
            _assignedPrincipalId = assignedPrincipalId;
        }

        public string Id { get; }
        public string Name => Id;
        public string Description => string.Empty;
        public string Namespace => string.Empty;
        public string SecurityGroupName => string.Empty;
        public ISystem System => null!;
        public IEnumerable<IEventType> EventTypesProduced => Enumerable.Empty<IEventType>();
        public IEnumerable<IEventType> EventTypesConsumed => Enumerable.Empty<IEventType>();
        public IEnumerable<IRoleAssignment> RoleAssignments => _assignedPrincipalId == null
            ? Enumerable.Empty<IRoleAssignment>()
            : new IRoleAssignment[] { new FakeRoleAssignment(_assignedPrincipalId) };
    }

    // ---- Access Control keyed by an MCP key's agent identity ----------------------

    private static ClaimsPrincipal McpKey(string agentId) => new(new ClaimsIdentity(
        new[]
        {
            new Claim(ClaimTypes.NameIdentifier, "agent:" + agentId),
            new Claim(ClaimTypes.Name, "agent:" + agentId),
            new Claim(NimBus.WebApp.Services.AgentApiKeys.AgentApiKeyDefaults.AgentIdClaim, agentId),
            new Claim(NimBus.WebApp.Services.AgentApiKeys.AgentApiKeyDefaults.KeyIdClaim, "abcdefghijkl"),
        },
        NimBus.WebApp.Services.AgentApiKeys.McpAgentKeyDefaults.SchemeName));

    [TestMethod]
    public async Task An_mcp_key_gets_the_grants_of_its_agent_case_insensitively()
    {
        await SeedSite(readers: new[] { "agent:SRE-Agent" });
        await _store.SetEndpointAccessControl("Storefront", new AccessControlList { Contributors = new List<string> { "agent:sre-agent" } });

        var sut = CreateService(McpKey("sre-agent"));

        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsTrue(await sut.HasRoleAsync(AccessRole.Contributor, "Storefront"));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Contributor, "Billing"));
    }

    [TestMethod]
    public async Task An_mcp_key_is_never_owner_or_pii_reader()
    {
        // The API refuses such entries; even if one were stored, a key would not get it.
        await SeedSite(owners: new[] { "agent:sre-agent" }, piiReaders: new[] { "agent:sre-agent" });

        var sut = CreateService(McpKey("sre-agent"), config: new Dictionary<string, string?>
        {
            ["Authorization:GrantPiiReaderInDevelopment"] = "true",
        });

        var access = await sut.GetCurrentUserAccessAsync();
        Assert.AreEqual(AccessRole.None, access.SiteRole);
        Assert.IsFalse(access.IsPiiReader);
        Assert.IsFalse(await sut.CanReadPiiAsync());
    }

    [TestMethod]
    public async Task An_mcp_key_does_not_match_code_defined_role_assignments_or_the_admin_marker()
    {
        var principal = McpKey("sre-agent");
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("groups", EndpointAuthorizationService.AdminMarkerClaimValue));
        ((ClaimsIdentity)principal.Identity!).AddClaim(new Claim("oid", UserOid));

        var sut = CreateService(principal, roleAssignmentEndpoints: new[] { "Storefront" });

        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader, "Storefront"));
    }

    [TestMethod]
    public async Task An_entra_identity_named_like_an_agent_matches_no_agent_grant()
    {
        await SeedSite(contributors: new[] { "agent:sre-agent" });
        var lookalike = Principal(
            new Claim("name", "agent:sre-agent"),
            new Claim(ClaimTypes.Name, "agent:sre-agent"),
            new Claim(NimBus.WebApp.Services.AgentApiKeys.AgentApiKeyDefaults.AgentIdClaim, "sre-agent"));

        var sut = CreateService(lookalike);

        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
    }

    [TestMethod]
    public async Task An_agent_api_key_matches_no_entry()
    {
        await SeedSite(contributors: new[] { "agent:enrichment-agent" });
        var agentApiKeyCaller = new ClaimsPrincipal(new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, "agent:enrichment-agent"),
                new Claim(NimBus.WebApp.Services.AgentApiKeys.AgentApiKeyDefaults.AgentIdClaim, "enrichment-agent"),
            },
            NimBus.WebApp.Services.AgentApiKeys.AgentApiKeyDefaults.SchemeName));

        var sut = CreateService(agentApiKeyCaller);

        Assert.IsFalse(await sut.HasRoleAsync(AccessRole.Reader));
    }

    private sealed class FakeRoleAssignment : IRoleAssignment
    {
        public FakeRoleAssignment(string principalId) => PrincipalId = principalId;

        public string PrincipalId { get; }
        public string Environment => "dev";
    }
}
