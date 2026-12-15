// From website/ after npm ci and npx playwright install chromium.
import { after, before, test } from "node:test";
import assert from "node:assert/strict";
import { chromium } from "playwright";

let browser;
before(async () => { browser = await chromium.launch(); });
after(async () => { await browser?.close(); });

async function homepage(t, options) {
  const page = await browser.newPage(options);
  t.after(() => page.close());
  await page.route(/^https?:/, route => route.abort());
  // Layout checks need loaded styles even when JavaScript is disabled.
  await page.goto(new URL("../../site/index.html", import.meta.url).href);
  page.setDefaultTimeout(3000);
  return page;
}

test("recover a CRM account and replay its waiting changes using the keyboard", async t => {
  const page = await homepage(t, { reducedMotion: "reduce" });
  const demo = page.getByRole("region", { name: "Account recovery" });
  const states = demo.getByRole("list", { name: "Account #1042" }).locator("strong");
  const blocked = ["Failed", "Waiting", "Waiting"];
  // A second account shows that only the failed account's session waits.
  const other = demo.getByRole("list", { name: /Account #1043/ }).locator("strong");
  const otherLook = () => other.evaluateAll(rows => rows.map(row => `${row.textContent} ${getComputedStyle(row).color}`));
  const moving = await otherLook();
  assert.deepEqual(await other.allTextContents(), ["Completed", "Completed"]);
  assert.deepEqual(await states.allTextContents(), blocked);
  await demo.getByRole("button", { name: "Resubmit message" }).press("Enter");
  await demo.getByRole("button", { name: "Reset example" }).waitFor();
  assert.deepEqual(await states.allTextContents(), Array(3).fill("Completed"));
  await page.keyboard.press("Space");
  assert.deepEqual(await states.allTextContents(), blocked);
  assert.deepEqual(await otherLook(), moving);
});

for (const width of [320, 390, 768, 1440]) {
  test(`homepage paths fit at ${width}px, even without JavaScript`, async t => {
    const page = await homepage(t, { viewport: { width, height: 900 }, javaScriptEnabled: false });
    assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
    for (const href of ["demo/", "getting-started.html", "platform.html", "docs/"]) {
      assert.ok(await page.locator(`a[href="${href}"]:visible`).count(), href);
    }
    assert.ok(await page.locator("#demo-video").isVisible());
    assert.ok(await page.locator("#use-cases").isVisible());
    const docs = page.getByRole("link", { name: "Read the docs" });
    assert.ok(await docs.evaluate(link =>
      link.getBoundingClientRect().height < 1.5 * parseFloat(getComputedStyle(link).lineHeight)), "Read the docs is on one line");
    assert.equal(await page.locator("button:visible").count(), 0);
  });
}

test("keyboard users can magnify the ERP error without JavaScript", async t => {
  const page = await homepage(t, { javaScriptEnabled: false });
  const image = page.locator("#operations img");
  const original = await image.boundingBox();
  await page.getByRole("radio", { name: "Overview" }).press("ArrowRight");
  assert.ok(await page.getByRole("radio", { name: "Error" }).isChecked());
  assert.ok((await image.boundingBox()).width > original.width);
});

test("the private agent example explains public MCP tools without a live client", async t => {
  const page = await homepage(t, { javaScriptEnabled: false, viewport: { width: 320, height: 900 } });
  await page.getByRole("navigation").getByRole("link", { name: "Agents" }).click();
  assert.equal(new URL(page.url()).hash, "#agents");
  const section = page.locator("#agents");
  assert.match(await section.innerText(), /NimBus Ops Agent is private/);
  assert.ok(await section.locator('a[href="docs/mcp-server#connect-a-client"]').isVisible());

  const tools = section.getByText("nimbus_prepare_action", { exact: true });
  assert.equal(await tools.isVisible(), false);
  await section.locator("summary").press("Enter");
  for (const name of ["nimbus_get_message", "nimbus_get_session", "nimbus_prepare_action"]) {
    assert.ok(await section.getByText(name, { exact: true }).isVisible(), name);
  }
  assert.ok(await page.evaluate(() => document.documentElement.scrollWidth <= innerWidth));
});
