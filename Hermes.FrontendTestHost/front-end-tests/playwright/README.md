# Playwright front-end tests

Local-only browser tests. Azure Pipelines doesn't run them. Modelled on SDS Finder's suite (`SDSFinder.FrontendTestHost`).

## Running the suite

Run everything with one command from the repository root:

```powershell
npm --prefix .\Hermes.FrontendTestHost install        # once
npm --prefix .\Hermes.FrontendTestHost run test:frontend:playwright
```

Playwright builds `Hermes.FrontendTestHost` into `front-end-tests/playwright/.build`. It then starts three copies of it, one per role.

The test host runs the real `Program.cs`, but with three substitutions:

- **In-memory databases:** Hermes and Common, seeded by `FrontendTestData.cs`.
- **A fake Windows user:** it carries the real AD group names, so the real authorization policies decide.
- **Dummy settings:** Syteline, EmailAPI and the document store get the settings that are validated on start. Nothing reaches them.

It refuses to start if any database is not in-memory.

| Project | Port | Fake user's group | Covers |
| --- | --- | --- | --- |
| `user` | 5321 | `Hermes Shipping` | User Guide; Admin and Metrics refused |
| `customer-service` | 5322 | `Hermes Customer Service` | Admin shows Customer Requirements but not Metrics |
| `admin` | 5323 | `Hermes Admin` | User Guide, and Admin > Metrics end to end |

The hosts stop when the run ends. They build into their own folder, so a copy of Hermes running in Visual Studio / IIS Express keeps running undisturbed.

### Choosing a browser

The browser is the installed **Microsoft Edge**, so nothing needs downloading. To use something else:

```powershell
$env:PLAYWRIGHT_CHANNEL = 'chrome'      # installed Google Chrome
$env:PLAYWRIGHT_CHANNEL = 'chromium'    # Playwright's own build; run `npx playwright install chromium` first
```

## Handy commands (from `Hermes.FrontendTestHost`)

```powershell
npx playwright test --config .\front-end-tests\playwright\playwright.config.mjs --project admin   # one project
npx playwright test --config .\front-end-tests\playwright\playwright.config.mjs -g "Metrics"      # by name
npx playwright test --config .\front-end-tests\playwright\playwright.config.mjs --headed --workers 1
npx playwright test --config .\front-end-tests\playwright\playwright.config.mjs --ui              # watch and step through
npx playwright show-report .\front-end-tests\playwright\playwright-report
```

A failed test keeps a screenshot and a trace in `test-results/`. Open the trace with `npx playwright show-trace <trace.zip>`.

Set `HERMES_FRONTEND_TEST_HOST_LOG=true` to see the hosts' console output.

## What is covered

### `shared/user-guide.spec.mjs` (user and admin)

- **Contents:** every section is present, and the contents list matches the sections.
- **Contents links:** a link jumps to its section and stays on the guide. It goes to `guide#id`, never `#id`. A bare `#id` would land on Find a Shipment once deployed under `/Hermes/`.
- **Deep links:** a link to a section opens the guide at that section.
- **Copy link:** puts the absolute link to the section on the clipboard.
- **Phone width:** the contents list moves above the guide, and nothing scrolls sideways.

### `user/admin-access.spec.mjs`

Hermes Shipping is refused the Admin page, and with it Metrics.

### `customer-service/admin-tabs.spec.mjs`

Customer Service gets Customer Requirements, but no admin-only tab, Metrics included.

### `admin/metrics.spec.mjs`

- **Shipment figures:** every shipment figure, change and breakdown matches the seed data.
- **Visit tracking:** a real visit (the guide, then the dashboard) shows up in visits, people, page views and Most-used pages.
- **Shipment pages:** `/shipment/1` and `/shipment/2` count as one page, "Shipment".
- **Controls:**
  - the date range
  - the chart/table toggle
  - the hover tooltip
  - **Export to CSV**, which checks the file's contents and that the export is counted as a feature used
  - **Copy summary**, which checks the clipboard text and that the copy is counted

## Notes for writing tests

- **Imports:** take `test`, `expect`, `fixtures` and the steps from `support.mjs`. Its `page` fails the test on any browser error, console error, failed app request or visible Blazor error bar.
- **Test data:** `fixtures.mjs` mirrors `FrontendTestData.cs`. Keep the two in sync. The seed is dated relative to today, so it always falls in the Metrics tab's default "Last 30 days".
- **Navigating:** the shared Indium Header renders no tabs outside a known environment, and the host runs as `FrontendTest`. So move between pages with `navigateInApp`, as SDS Finder's suite does. The tab list itself is checked by `ApplicationRelativeLinkTests` in `Hermes.Tests`.
- **Shared database:** each host has one in-memory database, shared by tests that run in parallel.
- **Polling:** page views are written without being awaited. Tests that depend on tracking look only for what they did themselves, and poll with `expect(...).toPass()`.
