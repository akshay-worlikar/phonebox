const { test, expect } = require('@playwright/test');

// The Hermes widget asks only on a tap: no request when it is shown, one start request and then result requests
// that the agent holds, and nothing is kept afterwards.
async function layout(page) {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.clear();
    localStorage.setItem('pb-demo-config', JSON.stringify({ night: { enabled: false }, pages: [{ id: 'test', title: 'Test', enabled: true, widgets: [
      { id: 'hm', type: 'hermes', x: 0, y: 0, w: 12, h: 6, options: { title: 'Hermes', prompts: ['Status=Give me a status', 'Off=This one is refused', 'A prompt without a label that is long'] } },
    ] }], shortcuts: [] }));
  });
  await page.goto('/panel/');
  await expect(page.locator('.hm-btn').first()).toBeVisible();
}

test('shows one button per prompt and asks nothing until a tap', async ({ page }) => {
  const errors = []; page.on('pageerror', (e) => errors.push(String(e)));
  await layout(page);
  await expect(page.locator('.hm-btn:not(.hm-stop)')).toHaveText(['Status', 'Off', 'A prompt without a label…']);
  await page.waitForTimeout(1500);
  expect(await page.evaluate(() => window.__hermesDemo ?? { asks: 0, results: 0, cancels: 0 })).toEqual({ asks: 0, results: 0, cancels: 0 });
  expect(errors).toEqual([]);
});

test('a tap asks once and shows the answer as plain text', async ({ page }) => {
  await layout(page);
  await page.locator('.hm-btn').first().click();
  await expect(page.locator('.hm-out')).toHaveText('All quiet: demo answer.');
  const c = await page.evaluate(() => window.__hermesDemo);
  expect(c.asks).toBe(1);
  expect(c.results).toBe(1);
  expect(c.cancels).toBe(0);
  await expect(page.locator('.hm-btn:not(.hm-stop)').first()).toBeEnabled();
});

test('a refusal from the agent is shown and no result is waited for', async ({ page }) => {
  await layout(page);
  await page.locator('.hm-btn').nth(1).click();
  await expect(page.locator('.hm-out')).toHaveText('Hermes is turned off in Settings › General');
  const c = await page.evaluate(() => window.__hermesDemo);
  expect(c.results).toBe(0);
});
