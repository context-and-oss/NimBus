#pragma warning disable CA1707, CA2007

using System.Net;
using CrmErpDemo.Contracts.Http;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

[TestClass]
public sealed class SpaStaticFileCacheTests
{
    [TestMethod]
    [DataRow("/")]
    [DataRow("/accounts/42")]
    [DataRow("/assets/nonexistent-route")]
    [DataRow("/index.html")]
    [DataRow("/favicon.svg")]
    public async Task Index_and_unhashed_root_files_send_no_cache(string path)
    {
        using var root = TempWebRoot.Create();
        await using var app = await StartAsync(root.Path);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(path);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsNotNull(response.Headers.CacheControl, $"Expected Cache-Control header on {path}.");
        Assert.IsTrue(response.Headers.CacheControl.NoCache, $"Expected no-cache on {path}.");
    }

    [TestMethod]
    public async Task Hashed_assets_remain_cacheable_without_no_cache()
    {
        using var root = TempWebRoot.Create();
        await using var app = await StartAsync(root.Path);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/assets/index-Abc12345.js");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsFalse(response.Headers.CacheControl?.NoCache ?? false);
        Assert.IsTrue(response.Headers.CacheControl?.Public ?? false);
        Assert.AreEqual(TimeSpan.FromDays(365), response.Headers.CacheControl?.MaxAge);
        Assert.IsTrue(
            response.Headers.CacheControl?.Extensions.Any(e =>
                string.Equals(e.Name, "immutable", StringComparison.OrdinalIgnoreCase)) ?? false,
            "Expected immutable directive on hashed asset.");
    }

    [TestMethod]
    public async Task Missing_wwwroot_starts_cleanly_for_local_dev()
    {
        var missingRoot = Path.Combine(Path.GetTempPath(), "nb-spa-missing-" + Guid.NewGuid().ToString("N"));
        await using var app = await StartAsync(missingRoot);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    [DataRow("Crm.Api")]
    [DataRow("Erp.Api")]
    public void Sample_api_uses_spa_static_file_cache_helpers(string apiFolder)
    {
        var programPath = Path.Combine(SamplesDirectory(), apiFolder, "Program.cs");
        var source = File.ReadAllText(programPath);

        StringAssert.Contains(source, "UseSpaStaticFiles()", StringComparison.Ordinal);
        StringAssert.Contains(source, "MapSpaFallback()", StringComparison.Ordinal);
        Assert.IsFalse(source.Contains("UseStaticFiles()", StringComparison.Ordinal), $"{apiFolder} should not call bare UseStaticFiles().");
        Assert.IsFalse(source.Contains("MapFallbackToFile(\"index.html\")", StringComparison.Ordinal), $"{apiFolder} should not call bare MapFallbackToFile(\"index.html\").");
    }

    private static async Task<WebApplication> StartAsync(string webRoot)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            WebRootPath = webRoot,
        });
        builder.WebHost.UseTestServer();
        var app = builder.Build();
        app.UseSpaStaticFiles();
        var api = app.MapGroup("");
        api.MapSpaFallback();
        await app.StartAsync();
        return app;
    }

    private static string SamplesDirectory()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "samples", "CrmErpDemo", "README.md")))
            directory = directory.Parent;
        Assert.IsNotNull(directory, "Could not find samples/CrmErpDemo above the test output.");
        return Path.Combine(directory.FullName, "samples", "CrmErpDemo");
    }

    private sealed class TempWebRoot : IDisposable
    {
        public string Path { get; }

        private TempWebRoot(string path) => Path = path;

        public static TempWebRoot Create()
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nb-spa-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(System.IO.Path.Combine(root, "assets"));
            File.WriteAllText(System.IO.Path.Combine(root, "index.html"), "<!doctype html><html><body>SPA</body></html>");
            File.WriteAllText(System.IO.Path.Combine(root, "favicon.svg"), "<svg></svg>");
            File.WriteAllText(System.IO.Path.Combine(root, "assets", "index-Abc12345.js"), "console.log('ok');");
            return new TempWebRoot(root);
        }

        public void Dispose()
        {
            try
            {
                Directory.Delete(Path, recursive: true);
            }
            catch
            {
                // Best-effort cleanup of temp directory
            }
        }
    }
}
