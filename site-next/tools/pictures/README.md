# WebApp picture generator (v5.15.1)

Generates dark and light desktop + 390px-readable phone WebP screenshots and `images.json` from a built v5.15.1 ClientApp using neutral CRM/ERP mock data.

1. Build the v5.15.1 ClientApp once in a separate tag checkout (`npm ci && npm run build`).
2. Ensure Playwright is installed in `website/` (`npm --prefix website ci && npx --prefix website playwright install chromium`).
3. Run `node site-next/tools/pictures/capture.mjs --build <tag-checkout>/src/NimBus.WebApp/ClientApp/build/public`.
4. Pass `--only <id>` to regenerate one shot (e.g. `--only event-details-failed`).
5. The mock server fails the run on any unmocked `/api/` call and enforces the 150 KB per-file WebP budget.
6. Outputs go to `site-next/images/webapp/` together with `images.json`.
