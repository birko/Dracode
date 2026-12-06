import { test, expect } from './fixtures.js';
import type { Page, WebSocketRoute } from '@playwright/test';

// TASK-250: while Dragon answers, the dock's empty chat offers Stop (b-chat's busy mode, Birko TASK-1071). A click sends
// stop_reply; the stopped turn reads as a note with the receipt of what ran; a message typed meanwhile is still sent (it
// waits, TASK-187); and a timed-out turn shows its receipt too. The /dragon socket is a fake server.

const dock = (page: Page) => page.locator('#route-outlet kobold-home-view kobold-dragon-dock');
const input = (page: Page) => dock(page).locator('b-chat textarea');
const button = (page: Page) => dock(page).locator('b-chat #send-btn');
const assistant = (page: Page) => dock(page).locator('b-chat .message.assistant .bubble');

class FakeDragon {
  readonly received: Array<Record<string, any>> = [];
  ws: WebSocketRoute | null = null;

  async install(page: Page): Promise<void> {
    await page.routeWebSocket(/\/dragon(\?|$)/, (ws) => {
      this.ws = ws;
      ws.onMessage((raw) => {
        const msg = JSON.parse(String(raw));
        if (msg.type === 'ping') return;
        this.received.push(msg);
        if (msg.type === 'select_home') {
          this.send({ type: 'home_selected', sessionId: 's-1', messageCount: 1 });
          this.send({ type: 'dragon_message', message: 'Welcome back', isReplay: true, sessionId: 's-1' });
        }
        // A message is never answered on its own: the test decides how its reply ends
        if (msg.type === 'message') this.send({ type: 'dragon_status', statusType: 'thinking', message: 'Processing your request...' });
      });
    });
  }

  send(msg: Record<string, unknown>): void {
    this.ws?.send(JSON.stringify({ timestamp: '2026-12-06T10:00:00Z', ...msg }));
  }

  sent(type: string): Array<Record<string, any>> {
    return this.received.filter((m) => m.type === type);
  }
}

async function open(page: Page): Promise<FakeDragon> {
  const dragon = new FakeDragon();
  await dragon.install(page);
  await page.addInitScript(() => localStorage.setItem('koboldlair_auth', JSON.stringify({ token: 'test-token' })));
  await page.route(/\/api\/v1\/projects(\/|\?|$)/, (route) => route.fulfill({ json: [] }));
  await page.goto('/#/');
  await expect(assistant(page)).toHaveText(['Welcome back']);
  return dragon;
}

test('while Dragon answers, Stop ends the reply, which reads as a note with its receipt', async ({ page }) => {
  const dragon = await open(page);
  await expect(button(page)).toHaveAccessibleName('Send');

  await input(page).fill('Start a long delegation');
  await input(page).press('Enter');
  await expect(button(page)).toHaveAccessibleName('Stop');

  await button(page).click();
  await expect.poll(() => dragon.sent('stop_reply').length).toBe(1);

  dragon.send({ type: 'dragon_message', message: 'Stopped by you before answering.', stopped: true,
    receipt: { summary: 'Changed: Sage updated the specification.', changes: ['Sage updated the specification'], failed: [] } });
  dragon.send({ type: 'dragon_status', statusType: 'complete', message: 'Stopped' });

  const note = assistant(page).last();
  await expect(note.locator('em')).toHaveText('Stopped by you before answering.');
  await expect(note.locator('.receipt')).toHaveText('Changed: Sage updated the specification.');
  await expect(button(page)).toHaveAccessibleName('Send');
  expect(dragon.sent('message').map((m) => m.message)).toEqual(['Start a long delegation']);
});

test('typing while Dragon answers still sends: the button is Send again and the message waits', async ({ page }) => {
  const dragon = await open(page);
  await input(page).fill('First');
  await input(page).press('Enter');
  await expect(button(page)).toHaveAccessibleName('Stop');

  await input(page).fill('Second');
  await expect(button(page)).toHaveAccessibleName('Send');
  await button(page).click();

  await expect.poll(() => dragon.sent('message').map((m) => m.message)).toEqual(['First', 'Second']);
  expect(dragon.sent('stop_reply')).toEqual([]);
});

test('a reply past its time limit shows the receipt of what ran', async ({ page }) => {
  const dragon = await open(page);
  await input(page).fill('Start a long delegation');
  await input(page).press('Enter');

  dragon.send({ type: 'error', errorType: 'timeout', message: "Dragon's reply ran past its time limit (10 min) and was stopped.",
    receipt: { summary: 'Nothing was changed.', changes: [], failed: [] } });
  dragon.send({ type: 'dragon_status', statusType: 'error', message: 'Error' });

  await expect(dock(page).locator('b-chat .message.system').last()).toContainText('Nothing was changed.');
  await expect(button(page)).toHaveAccessibleName('Send');
});
