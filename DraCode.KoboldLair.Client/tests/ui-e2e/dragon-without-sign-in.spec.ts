import { test, expect } from './fixtures.js';
import type { Page } from '@playwright/test';

// TASK-252: with the server's sign-in off (`authRequired` false in /api/config, a local run's default), the Dragon dock
// connects without a token, so a person can chat from the browser. With sign-in on, a signed-out browser still sees the
// sign-in prompt and opens no socket. /api/config and the /dragon socket are faked; no server is reached.

const dock = (page: Page) => page.locator('#route-outlet kobold-home-view kobold-dragon-dock');
const input = (page: Page) => dock(page).locator('b-chat textarea');

async function open(page: Page, authRequired: boolean): Promise<{ selects: string[]; sockets: () => number }> {
  const selects: string[] = [];
  let sockets = 0;
  await page.route('**/api/config', (route) => route.fulfill({
    json: { serverUrl: 'ws://localhost:1', authRequired, endpoints: { wyvern: '/wyvern', dragon: '/dragon' } },
  }));
  await page.routeWebSocket(/\/dragon(\?|$)/, (ws) => {
    sockets++;
    ws.onMessage((raw) => {
      const msg = JSON.parse(String(raw));
      if (msg.type !== 'select_home') return;
      selects.push(msg.type);
      ws.send(JSON.stringify({ type: 'home_selected', sessionId: 's-1', messageCount: 1 }));
      ws.send(JSON.stringify({ type: 'dragon_message', message: 'Welcome, traveler!', isReplay: true, sessionId: 's-1' }));
    });
  });
  await page.addInitScript(() => localStorage.removeItem('koboldlair_auth'));
  await page.goto('/#/');
  return { selects, sockets: () => sockets };
}

test('with sign-in off, the dock talks to Dragon without a token', async ({ page }) => {
  const dragon = await open(page, false);

  await expect(dock(page).locator('b-chat .message.assistant .bubble')).toHaveText(['Welcome, traveler!']);
  await expect(input(page)).toBeEnabled();
  expect(dragon.selects).toEqual(['select_home']);
});

test('with sign-in on, a signed-out browser is sent to sign in and opens no socket', async ({ page }) => {
  const dragon = await open(page, true);

  // the route guard (TASK-113) sends it to the sign-in page before any dock renders
  await expect(page).toHaveURL(/#\/login/);
  await page.waitForTimeout(500);
  expect(dragon.sockets()).toBe(0);
});
