import { test, expect } from './fixtures.js';
import type { Page } from '@playwright/test';

// TASK-276: on a wide screen (1600px and up) the workspace and the home page use the window's width instead of Birko's
// centred 100rem column, Dragon rests at 30% of the workspace (360–1000px) unless the person dragged a width, and
// reading pages (Settings) keep the centred cap. Below 1600px nothing changes. REST stubbed; Dragon's socket held open.

const WIDE = { width: 3440, height: 1440 };
const DESKTOP = { width: 1400, height: 900 };

const workspace = (page: Page) => page.locator('#route-outlet kobold-project-workspace');
const home = (page: Page) => page.locator('#route-outlet kobold-home-view');
const rect = (page: Page, locator: ReturnType<Page['locator']>) =>
  locator.evaluate((el) => { const r = el.getBoundingClientRect(); return { left: r.left, right: r.right, width: r.width }; });
const viewportWidth = (page: Page) => page.evaluate(() => document.documentElement.clientWidth);

async function serve(page: Page): Promise<void> {
  await page.addInitScript(() => localStorage.setItem('koboldlair_auth', JSON.stringify({ token: 'test-token' })));
  await page.routeWebSocket(/\/dragon(\?|$)/, () => {});
  await page.route(/\/api\/v1\/(projects|tasks)(\/|\?|$)/, (route) => {
    const path = new URL(route.request().url()).pathname;
    const project = { id: 'p-1', name: 'Shop', ownerId: 'u-1', status: 'InProgress', executionState: 'Running', createdAt: '2026-12-14T10:00:00Z' };
    if (path.endsWith('/projects')) return route.fulfill({ json: [{ ...project, tasks: { total: 1, done: 0, inProgress: 0, failed: 0 } }] });
    if (path.endsWith('/specification')) return route.fulfill({ json: { name: 'p-1', content: '# Spec', version: 1 } });
    if (path.endsWith('/features')) return route.fulfill({ json: [] });
    if (path.endsWith('/tasks')) {
      return route.fulfill({ json: [{ id: 't-1', task: 'Create check.py that prints python works for the verification step', status: 'Unassigned',
        priority: 'Normal', assignedAgent: null, errorMessage: null, projectId: 'p-1', featureId: null, commitFailed: false }] });
    }
    return route.fulfill({ json: project });
  });
}

/** The page's content box spans the window: no empty band on either side wider than the shell's padding. */
async function expectFills(page: Page, locator: ReturnType<Page['locator']>): Promise<void> {
  const vw = await viewportWidth(page);
  await expect.poll(async () => (await rect(page, locator)).width).toBeGreaterThan(vw - 100);
}

const dragonWidth = (page: Page) => workspace(page).locator('aside.dock').evaluate((el) => Math.round(el.getBoundingClientRect().width));
const columnWidth = (page: Page) => workspace(page).locator('b-kanban .column').first().evaluate((el) => el.getBoundingClientRect().width);

test('on a wide screen the workspace fills the window, Dragon rests at 1000px and the board\'s columns widen', async ({ page }) => {
  await serve(page);
  await page.setViewportSize(DESKTOP);
  await page.goto('/#/projects/p-1/board');
  await expect(workspace(page).locator('b-kanban .card')).toHaveCount(1);
  const narrowColumn = await columnWidth(page);
  expect(await dragonWidth(page)).toBe(360);

  await page.setViewportSize(WIDE);
  await expectFills(page, workspace(page));
  await expect.poll(() => dragonWidth(page)).toBe(1000);
  await expect.poll(() => columnWidth(page)).toBeGreaterThan(narrowColumn * 1.5);
  // The dock fits its column: its border overflowed it by 2px, and the column scrolled, a scrollbar beside the chat
  const overflow = () => workspace(page).locator('b-split-panel').evaluate((el) => {
    const detail = el.shadowRoot!.querySelector('.detail')!;
    return detail.scrollHeight - detail.clientHeight;
  });
  await expect.poll(overflow).toBe(0);
});

test('a width the person dragged is kept on a wide screen', async ({ page }) => {
  await serve(page);
  // The current layout lives on the server: answer it with a width the person dragged
  await page.route(/\/api\/v1\/layouts\/current$/, (route) => route.request().method() === 'GET'
    ? route.fulfill({ json: { layout: { splits: { workspace: { master: '1fr', detail: '500px' } } } } })
    : route.fulfill({ status: 204, body: '' }));
  await page.setViewportSize(WIDE);
  await page.goto('/#/projects/p-1/spec');
  await expect.poll(() => dragonWidth(page)).toBe(500);
});

test('on a wide screen the home page fills the window and Dragon\'s column widens to 1000px', async ({ page }) => {
  await serve(page);
  await page.setViewportSize(WIDE);
  await page.goto('/#/');
  await expect(home(page).locator('.project-card')).toHaveCount(1);
  await expectFills(page, home(page));
  await expect.poll(() => home(page).locator('aside.dock').evaluate((el) => Math.round(el.getBoundingClientRect().width))).toBe(1000);
});

test('below 1600px the page keeps its centred column and Dragon its 360px', async ({ page }) => {
  await serve(page);
  await page.setViewportSize({ width: 1599, height: 900 });
  await page.goto('/#/projects/p-1/spec');
  await expect.poll(() => dragonWidth(page)).toBe(360);
  await page.goto('/#/');
  await expect(home(page).locator('.project-card')).toHaveCount(1);
  await expect.poll(() => home(page).locator('aside.dock').evaluate((el) => Math.round(el.getBoundingClientRect().width))).toBe(360);
});

test('Settings keeps its line-length cap on a wide screen, centred', async ({ page }) => {
  await serve(page);
  await page.route(/\/api\/v1\/settings\/capabilities$/, (route) => route.fulfill({ json: { providers: false, budgets: false, keys: true } }));
  await page.setViewportSize(WIDE);
  await page.goto('/#/settings');
  const settings = page.locator('#route-outlet kobold-settings-view');
  await expect(settings).toBeVisible();
  const vw = await viewportWidth(page);
  const box = await rect(page, settings);
  expect(box.width).toBeLessThan(vw / 2);
  expect(Math.abs(box.left - (vw - box.right))).toBeLessThan(40); // centred
});
