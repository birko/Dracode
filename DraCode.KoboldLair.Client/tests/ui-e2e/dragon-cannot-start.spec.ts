import { test, expect } from './fixtures.js';
import type { Page } from '@playwright/test';

// TASK-256: when Dragon cannot start on the server (no provider), the server sends an `error` of type `configuration`
// and closes the socket. Seen live: the dock reconnected in a loop, showed only "reconnecting…", and threw "WebSocket is
// not open" from a resume that settled after the socket had closed. Now it stops, says why, and sends nothing on a
// closed socket. /api/config and the /dragon socket are faked; no server is reached.

const dock = (page: Page) => page.locator('#route-outlet kobold-home-view kobold-dragon-dock');
const REASON = "Dragon could not start: No provider for agent type 'dragon': 'zai' is not configured.";

async function open(page: Page, firstSessionWorks: boolean): Promise<{ sockets: () => number; errors: string[] }> {
  const errors: string[] = [];
  page.on('pageerror', (e) => errors.push(e.message));
  let sockets = 0;
  await page.route('**/api/config', (route) => route.fulfill({
    json: { serverUrl: 'ws://localhost:1', authRequired: false, endpoints: { wyvern: '/wyvern', dragon: '/dragon' } },
  }));
  await page.routeWebSocket(/\/dragon(\?|$)/, (ws) => {
    sockets++;
    if (firstSessionWorks && sockets === 1) {
      // A session that starts, then drops: the dock reconnects with its session id and waits for the resume
      ws.onMessage((raw) => {
        if (JSON.parse(String(raw)).type !== 'select_home') return;
        ws.send(JSON.stringify({ type: 'home_selected', sessionId: 's-1', messageCount: 0 }));
        setTimeout(() => ws.close(), 100);
      });
      return;
    }
    // As the server does when it cannot create Dragon's agents: the reason, then the close
    ws.send(JSON.stringify({ type: 'error', errorType: 'configuration', sessionId: 's-1', message: REASON }));
    setTimeout(() => ws.close(), 50);
  });
  await page.addInitScript(() => localStorage.removeItem('koboldlair_auth'));
  await page.goto('/#/');
  return { sockets: () => sockets, errors };
}

test('Dragon that cannot start says why and stops reconnecting', async ({ page }) => {
  const dragon = await open(page, false);

  await expect(dock(page).locator('b-chat .status')).toHaveText(REASON);
  await expect(dock(page).locator('.conn')).toHaveText('not started');
  await expect(dock(page).locator('b-chat textarea')).toBeDisabled();
  await page.waitForTimeout(3000); // past the 2s reconnect delay
  expect(dragon.sockets()).toBe(1);
  expect(dragon.errors).toEqual([]);
});

test('a resume that cannot be answered after the socket closed sends nothing on it', async ({ page }) => {
  const dragon = await open(page, true);

  await expect(dock(page).locator('b-chat .status')).toHaveText(REASON, { timeout: 10000 });
  await page.waitForTimeout(2000); // past the 1.5s resume wait
  expect(dragon.errors.filter((e) => e.includes('WebSocket is not open'))).toEqual([]);
  expect(dragon.errors).toEqual([]);
});
