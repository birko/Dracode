import { test, expect } from './fixtures.js';

// TASK-280: the shell (and with it the header's bell and "needs you" pill) is defined only after the client host's
// /api/config is read. Before, the header's first requests went to the built-in default server (localhost:57087), the
// person's token with them, and the bell stayed empty until its next 15 s poll. Here /api/config names the page's own
// origin as the server (same origin, so the stubs need no CORS), which is not the default.

test('the header asks the configured server, never the default one, and the bell fills at load', async ({ page }) => {
  const toDefault: string[] = [];
  const toConfigured: string[] = [];
  page.on('request', (request) => {
    const url = request.url();
    if (url.startsWith('http://localhost:57087/') || url.startsWith('ws://localhost:57087/')) toDefault.push(url);
    else if (/\/api\/v1\/(needs-you|notifications)/.test(url)) toConfigured.push(new URL(url).pathname);
  });
  await page.addInitScript(() => localStorage.setItem('koboldlair_auth', JSON.stringify({ token: 'test-token' })));
  await page.route('**/api/config', async (route) => {
    // A slow host config: the header must wait for it rather than ask the default server meanwhile
    await new Promise((resolve) => setTimeout(resolve, 500));
    await route.fulfill({ json: { serverUrl: new URL(page.url()).origin, authRequired: false } });
  });
  await page.routeWebSocket(/\/dragon(\?|$)/, () => {});
  await page.route(/\/api\/v1\//, (route) => {
    const path = new URL(route.request().url()).pathname;
    if (path.endsWith('/notifications')) {
      return route.fulfill({ json: [{ id: 'n-1', projectId: 'p-1', projectName: 'waver', type: 'escalation', message: 'Task stalled',
        createdAt: new Date().toISOString(), read: false, metadata: {}, readAt: null }] });
    }
    if (path.endsWith('/needs-you')) return route.fulfill({ json: { items: [], total: 0 } });
    if (path.endsWith('/projects')) return route.fulfill({ json: [] });
    return route.fulfill({ json: {} });
  });

  // Registered last, so it wins over the stub above (Playwright tries the newest route first)
  await page.route(/localhost:57087/, (route) => route.abort());

  await page.goto('/#/');

  // The bell shows the notification at load: well before its 15 s poll
  await expect(page.locator('kobold-lair-shell kobold-notification-bell .count')).toHaveText('1', { timeout: 5000 });
  expect(toConfigured).toContain('/api/v1/notifications');
  expect(toConfigured).toContain('/api/v1/needs-you');
  expect(toDefault).toEqual([]);
});
