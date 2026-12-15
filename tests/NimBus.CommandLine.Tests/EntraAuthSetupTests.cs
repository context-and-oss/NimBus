#pragma warning disable CA1707, CA2007

using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.CommandLine.Tests;

[DoNotParallelize]
[TestClass]
public class EntraAuthSetupTests
{
    [TestMethod]
    public async Task ConfigureAsync_creates_single_tenant_app_secretless_managed_identity_fic_and_settings()
    {
        const string tenantId = "11111111-2222-3333-4444-555555555555";
        const string webAppPrincipalId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        const string callerOid = "99999999-8888-7777-6666-555555555555";
        const string appId = "12345678-1234-1234-1234-1234567890ab";
        const string appObjectId = "fedcba98-7654-3210-fedc-ba9876543210";

        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["webapp", "config", "appsettings", "list", ..] => "[]",
                ["account", "show", ..] => $$$"""{"tenantId":"{{{tenantId}}}","tenantDefaultDomain":"contoso.onmicrosoft.com","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["webapp", "identity", "show", ..] => webAppPrincipalId,
                ["ad", "signed-in-user", "show", ..] => callerOid,
                ["ad", "app", "list", ..] => "[]",
                ["ad", "app", "create", ..] => $$"""{"appId":"{{appId}}","id":"{{appObjectId}}"}""",
                ["ad", "sp", "create", ..] => "{}",
                ["ad", "app", "federated-credential", "list", ..] => "[]",
                _ => null,
            },
        };

        var service = new EntraAuthSetupService(az);
        var result = await service.ConfigureAsync(
            new EntraAuthSetupOptions("nimbus", "dev", "rg-nimbus-dev"),
            CancellationToken.None);

        Assert.IsFalse(result.Skipped);
        Assert.IsTrue(result.FederatedCredentialCreated);
        Assert.AreEqual("webapp-nimbus-dev-management", result.WebAppName);
        Assert.AreEqual(appId, result.ClientId);
        Assert.AreEqual(tenantId, result.TenantId);
        Assert.AreEqual("contoso.onmicrosoft.com", result.Domain);
        Assert.AreEqual("https://webapp-nimbus-dev-management.azurewebsites.net/.auth/login/aad/callback", result.RedirectUri);
        Assert.AreSequenceEqual(new[] { callerOid }, result.AdminUserObjectIds.ToArray());

        var ficCommand = az.Commands.Single(c => c.Count >= 4 && c[0] == "ad" && c[1] == "app" && c[2] == "federated-credential" && c[3] == "create");
        var parametersIndex = Array.IndexOf(ficCommand.ToArray(), "--parameters");
        using var ficDoc = JsonDocument.Parse(ficCommand[parametersIndex + 1]);
        Assert.AreEqual(EntraAuthSetupService.FederatedCredentialName, ficDoc.RootElement.GetProperty("name").GetString());
        Assert.AreEqual($"https://login.microsoftonline.com/{tenantId}/v2.0", ficDoc.RootElement.GetProperty("issuer").GetString());
        Assert.AreEqual(webAppPrincipalId, ficDoc.RootElement.GetProperty("subject").GetString());
        Assert.AreEqual(EntraAuthSetupService.TokenExchangeAudience, ficDoc.RootElement.GetProperty("audiences")[0].GetString());

        var appSettingsCommand = az.Commands.Single(c => c.Count >= 4 && c[0] == "webapp" && c[1] == "config" && c[2] == "appsettings" && c[3] == "set");
        CollectionAssert.Contains(appSettingsCommand.ToArray(), $"AzureAd__ClientId={appId}");
        CollectionAssert.Contains(appSettingsCommand.ToArray(), $"AzureAd__TenantId={tenantId}");
        CollectionAssert.Contains(appSettingsCommand.ToArray(), "AzureAd__Domain=contoso.onmicrosoft.com");
        CollectionAssert.Contains(appSettingsCommand.ToArray(), "AzureAd__CallbackPath=/.auth/login/aad/callback");
        CollectionAssert.Contains(appSettingsCommand.ToArray(), "AzureAd__ClientCredentials__0__SourceType=SignedAssertionFromManagedIdentity");
        CollectionAssert.Contains(appSettingsCommand.ToArray(), $"Authorization__AdminUserObjectIds={callerOid}");
        Assert.IsFalse(appSettingsCommand.Any(a => a.StartsWith("AzureAd__ClientSecret=", StringComparison.OrdinalIgnoreCase)),
            "Secretless Entra setup must never write a client secret.");
    }

    [TestMethod]
    public async Task ConfigureAsync_skips_when_already_configured_and_force_is_false()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["webapp", "config", "appsettings", "list", ..] => """
                    [
                      {"name":"AzureAd__ClientId","value":"existing-client-id"},
                      {"name":"AzureAd__TenantId","value":"existing-tenant-id"},
                      {"name":"AzureAd__Domain","value":"contoso.onmicrosoft.com"},
                      {"name":"Authorization__AdminUserObjectIds","value":"oid-1"}
                    ]
                    """,
                _ => null,
            },
        };

        var service = new EntraAuthSetupService(az);
        var result = await service.ConfigureAsync(
            new EntraAuthSetupOptions("nimbus", "dev", "rg-nimbus-dev", Force: false),
            CancellationToken.None);

        Assert.IsTrue(result.Skipped);
        Assert.IsFalse(result.FederatedCredentialCreated);
        Assert.AreEqual("existing-client-id", result.ClientId);
        Assert.IsFalse(az.Commands.Any(c => c.Count >= 3 && c[0] == "ad" && c[1] == "app" && c[2] == "create"));
    }

    [TestMethod]
    public async Task ConfigureAsync_respects_explicit_admin_groups_and_force_recreation()
    {
        const string tenantId = "11111111-2222-3333-4444-555555555555";
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["webapp", "config", "appsettings", "list", ..] => """[{"name":"AzureAd__ClientId","value":"old-id"}]""",
                ["account", "show", ..] => $$$"""{"tenantId":"{{{tenantId}}}","user":{"name":"sp@contoso.com","type":"servicePrincipal"}}""",
                ["rest", ..] => """{"value":[{"id":"contoso.com","isDefault":true}]}""",
                ["webapp", "identity", "show", ..] => "msi-principal-id",
                ["ad", "app", "create", ..] => """{"appId":"new-app-id","id":"new-obj-id"}""",
                ["ad", "app", "federated-credential", "list", ..] => "[]",
                _ => null,
            },
        };

        var service = new EntraAuthSetupService(az);
        var result = await service.ConfigureAsync(
            new EntraAuthSetupOptions(
                "nimbus",
                "prod",
                "rg-nimbus-prod",
                AdminGroupObjectIds: ["group-oid-1,group-oid-2"],
                Force: true),
            CancellationToken.None);

        Assert.IsFalse(result.Skipped);
        Assert.AreEqual("new-app-id", result.ClientId);
        Assert.AreEqual("contoso.com", result.Domain);
        Assert.AreSequenceEqual(new[] { "group-oid-1", "group-oid-2" }, result.AdminGroupObjectIds.ToArray());

        var setCmd = az.Commands.Single(c => c.Count >= 4 && c[0] == "webapp" && c[1] == "config" && c[2] == "appsettings" && c[3] == "set");
        CollectionAssert.Contains(setCmd.ToArray(), "Authorization__AdminGroupObjectIds=group-oid-1,group-oid-2");
    }

    [TestMethod]
    [DataRow(null, nameof(SetupAuthMode.None))]
    [DataRow("", nameof(SetupAuthMode.None))]
    [DataRow("none", nameof(SetupAuthMode.None))]
    [DataRow("entra-auto", nameof(SetupAuthMode.EntraAuto))]
    [DataRow("entra", nameof(SetupAuthMode.EntraAuto))]
    [DataRow("identity", nameof(SetupAuthMode.Identity))]
    public void ParseAuthMode_parses_supported_values(string? raw, string expectedName)
    {
        var expected = Enum.Parse<SetupAuthMode>(expectedName);
        Assert.AreEqual(expected, EntraAuthSetupService.ParseAuthMode(raw));
    }

    [TestMethod]
    public void ParseAuthMode_rejects_unknown_value()
    {
        Assert.Throws<CommandException>(() => EntraAuthSetupService.ParseAuthMode("saml"));
    }

    [TestMethod]
    public async Task ConfigureAsync_reuses_existing_entra_app_by_display_name_and_skips_matching_fic()
    {
        const string tenantId = "11111111-2222-3333-4444-555555555555";
        const string principalId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        const string existingAppId = "22222222-3333-4444-5555-666666666666";
        const string existingObjId = "77777777-8888-9999-aaaa-bbbbbbbbbbbb";

        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["webapp", "config", "appsettings", "list", ..] => "[]",
                ["account", "show", ..] => $$$"""{"tenantId":"{{{tenantId}}}","tenantDefaultDomain":"contoso.onmicrosoft.com","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["webapp", "identity", "show", ..] => principalId,
                ["ad", "signed-in-user", "show", ..] => "caller-oid",
                ["ad", "app", "list", ..] => $$$"""[{"displayName":"NimBus (nimbus-dev)","appId":"{{{existingAppId}}}","id":"{{{existingObjId}}}","web":{"redirectUris":["https://webapp-nimbus-dev-management.azurewebsites.net/.auth/login/aad/callback"]}}]""",
                ["ad", "app", "federated-credential", "list", ..] => $$$"""[{"name":"nimbus-webapp-msi","issuer":"https://login.microsoftonline.com/{{{tenantId}}}/v2.0","subject":"{{{principalId}}}"}]""",
                _ => null,
            },
        };

