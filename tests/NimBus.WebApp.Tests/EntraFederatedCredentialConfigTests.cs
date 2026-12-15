#pragma warning disable CA1707, CA2007

using Microsoft.Extensions.Configuration;
using Microsoft.Identity.Abstractions;
using Microsoft.Identity.Web;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace NimBus.WebApp.Tests;

[TestClass]
public class EntraFederatedCredentialConfigTests
{
    [TestMethod]
    public void MicrosoftIdentityOptions_binds_secretless_managed_identity_fic_even_when_client_secret_is_empty()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["AzureAd:Instance"] = "https://login.microsoftonline.com/",
                ["AzureAd:TenantId"] = "11111111-2222-3333-4444-555555555555",
                ["AzureAd:ClientId"] = "12345678-1234-1234-1234-1234567890ab",
                ["AzureAd:Domain"] = "contoso.onmicrosoft.com",
                ["AzureAd:CallbackPath"] = "/.auth/login/aad/callback",
                ["AzureAd:ClientSecret"] = "",
                ["AzureAd:ClientCredentials:0:SourceType"] = "SignedAssertionFromManagedIdentity",
            })
            .Build();

        var options = new MicrosoftIdentityOptions();
        config.GetSection("AzureAd").Bind(options);

        Assert.AreEqual("12345678-1234-1234-1234-1234567890ab", options.ClientId);
        Assert.AreEqual("/.auth/login/aad/callback", options.CallbackPath.Value);
        Assert.IsNotNull(options.ClientCredentials);
        var credentials = options.ClientCredentials.ToList();
        Assert.HasCount(1, credentials);
        Assert.AreEqual(CredentialSource.SignedAssertionFromManagedIdentity, credentials[0].SourceType);
        Assert.IsNull(credentials[0].ManagedIdentityClientId);
    }
}
