// Hermes Customer Service opens the Admin page for Customer Requirements alone. Metrics, like every other tab
// there, is for Hermes Admin.
import { expect, gotoApp, test } from '../support.mjs';

test('Customer Service sees Customer Requirements but not Metrics', async ({ page }) => {
  await gotoApp(page, '/admin');

  await expect(page.locator('.mud-tab', { hasText: 'Customer Requirements' })).toBeVisible();
  for (const tab of ['Bulk Import', 'Document Catalogue', 'Test Email', 'Metrics']) {
    await expect(page.locator('.mud-tab', { hasText: tab }), tab).toHaveCount(0);
  }
});

test('Customer Service can read the User Guide', async ({ page }) => {
  await gotoApp(page, '/guide');

  await expect(page.locator('section#customers h2')).toHaveText('Setting up a customer (Customer Service)');
});
