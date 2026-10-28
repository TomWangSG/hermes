// Admin > Metrics, and the tracking behind it (UsageEvent), through the real app. Page views are written without
// being awaited, so figures that depend on them are polled for rather than read once. Other tests share the
// host's database, so those look only for what they did themselves (a page, ">= 1").
import fs from 'node:fs/promises';
import { card, cardRows, dismissOverlays, expect, fixtures, gotoApp, navigateInApp, openMetrics, test, tile } from '../support.mjs';

const tileValue = (page, label) => tile(page, label).locator('.tile-value');

test.describe('Metrics tab', () => {
  test('shows the shipment figures from the shipment tables', async ({ page }) => {
    await openMetrics(page);

    await expect(page.locator('.section-title')).toContainText(['Usage', 'Shipments', 'Over time', 'Breakdown']);

    await expect(tileValue(page, 'Shipments opened')).toHaveText(String(fixtures.shipmentsOpened));
    await expect(tileValue(page, 'Shipments sent to customers')).toHaveText(String(fixtures.shipmentsSent));
    await expect(tileValue(page, 'Documents attached')).toHaveText(String(fixtures.documentsAttached));
    await expect(tileValue(page, 'Documents pulled from Piyovi')).toHaveText(String(fixtures.documentsFromPiyovi));
    await expect(tileValue(page, 'Documents marked not required')).toHaveText(String(fixtures.documentsNotRequired));
    await expect(tileValue(page, 'Emails delivered')).toHaveText(fixtures.emailsDelivered);
    await expect(tileValue(page, 'Average time from opening a shipment to sending it')).toHaveText(fixtures.timeToSend);

    // Nothing was seeded in the previous 30 days, so every count is up from zero.
    await expect(tile(page, 'Shipments opened')).toContainText('Up from 0 vs previous 30 days');

    const asMap = rows => Object.fromEntries(rows.map(([name, count]) => [name, Number(count)]));
    expect(asMap(await cardRows(page, 'Shipments opened by site'))).toEqual(fixtures.bySite);
    expect(asMap(await cardRows(page, 'Shipments opened by customer'))).toEqual(fixtures.byCustomer);
    expect(asMap(await cardRows(page, 'Documents attached by type'))).toEqual(fixtures.byDocument);

    await expect(page.getByText(/Showing \w{3} \d{1,2}, \d{4} – \w{3} \d{1,2}, \d{4}\./)).toBeVisible();
  });

  test('pages a person opens show up as visits and page views', async ({ page }) => {
    // A visit of its own: the guide, then the dashboard, then Metrics.
    // The second page is reached inside the circuit, which is how MainLayout sees a navigation.
    await gotoApp(page, '/guide');
    await navigateInApp(page, 'dashboard');
    await expect(page).toHaveURL(/\/dashboard$/);

    await expect(async () => {
      await openMetrics(page);
      const pages = (await cardRows(page, 'Most-used pages')).map(([name]) => name);
      expect(pages).toEqual(expect.arrayContaining(['User Guide', 'Dashboard', 'Admin']));
    }).toPass({ timeout: 30_000 });

    expect(Number(await tileValue(page, 'Visits').innerText())).toBeGreaterThanOrEqual(1);
    expect(Number(await tileValue(page, 'People who used Hermes').innerText())).toBeGreaterThanOrEqual(1);
    expect(Number(await tileValue(page, 'Page views').innerText())).toBeGreaterThanOrEqual(3);
    await expect(page.getByText(/Visit tracking began on/)).toBeVisible();
  });

  test('a shipment page is counted as one page, not one per shipment', async ({ page }) => {
    await gotoApp(page, '/shipment/1');
    await gotoApp(page, '/shipment/2');

    await expect(async () => {
      await openMetrics(page);
      const pages = (await cardRows(page, 'Most-used pages')).map(([name]) => name);
      expect(pages).toContain('Shipment');
      expect(pages.some(name => /\d/.test(name)), `No page should carry an id: ${pages}`).toBe(false);
    }).toPass({ timeout: 30_000 });
  });

  test('the date range changes the period', async ({ page }) => {
    await openMetrics(page);

    await page.locator('.metrics-range').click();
    await page.locator('.mud-popover-open .mud-list-item', { hasText: 'Last 7 days' }).click();
    await dismissOverlays(page);

    await expect(tile(page, 'Shipments opened')).toContainText('vs previous 7 days');
    await expect(card(page, 'Visits').locator('.band')).toHaveCount(7);
  });

  test('a chart can be read as a table, and back', async ({ page }) => {
    await openMetrics(page);
    const chart = card(page, 'Shipments opened');

    await chart.getByRole('button', { name: 'Show table' }).click();
    await expect(chart.locator('table.values tbody tr')).toHaveCount(30);
    const opened = await chart.locator('table.values tbody tr td:nth-child(2)').allInnerTexts();
    expect(opened.reduce((sum, n) => sum + Number(n), 0)).toBe(fixtures.shipmentsOpened);

    await chart.getByRole('button', { name: 'Show chart' }).click();
    await expect(chart.locator('.band')).toHaveCount(30);
  });

  test('hovering a column shows its value', async ({ page }) => {
    await openMetrics(page);
    const chart = card(page, 'Shipments opened');
    // The tallest column is a day with a shipment; its tooltip says how many.
    const band = chart.locator('.band').filter({ has: page.locator('.column') }).first();

    await band.hover();
    await expect(band.locator('.tip')).toBeVisible();
    await expect(band.locator('.tip')).toContainText(/\d+ shipments opened/);
  });

  test('Export to CSV downloads the figures and is counted as a feature used', async ({ page }) => {
    await openMetrics(page);

    const [download] = await Promise.all([
      page.waitForEvent('download'),
      page.getByRole('button', { name: 'Export to CSV' }).click(),
    ]);

    expect(download.suggestedFilename()).toMatch(/^hermes-metrics-\d{4}-\d{2}-\d{2}-to-\d{4}-\d{2}-\d{2}\.csv$/);
    const csv = (await fs.readFile(await download.path(), 'utf8')).replace(/^﻿/, '');
    const lines = csv.split(/\r?\n/);
    expect(lines[0]).toBe('Metric,This period,Previous period,Change');
    expect(lines).toContain(`Shipments opened,${fixtures.shipmentsOpened},0,Up from 0`);
    expect(lines).toContain('Site,Shipments opened,People');
    expect(lines).toContain(`ECD,${fixtures.bySite.ECD},1`);

    await expect(async () => {
      await openMetrics(page);
      expect((await cardRows(page, 'Features used')).map(([name]) => name)).toContain('Export metrics');
    }).toPass({ timeout: 30_000 });
  });

  test('Copy summary puts a plain-text summary on the clipboard and is counted', async ({ page }) => {
    await openMetrics(page);

    await page.getByRole('button', { name: 'Copy summary' }).click();
    await expect(page.getByText('Summary copied. Paste it into an email or report.')).toBeVisible();

    const summary = await page.evaluate(() => navigator.clipboard.readText());
    expect(summary).toMatch(/^Hermes: \w{3} \d{1,2}, \d{4} – \w{3} \d{1,2}, \d{4} \(compared with the previous 30 days\)/);
    expect(summary).toContain(`• Shipments opened: ${fixtures.shipmentsOpened}, up from 0`);
    expect(summary).toContain('Most shipments by site: ECD (3), BPD (1)');

    await expect(async () => {
      await openMetrics(page);
      expect((await cardRows(page, 'Features used')).map(([name]) => name)).toContain('Copy metrics summary');
    }).toPass({ timeout: 30_000 });
  });
});
