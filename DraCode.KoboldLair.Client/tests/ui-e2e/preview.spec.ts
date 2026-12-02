import { test, expect } from './fixtures.js';
import type { Page, Route } from '@playwright/test';

// TASK-143: the workspace's Preview (FEATURE-026 D23). Unpublished, "Publish preview" opens a panel with the suggested
// folder and Publish (POST …/preview { folder }); published, a link opens the preview in a new tab and Manage offers
// Copy link, Republish, Unpublish, and Keep once the 30-day reminder is out; a refusal says why; a server without
// previews says so and offers nothing; a phone shows the link only. REST stubbed; the docked Dragon's socket held open.

type Preview = {
  configured: boolean; published: boolean; url?: string | null; folder?: string | null; publishedAt?: string | null;
  bytes?: number | null; files?: number | null; reminded?: boolean; suggestedFolder?: string | null;
};
type Served = { posts: Array<{ folder?: string | null }>; deletes: number; keeps: number };

const URL_ = 'https://shop-ab12cd.preview.example/';

async function serve(page: Page, initial: Preview, publishStatus = 200): Promise<Served> {
  const served: Served = { posts: [], deletes: 0, keeps: 0 };
  let preview = initial;
  await page.addInitScript(() => localStorage.setItem('koboldlair_auth', JSON.stringify({ token: 'test-token' })));
  await page.routeWebSocket(/\/dragon(\?|$)/, () => {});
  await page.route(/\/api\/v1\/(projects|tasks)(\/|\?|$)/, (route: Route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path.endsWith('/preview/keep')) {
      served.keeps++;
      preview = { ...preview, reminded: false };
      return route.fulfill({ json: preview });
    }
    if (path.endsWith('/preview')) {
      if (request.method() === 'POST') {
        served.posts.push(request.postDataJSON() as { folder?: string | null });
        if (publishStatus !== 200) return route.fulfill({ status: publishStatus, json: { error: "'secret' holds no index.html, so there is nothing to open." } });
        preview = { configured: true, published: true, url: URL_, folder: 'dist', publishedAt: '2026-12-02T10:00:00Z', bytes: 2048, files: 3 };
        return route.fulfill({ json: { url: URL_, message: 'Published.', skipped: ['.env'], preview } });
      }
      if (request.method() === 'DELETE') {
        served.deletes++;
        preview = { configured: true, published: false, suggestedFolder: 'dist' };
        return route.fulfill({ status: 204 });
      }
      return route.fulfill({ json: preview });
    }
    return route.fulfill({ json: { id: 'p-1', name: 'Shop', ownerId: 'u-1', status: 'InProgress', executionState: 'Running',
      lifecycleEnabled: false, lifecycleCommits: false, createdAt: '2026-11-20T10:00:00Z' } });
  });
  return served;
}

const control = (page: Page) => page.locator('#route-outlet kobold-preview-link');
const button = (page: Page, name: string) => control(page).locator(`b-button.${name}`);

test('publishing from the suggested folder shows the link, and what was left out', async ({ page }) => {
  const served = await serve(page, { configured: true, published: false, suggestedFolder: 'dist' });
  await page.goto('/#/projects/p-1/spec');

  await button(page, 'manage').click();
  await expect(control(page).locator('input.folder')).toHaveValue('dist');
  await button(page, 'publish').click();

  await expect(control(page).locator('a.open')).toHaveAttribute('href', URL_);
  await expect(control(page).locator('a.open')).toHaveAttribute('target', '_blank');
  await expect(control(page).locator('a.open')).toHaveAttribute('rel', /noopener/);
  await expect(control(page).locator('.message')).toContainText('Left out: .env');
  expect(served.posts).toEqual([{ folder: 'dist' }]);
});

test('a refused folder says why and publishes nothing', async ({ page }) => {
  await serve(page, { configured: true, published: false, suggestedFolder: 'dist' }, 422);
  await page.goto('/#/projects/p-1/spec');

  await button(page, 'manage').click();
  await control(page).locator('input.folder').fill('secret');
  await button(page, 'publish').click();

  await expect(control(page).locator('.message.error')).toContainText('holds no index.html');
  await expect(control(page).locator('a.open')).toHaveCount(0);
});

test('a published preview is managed: copy, keep after the reminder, unpublish', async ({ page, context }) => {
  await context.grantPermissions(['clipboard-read', 'clipboard-write']);
  const served = await serve(page, { configured: true, published: true, url: URL_, folder: 'dist',
    publishedAt: '2026-11-01T10:00:00Z', bytes: 4096, files: 5, reminded: true });
  await page.goto('/#/projects/p-1/spec');

  await button(page, 'manage').click();
  await expect(control(page).locator('.url')).toHaveText(URL_);
  await expect(control(page).locator('.reminded')).toContainText('30 days');

  await button(page, 'copy').click();
  expect(await page.evaluate(() => navigator.clipboard.readText())).toBe(URL_);

  await button(page, 'keep').click();
  await expect(control(page).locator('.reminded')).toHaveCount(0);
  expect(served.keeps).toBe(1);

  await button(page, 'unpublish').click();
  await expect(control(page).locator('a.open')).toHaveCount(0);
  expect(served.deletes).toBe(1);
});

test('a server without previews says so and offers nothing', async ({ page }) => {
  await serve(page, { configured: false, published: false });
  await page.goto('/#/projects/p-1/spec');

  await expect(control(page).locator('.off')).toContainText('not set up');
  await expect(control(page).locator('b-button')).toHaveCount(0);
});

test.describe('on a phone', () => {
  test.use({ viewport: { width: 375, height: 740 } });

  test('only the link is shown', async ({ page }) => {
    await serve(page, { configured: true, published: true, url: URL_, folder: 'dist', publishedAt: '2026-12-02T10:00:00Z', bytes: 1, files: 1 });
    await page.goto('/#/projects/p-1/board');

    await expect(control(page).locator('a.open')).toHaveAttribute('href', URL_);
    await expect(control(page).locator('b-button')).toHaveCount(0);
  });
});
