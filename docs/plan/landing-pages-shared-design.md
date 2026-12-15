# One design for the landing pages

A review of the redesigned homepage found four things to fix in `site/`: the other pages kept the old navigation and colours, `getting-started.html` had drifted from the sample it describes, a link wrapped on phones, and the recovery example showed only the blocked account.

1. Write failing browser tests first: every landing page has the homepage's navigation, each page fits phones to desktops, "Read the docs" stays on one line, and the recovery example shows a second account that is not blocked.
2. Move the design the pages share (palette, navigation, buttons, page header, headings, cards) from `home.css` to `overview.css`, which every page loads. The homepage must render as before: compare element geometry and computed styles before and after. Give `platform.html`, `features.html`, `getting-started.html` and `demo/` the homepage's navigation.
3. Add account #1043 to the recovery example, with changes that completed while #1042 waits. Replay and reset must leave it alone.
4. Bring `getting-started.html` in line with the sample guide: Azure Functions Core Tools, the development certificate and the pinned Aspire CLI; no manual `npm install`; `nb doctor --local`; and `nb init` for a new project. Test that the pinned Aspire CLI version matches the sample's AppHost.
5. Check rendered layouts, hover and focus states and local links, then capture neutral screenshots. Leave `reference-implementation.html`, the social card and the docs portal's theme as they are.
