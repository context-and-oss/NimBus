#pragma warning disable CA1707, CA2007

using System.Net;
using System.Net.Http.Headers;
using CrmErpDemo.Contracts.Http;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace CrmErpDemo.AppHost.Tests;

[TestClass]
public sealed class SpaStaticFileCacheTests
{
    [TestMethod]
    [DataRow("/")]
    [DataRow("/accounts/42")]
    [DataRow("/index.html")]
    public async Task Index_html_direct_and_fallback_send_no_cache(string path)
    {
        using var root = TempContentRoot.Create(withWebRoot: true);
        await using var app = await StartAsync(root.Path);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(path);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsNotNull(response.Headers.CacheControl, $"Expected Cache-Control header on {path}.");
        Assert.IsTrue(response.Headers.CacheControl.NoCache, $"Expected no-cache on {path}.");
    }

    [TestMethod]
    [DataRow("/")]
    [DataRow("/index.html")]
    public async Task Head_requests_for_index_html_send_no_cache(string path)
    {
        using var root = TempContentRoot.Create(withWebRoot: true);
        await using var app = await StartAsync(root.Path);
        using var client = app.GetTestClient();

        using var request = new HttpRequestMessage(HttpMethod.Head, path);
        using var response = await client.SendAsync(request);

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsNotNull(response.Headers.CacheControl, $"Expected Cache-Control header on HEAD {path}.");
        Assert.IsTrue(response.Headers.CacheControl.NoCache, $"Expected no-cache on HEAD {path}.");
    }

    [TestMethod]
    [DataRow("/")]
    [DataRow("/index.html")]
    public async Task Conditional_304_for_index_html_sends_no_cache(string path)
    {
        using var root = TempContentRoot.Create(withWebRoot: true);
        await using var app = await StartAsync(root.Path);
        using var client = app.GetTestClient();

        using var first = await client.GetAsync(path);
        Assert.AreEqual(HttpStatusCode.OK, first.StatusCode);
        Assert.IsNotNull(first.Headers.ETag, $"Expected ETag on {path}.");

        using var conditional = new HttpRequestMessage(HttpMethod.Get, path);
        conditional.Headers.IfNoneMatch.Add(new EntityTagHeaderValue(first.Headers.ETag.Tag));
        using var revalidated = await client.SendAsync(conditional);

        Assert.AreEqual(HttpStatusCode.NotModified, revalidated.StatusCode);
        Assert.IsNotNull(revalidated.Headers.CacheControl, $"Expected Cache-Control header on 304 {path}.");
        Assert.IsTrue(revalidated.Headers.CacheControl.NoCache, $"Expected no-cache on 304 {path}.");
    }

    [TestMethod]
    public async Task Hashed_assets_are_left_without_no_cache()
    {
        using var root = TempContentRoot.Create(withWebRoot: true);
        await using var app = await StartAsync(root.Path);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/assets/index-Abc12345.js");

        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.IsNull(response.Headers.CacheControl, "Hashed assets should remain untouched by the index.html no-cache rule.");
    }

    [TestMethod]
    [DataRow("/assets/missing.js")]
    [DataRow("/assets/nonexistent-route")]
    public async Task Missing_paths_under_assets_return_404_instead_of_index_html(string path)
    {
        using var root = TempContentRoot.Create(withWebRoot: true);
        await using var app = await StartAsync(root.Path);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync(path);

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
    }

    [TestMethod]
    public async Task Signed_out_fallback_redirects_while_direct_index_html_still_sends_no_cache()
    {
        using var root = TempContentRoot.Create(withWebRoot: true);
        await using var app = await StartAsync(root.Path, requireSignIn: true);
        using var client = app.GetTestClient();

        using var fallbackResponse = await client.GetAsync("/");
        Assert.AreEqual(HttpStatusCode.Redirect, fallbackResponse.StatusCode);
        Assert.IsNotNull(fallbackResponse.Headers.Location);
        StringAssert.Contains(fallbackResponse.Headers.Location.ToString(), "/account/login", StringComparison.OrdinalIgnoreCase);

        using var directResponse = await client.GetAsync("/index.html");
        Assert.AreEqual(HttpStatusCode.OK, directResponse.StatusCode);
        Assert.IsTrue(directResponse.Headers.CacheControl?.NoCache ?? false);

        using var missingAsset = await client.GetAsync("/assets/missing.js");
        Assert.AreEqual(HttpStatusCode.NotFound, missingAsset.StatusCode);

        using var missingAssetRoute = await client.GetAsync("/assets/nonexistent-route");
        Assert.AreEqual(HttpStatusCode.NotFound, missingAssetRoute.StatusCode);
    }

    [TestMethod]
    public async Task Empty_content_root_without_wwwroot_starts_cleanly_and_returns_404()
    {
        using var root = TempContentRoot.Create(withWebRoot: false);
        await using var app = await StartAsync(root.Path);
        using var client = app.GetTestClient();

        using var response = await client.GetAsync("/");

        Assert.AreEqual(HttpStatusCode.NotFound, response.StatusCode);
        Assert.IsFalse(Directory.Exists(Path.Combine(root.Path, "wwwroot")), "Starting without wwwroot should not create one.");
    }

    private static async Task<WebApplication> StartAsync(string contentRoot, bool requireSignIn = false)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            EnvironmentName = "Production",
            ContentRootPath = contentRoot,
        });
        builder.WebHost.UseTestServer();
        if (requireSignIn)
        {
            builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(options => options.LoginPath = "/account/login");
            builder.Services.AddAuthorization();
        }

        var app = builder.Build();
        app.UseSpaStaticFiles();
        if (requireSignIn)
        {
            app.UseAuthentication();
            app.UseAuthorization();
        }

        var api = app.MapGroup("");
        if (requireSignIn) api.RequireAuthorization();
        api.MapSpaFallback();
        await app.StartAsync();
        return app;
    }

    private sealed class TempContentRoot : IDisposable
    {
        public string Path { get; }

        private TempContentRoot(string path) => Path = path;

        public static TempContentRoot Create(bool withWebRoot)
        {
            var root = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "nb-spa-cache-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            if (withWebRoot)
            {
                var webRoot = System.IO.Path.Combine(root, "wwwroot");
                Directory.CreateDirectory(System.IO.Path.Combine(webRoot, "assets"));
                File.WriteAllText(System.IO.Path.Combine(webRoot, "index.html"), "<!doctype html><html><body>SPA</body></html>");
                File.WriteAllText(System.IO.Path.Combine(webRoot, "assets", "index-Abc12345.js"), "console.log('ok');");
            }

            return new TempContentRoot(root);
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
