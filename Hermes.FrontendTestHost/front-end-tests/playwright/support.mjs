// Shared fixtures and steps for the Playwright suite. Modelled on SDS Finder's support.mjs.
import { test as base, expect } from '@playwright/test';

export { fixtures, guideSections } from './fixtures.mjs';
export { expect };

/**
 * Every test fails if the browser reports a script error, a console error or a failed request to the app, or if
 * Blazor's error bar is showing at the end. A test that expects one opts out with
 * `test.use({ allowBrowserErrors: true })`.
 */
export const test = base.extend({
  allowBrowserErrors: [false, { option: true }],

  page: async ({ page, baseURL, allowBrowserErrors }, use) => {
    const problems = [];
    page.on('pageerror', error => problems.push(`page error: ${error.message}`));
    page.on('console', message => {
      if (message.type() === 'error') {
        problems.push(`console error: ${message.text()}`);
      }
    });
    page.on('requestfailed', request => {
      if (request.url().startsWith(baseURL)) {
        problems.push(`request failed: ${request.url()} ${request.failure()?.errorText ?? ''}`);
      }
    });

    await use(page);

    if (!allowBrowserErrors && !page.isClosed()) {
      await expect(page.locator('#blazor-error-ui'), 'The Blazor error bar is showing.').toBeHidden();
      expect(problems, 'Expected no browser errors.').toEqual([]);
    }
  },
});

/** Opens an app page and waits until the Blazor circuit is up and the MudBlazor layout has rendered. */
export async function gotoApp(page, path) {
  const response = await page.goto(path.replace(/^\//, ''));
  expect(response?.status(), `Expected ${path} to return 200.`).toBe(200);
  await waitForCircuit(page);
}

/** Waits for Blazor to start and the layout to render, after a navigation or reload. */
export async function waitForCircuit(page) {
  await page.waitForFunction(() => Boolean(window.Blazor) && document.querySelector('.mud-layout'));
  // Prerendered markup is visible before the circuit connects, and clicks before then do nothing.
  await page.waitForFunction(() => document.querySelector('.mud-layout') && !document.querySelector('.components-reconnect-show'));
  await page.waitForTimeout(250);
}

/**
 * Moves to another page inside the running circuit, as a header tab would. The shared Indium Header renders no
 * tabs outside a known environment, and the test host runs as "FrontendTest", so the tabs cannot be clicked here
 * (SDS Finder's suite does the same); the tab list itself is covered by ApplicationRelativeLinkTests.
 */
export async function navigateInApp(page, path) {
  await page.evaluate(target => window.Blazor.navigateTo(target), path.replace(/^\//, ''));
}

/** Opens Admin > Metrics and waits for the figures. */
export async function openMetrics(page) {
  await gotoApp(page, '/admin');
  await page.locator('.mud-tab', { hasText: 'Metrics' }).click();
  await expect(page.locator('.metrics-tile').first()).toBeVisible();
}

/** A headline figure's tile, by its label. */
export const tile = (page, label) =>
  page.locator('.metrics-tile').filter({ has: page.locator('.tile-label', { hasText: new RegExp(`^${escape(label)}$`) }) });

/** A chart or breakdown card, by its title. */
export const card = (page, title) =>
  page.locator('.metrics-card').filter({ has: page.locator('.card-title', { hasText: new RegExp(`^${escape(title)}$`) }) });

/** A breakdown row's [name, count, people], as shown. */
export async function cardRows(page, title) {
  return await card(page, title).locator('tbody tr').evaluateAll(trs =>
    trs.map(tr => Array.from(tr.querySelectorAll('td')).map(td => td.querySelector('div')?.textContent.trim() ?? td.textContent.trim())));
}

/** MudBlazor popovers leave a full-page overlay until the user clicks away. */
export async function dismissOverlays(page) {
  const overlay = page.locator('.mud-overlay');
  for (let attempt = 0; attempt < 5 && await overlay.count() > 0; attempt++) {
    await overlay.first().click({ timeout: 2000 }).catch(() => {});
  }

  await expect(overlay).toHaveCount(0);
}

function escape(text) {
  return text.replace(/[.*+?^${}()|[\]\\]/g, '\\$&');
}
