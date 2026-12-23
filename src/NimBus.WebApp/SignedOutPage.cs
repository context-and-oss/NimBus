namespace NimBus.WebApp;

/// <summary>
/// The page an Entra ID sign-out lands on. It is anonymous, because every other page would start a
/// new sign-in, and constant: it reads nothing from the request and says nothing about the person or
/// the deployment. Its only link is the start page.
/// </summary>
internal static class SignedOutPage
{
    /// <summary>The page's route.</summary>
    internal const string Path = "/signed-out";

    private const string Html = """
        <!DOCTYPE html>
        <html lang="en">
        <head>
            <meta charset="utf-8" />
            <meta name="viewport" content="width=device-width, initial-scale=1.0" />
            <title>Signed out - NimBus</title>
            <style>
                * { box-sizing: border-box; margin: 0; padding: 0; }
                body { font-family: -apple-system, BlinkMacSystemFont, 'Segoe UI', sans-serif; background: #1E1E1E; color: #E2E8F0; min-height: 100vh; display: flex; align-items: center; justify-content: center; }
                .card { background: #282C34; border-radius: 12px; padding: 40px; width: 100%; max-width: 400px; box-shadow: 0 4px 24px rgba(0,0,0,0.3); text-align: center; }
                h1 { font-size: 1.5rem; margin-bottom: 8px; }
                p { color: #94A3B8; font-size: 0.9rem; margin-bottom: 28px; }
                a { display: block; padding: 12px; border-radius: 6px; background: #0078D4; color: white; font-size: 0.95rem; font-weight: 600; text-decoration: none; }
                a:hover { background: #2B9AFF; }
            </style>
        </head>
        <body>
            <main class="card">
                <h1>NimBus</h1>
                <p>You have signed out.</p>
                <a href="/">Sign in again</a>
            </main>
        </body>
        </html>
        """;

    /// <summary>Writes the page.</summary>
    /// <param name="context">The request, of which only the response is used.</param>
    internal static Task WriteAsync(HttpContext context)
    {
        context.Response.ContentType = "text/html; charset=utf-8";
        return context.Response.WriteAsync(Html, context.RequestAborted);
    }
}
