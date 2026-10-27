// Hermes Shipping holds the User and Shipping policies but not CustomerService, so the Admin page - and with it
// Metrics - is refused. The header still shows the Admin tab (the shared Header cannot hide tabs per policy);
// the page itself is the boundary.
import { expect, gotoApp, test } from '../support.mjs';

test('Admin, and with it Metrics, is refused without an admin or Customer Service group', async ({ page }) => {
  await gotoApp(page, '/admin');

  await expect(page.getByText('You do not have access to this screen.')).toBeVisible();
  await expect(page.locator('.mud-tab', { hasText: 'Metrics' })).toHaveCount(0);
  await expect(page.locator('.metrics-tile')).toHaveCount(0);
});
