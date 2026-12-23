// @vitest-environment node
import { describe, expect, it } from "vitest";
import config from "./vite.config";

// The dev server answers a path it does not proxy with the SPA, so a server
// route the app navigates to must be listed or it silently does nothing there.
describe("the dev server's proxy", () => {
  it.each([
    "/api/v1/auth/logout",
    "/login",
    "/MicrosoftIdentity/Account/SignOut",
  ])("sends %s to the WebApp", (path) => {
    const proxied = Object.keys(config.server?.proxy ?? {});

    expect(proxied.filter((prefix) => path.startsWith(prefix))).toHaveLength(1);
  });

  // Entra returns to the address the WebApp sees as its own. Without changeOrigin that is the dev
  // server, which serves neither the sign-out callback nor /signed-out.
  it("lets the WebApp name its own address in the Entra sign-out", () => {
    const proxy = config.server?.proxy ?? {};

    expect(proxy["/MicrosoftIdentity"]).toMatchObject({
      target: (proxy["/api"] as { target: string }).target,
      changeOrigin: true,
    });
  });
});