        var service = new EntraAuthSetupService(az);
        var result = await service.ConfigureAsync(new EntraAuthSetupOptions("nimbus", "dev", "rg-nimbus-dev"), CancellationToken.None);

        Assert.IsFalse(result.Skipped);
        Assert.IsTrue(result.ReusedExistingApp);
        Assert.IsFalse(result.FederatedCredentialCreated);
        Assert.AreEqual(existingAppId, result.ClientId);
        Assert.IsFalse(az.Commands.Any(c => c.Count >= 3 && c[0] == "ad" && c[1] == "app" && c[2] == "create"));
        Assert.IsFalse(az.Commands.Any(c => c.Count >= 4 && c[0] == "ad" && c[1] == "app" && c[2] == "federated-credential" && c[3] == "create"));
    }

    [TestMethod]
    public async Task ConfigureAsync_throws_when_webapp_lacks_managed_identity()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["webapp", "config", "appsettings", "list", ..] => "[]",
                ["account", "show", ..] => """{"tenantId":"ten-1","tenantDefaultDomain":"contoso.onmicrosoft.com","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["webapp", "identity", "show", ..] => string.Empty,
                _ => null,
            },
        };

        var service = new EntraAuthSetupService(az);
        var error = await Assert.ThrowsExactlyAsync<CommandException>(() =>
            service.ConfigureAsync(new EntraAuthSetupOptions("nimbus", "dev", "rg-nimbus-dev"), CancellationToken.None));
        Assert.Contains("Managed Identity", error.Message, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task ConfigureAsync_throws_when_ad_app_create_fails()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["webapp", "config", "appsettings", "list", ..] => "[]",
                ["account", "show", ..] => """{"tenantId":"ten-1","tenantDefaultDomain":"contoso.onmicrosoft.com","user":{"name":"dev@contoso.com","type":"user"}}""",
                ["webapp", "identity", "show", ..] => "msi-id",
                ["ad", "signed-in-user", "show", ..] => "caller-oid",
                ["ad", "app", "list", ..] => "[]",
                _ => null,
            },
            FailWhen = args => args is ["ad", "app", "create", ..],
        };

        var service = new EntraAuthSetupService(az);
        await Assert.ThrowsExactlyAsync<CommandException>(() =>
            service.ConfigureAsync(new EntraAuthSetupOptions("nimbus", "dev", "rg-nimbus-dev"), CancellationToken.None));
    }

    [TestMethod]
    public async Task ConfigureAsync_warns_when_admin_oids_are_ignored_on_existing_config_skip()
    {
        var az = new RecordingAzureCliRunner
        {
            Responder = args => args switch
            {
                ["webapp", "config", "appsettings", "list", ..] => """[{"name":"AzureAd__ClientId","value":"existing-id"}]""",
                _ => null,
            },
        };

        var output = new StringWriter();
        var originalOut = Console.Out;
        Console.SetOut(output);
        try
        {
            var service = new EntraAuthSetupService(az);
            var result = await service.ConfigureAsync(
                new EntraAuthSetupOptions("nimbus", "dev", "rg-nimbus-dev", AdminUserObjectIds: ["new-oid"]),
                CancellationToken.None);
            Assert.IsTrue(result.Skipped);
        }
        finally
        {
            Console.SetOut(originalOut);
        }

        Assert.Contains("were not applied", output.ToString(), StringComparison.Ordinal);
    }
}
