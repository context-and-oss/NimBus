// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { readFile } from "node:fs/promises";
import { chromium } from "playwright";

const site = new URL("../../site/", import.meta.url);
// Each page beside the homepage, with the navigation link that marks it as the current page.
const pages = {
  "platform.html": "How it works",
  "features.html": "Features",
  "getting-started.html": "Try locally",
  "crmerp-topology.html": null,
  "demo/index.html": null,
};

let browser;
before(async () => { browser = await chromium.launch(); });
after(async () => { await browser?.close(); });

async function open(t, path) {
  const page = await browser.newPage();
  t.after(() => page.close());
  await page.route(/^https?:/, route => route.abort());
  await page.goto(new URL(path, site).href);
  page.setDefaultTimeout(3000);
  return page;
}

// Each link's label with the address its page-relative href leads to.
function navigation(page) {
  return page.getByRole("navigation", { name: "Main navigation" }).getByRole("link").evaluateAll(links =>
    links.map(link => `${link.textContent.trim()} -> ${link.href.replace(/index\.html(?=#|$)/, "")}`));
}

test("every legacy landing page shares platform.html navigation", async t => {
  const expected = await navigation(await open(t, "platform.html"));
  assert.ok(expected.some(link => link.startsWith("Use cases -> ")), "the legacy navigation was not found");
  for (const [path, current] of Object.entries(pages)) {
    const page = await open(t, path);
    assert.deepEqual(await navigation(page), expected, path);
    const nav = page.getByRole("navigation", { name: "Main navigation" });
    const logo = nav.getByRole("link", { name: "NimBus", exact: true }).locator("img");
    assert.ok(await logo.evaluate(image => image.naturalWidth > 0), `${path} shows the logo`);
    assert.deepEqual(await nav.locator('[aria-current="page"]').allTextContents(), current ? [current] : [], path);
    const ogAlt = await page.locator('meta[property="og:image:alt"]').getAttribute("content");
    assert.equal(
      ogAlt,
      "NimBus — One message fails. The rest can keep moving. Track messages and recover failed work in order from one web console.",
      `${path} og:image:alt matches social-card.png`
    );
  }
});

for (const path of Object.keys(pages)) {
  test(`${path} fits phones, tablets and desktops`, async t => {
    const page = await open(t, path);
    for (const width of [320, 390, 768, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth), `${width}px`);
      assert.ok(await page.getByRole("navigation").getByRole("link", { name: "Try locally" }).isVisible(), `${width}px`);
    }
  });
}

// Sizes, spacing and colours of the navigation. They do not depend on the fonts the machine has.
function navigationLook(page) {
  return page.getByRole("navigation", { name: "Main navigation" }).evaluate(nav => {
    const look = (selector, properties) => {
      const style = getComputedStyle(nav.querySelector(selector));
      return properties.map(property => `${selector} ${property}: ${style[property]}`);
    };
    return [
      ...look(".wrap", ["gap", "paddingTop"]),
      ...look(".brand", ["fontSize", "color"]),
      ...look(".links", ["gap", "order"]),
      ...look(".links a:not([aria-current])", ["fontSize", "fontWeight", "color"]),
      ...look(".button", ["fontSize", "paddingLeft", "backgroundColor"]),
    ];
  });
}

test("the navigation is styled the same on every legacy page, on phones and desktops", async t => {
  const looks = async path => {
    const page = await open(t, path);
    const result = {};
    for (const width of [320, 1440]) {
      await page.setViewportSize({ width, height: 900 });
      result[`${width}px`] = await navigationLook(page);
    }
    return result;
  };
  const expected = await looks("platform.html");
  for (const path of Object.keys(pages)) {
    assert.deepEqual(await looks(path), expected, path);
  }
});

test("the topology page draws the sample's topology and shows a box's details when clicked", async t => {
  const page = await open(t, "crmerp-topology.html");
  const boxes = page.locator("#dia .node");
  assert.ok(await boxes.count() >= 20, "the diagram draws its boxes");
  await page.locator("#n-r-crm").click();
  assert.equal(await page.locator("#det h2").textContent(), "crm-adapter");
  assert.ok((await page.locator("#det").textContent()).includes("MaxConcurrentSessions = 32"));
});

test("the Try locally page installs the Aspire CLI version the sample's AppHost uses", async () => {
  const project = await readFile(
    new URL("../../samples/CrmErpDemo/CrmErpDemo.AppHost/CrmErpDemo.AppHost.csproj", import.meta.url), "utf8");
  const version = project.match(/Include="Aspire\.Hosting\.AppHost" Version="([^"]+)"/)?.[1];
  assert.ok(version, "the sample's AppHost has no Aspire.Hosting.AppHost version");
  const guide = await readFile(new URL("getting-started.html", site), "utf8");
  assert.ok(guide.includes(`Aspire.Cli --version ${version}`),
    `site/getting-started.html should install Aspire.Cli --version ${version}, the version of the sample's AppHost`);
});

test("the Try locally page runs doctor --local for all six sample tools and states Node.js 22.22.2", async () => {
  const guide = await readFile(new URL("getting-started.html", site), "utf8");
  assert.match(guide, /<pre><code>dnx Akaule\.NimBus\.CommandLine -- doctor --local<\/code><\/pre>/, "site/getting-started.html has no doctor --local preflight block");
  assert.equal(/doesn[’']t check Node\.js/i.test(guide), false, "getting-started.html must not claim doctor skips Node.js");
  assert.ok(guide.includes("Node.js 22.22.2"), "getting-started.html must state Node.js 22.22.2");
});

test("the features page does not promise dual login with Entra ID", async () => {
  const features = await readFile(new URL("features.html", site), "utf8");
  assert.equal(/dual login/i.test(features), false, "features.html must not promise dual login with Entra ID");
});

test("the simulation page states that NimBus Ops Agent is private and not included", async t => {
  const page = await open(t, "demo/index.html");
  assert.match(await page.locator("main").innerText(), /NimBus Ops Agent is private and is not included with NimBus\./);
});
