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
});
