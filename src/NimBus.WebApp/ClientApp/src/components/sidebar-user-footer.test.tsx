import { afterEach, beforeEach, describe, expect, it, vi } from "vitest";
import { cleanup, fireEvent, render, screen, waitFor } from "@testing-library/react";

const NOT_FOUND = Symbol("404");
type Answer = object | typeof NOT_FOUND;

const IDENTITY_USER = {
  isAuthenticated: true,
  email: "demo.operator@example.com",
  displayName: "Demo Operator",
};

// What the server answers per sign-in mode. The Identity routes are mapped only
// when NimBus Identity is configured.
const stubServer = (me: Answer, authMe: Answer) => {
  const mock = vi.fn((url: RequestInfo | URL, _init?: RequestInit) => {
    const path = String(url);
    const answer = path.endsWith("/api/v1/me")
      ? me
      : path.endsWith("/api/v1/auth/me")
        ? authMe
        : path.endsWith("/api/v1/auth/logout")
          ? authMe
          : {};
    return Promise.resolve(
      answer === NOT_FOUND
        ? new Response(null, { status: 404 })
        : new Response(JSON.stringify(answer), {
            status: 200,
            headers: { "Content-Type": "application/json" },
          }),
    );
  });
  vi.stubGlobal("fetch", mock);
  return mock;
};

const requested = (mock: ReturnType<typeof stubServer>, path: string) =>
  mock.mock.calls.filter(([url]) => String(url).endsWith(path));

describe("SidebarUserFooter", () => {
  let location: { href: string };

  beforeEach(() => {
    vi.resetModules();
    location = { href: "http://localhost/Endpoints" };
    vi.stubGlobal("location", location);
  });

  afterEach(() => {
    cleanup();
    vi.unstubAllGlobals();
  });

  const renderFooter = async () => {
    const { default: SidebarUserFooter } = await import("components/sidebar-user-footer");
    return render(<SidebarUserFooter />);
  };

  it("names an Entra ID user and signs out through Entra when Identity is not configured", async () => {
    const server = stubServer({ name: "Demo Operator", signInMode: "entra" }, NOT_FOUND);
    await renderFooter();

    expect(await screen.findByText("Demo Operator")).toBeDefined();
    fireEvent.click(screen.getByRole("button", { name: "Sign out" }));

    await waitFor(() => expect(location.href).toBe("/MicrosoftIdentity/Account/SignOut"));
    expect(requested(server, "/api/v1/auth/logout")).toHaveLength(0);
  });

  // The same answers with Identity alone and with both modes configured.
  it("names a password user and signs out through Identity", async () => {
    const server = stubServer({ name: "Demo Operator", signInMode: "identity" }, IDENTITY_USER);
    await renderFooter();

    expect(await screen.findByText("Demo Operator")).toBeDefined();
    expect(screen.getByText("demo.operator@example.com")).toBeDefined();
    fireEvent.click(screen.getByRole("button", { name: "Sign out" }));

    await waitFor(() => expect(location.href).toBe("/account/login"));
    expect(requested(server, "/api/v1/auth/logout").map(([, init]) => init?.method)).toEqual(["POST"]);
  });

  it("signs an Entra ID user out through Entra when Identity is configured too", async () => {
    const server = stubServer({ name: "Demo Operator", signInMode: "entra" }, IDENTITY_USER);
    await renderFooter();

    fireEvent.click(await screen.findByRole("button", { name: "Sign out" }));

    await waitFor(() => expect(location.href).toBe("/MicrosoftIdentity/Account/SignOut"));
    expect(requested(server, "/api/v1/auth/logout")).toHaveLength(0);
  });

  it("stays hidden under the local development bypass", async () => {
    const server = stubServer({ name: "Local Developer", signInMode: "localDevelopment" }, NOT_FOUND);
    const { container } = await renderFooter();

    await waitFor(() => expect(requested(server, "/api/v1/auth/me")).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(container.innerHTML).toBe("");
  });

  it("stays hidden without a session", async () => {
    const server = stubServer(NOT_FOUND, { isAuthenticated: false });
    const { container } = await renderFooter();

    await waitFor(() => expect(requested(server, "/api/v1/auth/me")).toHaveLength(1));
    await new Promise((resolve) => setTimeout(resolve, 0));
    expect(container.innerHTML).toBe("");
  });
});
