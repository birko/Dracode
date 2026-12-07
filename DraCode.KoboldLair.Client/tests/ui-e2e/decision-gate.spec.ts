import { test, expect } from './fixtures.js';
import type { Page, Route } from '@playwright/test';

// TASK-023: the Settings tab's decision gate. Each knob is a select whose first option follows the server default; a
// change sends just that knob (null to follow the default again) through PATCH …/decision-gate; a refusal puts the
// select back and says why. REST stubbed; the docked Dragon's socket held open.

type Knobs = Record<string, string | number | boolean | null>;
const EMPTY: Knobs = { personDecidesFromPriority: null, personDecidesBelowConfidence: null, allowAskHuman: null, maxQuestionsPerTask: null, decisionTimeoutMinutes: null,
  planRevisionApproval: null, taskRefinementApproval: null };
const SERVER: Knobs = { ...EMPTY, personDecidesFromPriority: 'High', decisionTimeoutMinutes: 60 };

async function serve(page: Page, patchStatus = 200): Promise<{ patches: Knobs[] }> {
  const served = { patches: [] as Knobs[] };
  let overrides: Knobs = { ...EMPTY };
  const gate = () => ({ projectId: 'p-1', overrides, serverDefault: SERVER,
    effective: Object.fromEntries(Object.keys(EMPTY).map((k) => [k, overrides[k] ?? SERVER[k]])) });
  await page.addInitScript(() => localStorage.setItem('koboldlair_auth', JSON.stringify({ token: 'test-token' })));
  await page.routeWebSocket(/\/dragon(\?|$)/, () => {});
  await page.route(/\/api\/v1\/(projects|tasks)(\/|\?|$)/, (route: Route) => {
    const request = route.request();
    const path = new URL(request.url()).pathname;
    if (path.endsWith('/decision-gate')) {
      if (request.method() === 'PATCH') {
        const body = request.postDataJSON() as Knobs;
        served.patches.push(body);
        if (patchStatus !== 200) return route.fulfill({ status: patchStatus, json: { error: 'no' } });
        overrides = { ...overrides, ...body };
      }
      return route.fulfill({ json: gate() });
    }
    return route.fulfill({ json: { id: 'p-1', name: 'Shop', ownerId: 'u-1', status: 'InProgress', executionState: 'Running',
      lifecycleEnabled: false, lifecycleCommits: false, createdAt: '2026-11-20T10:00:00Z' } });
  });
  return served;
}

const panel = (page: Page) => page.locator('#route-outlet kobold-settings-tab kobold-decision-gate-panel');
const select = (page: Page, knob: string) => panel(page).locator(`select[data-knob="${knob}"]`);

test('each knob follows the server default until the project sets it, and can follow it again', async ({ page }) => {
  const served = await serve(page);
  await page.goto('/#/projects/p-1/settings');

  const priority = select(page, 'personDecidesFromPriority');
  await expect(priority.locator('option:checked')).toHaveText('Server default (High and above)');
  await expect(select(page, 'decisionTimeoutMinutes').locator('option:checked')).toHaveText('Server default (1 hour)');
  await expect(select(page, 'allowAskHuman').locator('option:checked')).toHaveText('Server default (Yes)');

  await priority.selectOption({ label: 'Critical' });
  await expect.poll(() => served.patches).toEqual([{ personDecidesFromPriority: 'Critical' }]);
  await expect(priority.locator('option:checked')).toHaveText('Critical');

  await select(page, 'maxQuestionsPerTask').selectOption({ label: '3' });
  await expect.poll(() => served.patches.at(-1)).toEqual({ maxQuestionsPerTask: 3 });

  await priority.selectOption({ index: 0 });
  await expect.poll(() => served.patches.at(-1)).toEqual({ personDecidesFromPriority: null });
  await expect(priority.locator('option:checked')).toHaveText('Server default (High and above)');
  await expect(select(page, 'maxQuestionsPerTask').locator('option:checked')).toHaveText('3', 'the other knob stays');
});

test('the approval knobs (TASK-255) are set like any other', async ({ page }) => {
  const served = await serve(page);
  await page.goto('/#/projects/p-1/settings');

  const revisions = select(page, 'planRevisionApproval');
  await expect(revisions.locator('option:checked')).toHaveText('Server default (No)');
  await revisions.selectOption({ label: 'Yes' });
  await expect.poll(() => served.patches.at(-1)).toEqual({ planRevisionApproval: true });
  await expect(revisions.locator('option:checked')).toHaveText('Yes');
  await expect(select(page, 'taskRefinementApproval').locator('option:checked')).toHaveText('Server default (No)');
});

test('a refused change puts the select back and says so', async ({ page }) => {
  await serve(page, 500);
  await page.goto('/#/projects/p-1/settings');
  const ask = select(page, 'allowAskHuman');
  await expect(ask.locator('option:checked')).toHaveText('Server default (Yes)');

  await ask.selectOption({ label: 'No' });

  await expect(panel(page).locator('.error')).toContainText('500');
  await expect(ask.locator('option:checked')).toHaveText('Server default (Yes)');
});
