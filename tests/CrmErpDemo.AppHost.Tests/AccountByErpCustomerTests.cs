#pragma warning disable CA1707, CA2007

extern alias CrmApi;

using System.Net;
using System.Net.Http.Json;
using CrmApi::Crm.Api;
using CrmApi::Crm.Api.Endpoints;
using CrmApi::Crm.Api.Entities;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NimBus.SDK;

namespace CrmErpDemo.AppHost.Tests;

/// <summary>
/// crm-api's read of an account by the ERP customer it is linked to, which the CRM adapter's MCP
/// server serves as the <c>account</c> record.
/// </summary>
[TestClass]
public sealed class AccountByErpCustomerTests
{
    [TestMethod]
    [Timeout(120_000)]
    public async Task An_account_is_found_by_its_ERP_customer_id_deleted_or_not()
    {
        var connection = Environment.GetEnvironmentVariable("NIMBUS_SQL_TEST_CONNECTION");
        if (string.IsNullOrWhiteSpace(connection))
        {
            Assert.Inconclusive("NIMBUS_SQL_TEST_CONNECTION is required for crm-api's SQL-backed endpoints.");
        }

        var sql = new SqlConnectionStringBuilder(connection)
        {
            InitialCatalog = $"crm_account_by_erp_test_{Guid.NewGuid():N}",
        };
        var options = new DbContextOptionsBuilder<CrmDbContext>().UseSqlServer(sql.ConnectionString).Options;
        await using var seed = new CrmDbContext(options);
        try
        {
            await seed.Database.EnsureCreatedAsync();
            var linked = Guid.NewGuid();
            var deleted = Guid.NewGuid();
            seed.Accounts.AddRange(
                new Account { Id = Guid.NewGuid(), LegalName = "Contoso Nordics ApS", CountryCode = "DK", ErpCustomerId = linked, ErpCustomerNumber = "C-100245", Origin = "Crm", CreatedAt = DateTimeOffset.UtcNow },
                new Account { Id = Guid.NewGuid(), LegalName = "Fabrikam A/S", CountryCode = "DK", ErpCustomerId = deleted, Origin = "Erp", IsDeleted = true, CreatedAt = DateTimeOffset.UtcNow },
                new Account { Id = Guid.NewGuid(), LegalName = "Not linked", CountryCode = "DK", Origin = "Crm", CreatedAt = DateTimeOffset.UtcNow });
            await seed.SaveChangesAsync();

            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseTestServer();
            builder.Logging.ClearProviders();
            builder.Services.AddDbContext<CrmDbContext>(db => db.UseSqlServer(sql.ConnectionString));
            builder.Services.AddSingleton<IPublisherClient>(_ => throw new InvalidOperationException("A read must not publish."));
            await using var app = builder.Build();
            app.MapAccountEndpoints();
            await app.StartAsync();
            using var client = app.GetTestClient();

            var found = await client.GetFromJsonAsync<Account>($"/api/accounts/external/{linked}");
            Assert.IsNotNull(found);
            Assert.AreEqual("Contoso Nordics ApS", found.LegalName);
            Assert.AreEqual("C-100245", found.ErpCustomerNumber);

            var soft = await client.GetFromJsonAsync<Account>($"/api/accounts/external/{deleted}");
            Assert.IsNotNull(soft);
            Assert.IsTrue(soft.IsDeleted);

            using var missing = await client.GetAsync($"/api/accounts/external/{Guid.NewGuid()}");
            Assert.AreEqual(HttpStatusCode.NotFound, missing.StatusCode);
        }
        finally
        {
            await seed.Database.EnsureDeletedAsync();
        }
    }
}
