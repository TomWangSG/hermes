// The User Guide (/guide), for every role: it is open to the User policy, which all Hermes groups hold.
import { expect, gotoApp, guideSections, navigateInApp, test, waitForCircuit } from '../support.mjs';

test.describe('User Guide', () => {
  test('opens from another page, with every section and a contents entry for each', async ({ page }) => {
    await gotoApp(page, '/');
    await navigateInApp(page, 'guide');

    await expect(page).toHaveURL(/\/guide$/);
    await expect(page).toHaveTitle('User Guide — Hermes');

    const contents = page.getByRole('navigation', { name: 'Guide contents' }).getByRole('link');
    await expect(contents).toHaveText(guideSections.map(([, title]) => title));

    for (const [id, title] of guideSections) {
      await expect(page.locator(`section#${id} h2`), title).toHaveText(title);
    }
  });

  test('a contents link jumps to its section and stays on the guide', async ({ page }) => {
    await gotoApp(page, '/guide');

    await page.getByRole('navigation', { name: 'Guide contents' })
      .getByRole('link', { name: 'Sending to the customer', exact: true }).click();

    // "guide#sending", not "#sending": a bare fragment resolves against the base href and, deployed under
    // /Hermes/, would land on Find a Shipment instead.
    await expect(page).toHaveURL(/\/guide#sending$/);
    await expect(page.locator('section#sending h2')).toBeInViewport();
    await expect(page.getByRole('heading', { name: 'Who can see and do what' })).not.toBeInViewport();
  });

  test('a link to a section opens the guide at that section', async ({ page }) => {
    await gotoApp(page, '/guide#piyovi');

    await expect(page.locator('section#piyovi h2')).toBeInViewport();
  });

  test('Copy link puts a link to the section on the clipboard', async ({ page, baseURL }) => {
    await gotoApp(page, '/guide');

    const section = page.locator('section#not-required');
    await section.locator('h2').hover();
    await section.getByRole('button', { name: 'Copy link to "When a document isn\'t needed"' }).click();

    await expect(page.getByText('Link to "When a document isn\'t needed" copied.')).toBeVisible();
    expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(`${baseURL}guide#not-required`);
  });

  test('search keeps only the sections whose text holds every word typed', async ({ page }) => {
    await gotoApp(page, '/guide');
    await waitForCircuit(page);

    const search = page.getByPlaceholder('Search the guide...');
    const contents = page.getByRole('navigation', { name: 'Guide contents' }).getByRole('link');

    // "Bulk Import" is written in the body of these three sections, and in none of their titles.
    await search.fill('bulk IMPORT');
    await expect(contents).toHaveText(
      ['Who can see and do what', 'Importing many customers at once (admins)', 'Administration (admins)']);
    await expect(page.locator('section#access')).toBeVisible();
    await expect(page.locator('section#piyovi')).toHaveCount(0);

    await search.fill('zzqx nothing');
    await expect(page.getByText('Nothing in the guide matches "zzqx nothing".')).toBeVisible();
    await expect(contents).toHaveCount(0);

    await search.fill('');
    await expect(contents).toHaveText(guideSections.map(([, title]) => title));
  });

  test('reads at phone width without scrolling sideways', async ({ page }) => {
    await page.setViewportSize({ width: 390, height: 844 });
    await gotoApp(page, '/guide');
    await waitForCircuit(page);

    const contents = page.getByRole('navigation', { name: 'Guide contents' });
    const article = page.locator('section#overview');
    // The contents list moves above the guide rather than squeezing in beside it.
    expect((await contents.boundingBox()).y).toBeLessThan((await article.boundingBox()).y);
    expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true);
  });
});
