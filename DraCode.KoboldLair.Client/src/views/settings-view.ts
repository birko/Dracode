/**
 * Settings (TASK-161, FEATURE-026 D20), at `#/settings`: tabs for what the signed-in user may set, from
 * `GET /api/v1/settings/capabilities`. Providers (admins with `manage_config`) is the Shell list page over
 * `/api/v1/providers`; when the server keeps no provider configuration in its database the tab says how to turn it
 * on. API keys (TASK-162) and Budgets (TASK-163, admins: `canManageBudgets`) are tabs of their own. The earlier settings view (on `/wyvern`
 * commands, with a General tab that saved nothing) is gone. A phone is not offered Settings (TASK-164, D21): a link here
 * says they are on a computer.
 */

import { define, escapeHtml } from 'birko-web-core';
import type { BTabs } from 'birko-web-components/layout';
import { KoboldComponent } from '../components/kobold-component.js';
import { createRestClient } from '../services/http.js';
import { NOT_LET_IN, mayUseApi } from '../auth-store.js';
import { isPhone, onLayoutModeChange } from '../services/layout-mode.js';
import './providers-page.js';
import type { AgentProvidersTab } from './agent-providers-tab.js';
import './agent-providers-tab.js';
import type { BudgetsTab } from './budgets-tab.js';
import './budgets-tab.js';
import './api-keys-page.js';

export interface SettingsCapabilities {
  canManageProviders: boolean;
  /** Settings → Budgets (TASK-163): manage_config, as for providers. */
  canManageBudgets?: boolean;
  providersEnabled: boolean;
  providersHint: string | null;
  /** Service-account API keys (TASK-162): any signed-in user, when the server's OAuth is on. */
  keysEnabled?: boolean;
  keysHint?: string | null;
}

type State =
  | { kind: 'loading' }
  | { kind: 'signed-out' }
  | { kind: 'error'; message: string }
  | { kind: 'loaded'; caps: SettingsCapabilities };

export class SettingsView extends KoboldComponent {
  private _state: State = { kind: 'loading' };

  static get styles() {
    return `
      :host { display: block; min-width: 0; }
      h1 { margin: 0 0 var(--b-space-lg, 1rem); font-size: var(--b-text-2xl, 1.5rem); color: var(--b-text); }
      .message {
        padding: var(--b-space-xl, 1.5rem); background: var(--b-bg-elevated); border: 1px solid var(--b-border);
        border-radius: var(--b-radius-lg, 0.5rem); color: var(--b-text-secondary); overflow-wrap: anywhere;
      }
      .message strong { display: block; margin-bottom: var(--b-space-xs, 0.25rem); color: var(--b-text); }
      .panel { padding-top: var(--b-space-md, 0.75rem); }
      code { font-family: var(--b-font-mono, monospace); font-size: 0.9em; }
    `;
  }

  private _unsubscribeLayout: (() => void) | null = null;

  protected onUnmount() {
    this._unsubscribeLayout?.();
    this._unsubscribeLayout = null;
  }

  protected async onMount() {
    this._unsubscribeLayout = onLayoutModeChange(() => this.update());
    if (!mayUseApi()) {
      this._state = { kind: 'signed-out' };
      this.update();
      return;
    }
    try {
      const resp = await createRestClient().get<SettingsCapabilities>('/settings/capabilities');
      this._state = resp.ok && resp.data
        ? { kind: 'loaded', caps: resp.data }
        : resp.status === 401
          ? { kind: 'signed-out' }
          : { kind: 'error', message: `The server answered ${resp.status}.` };
    } catch (error) {
      this._state = { kind: 'error', message: error instanceof Error ? error.message : String(error) };
    }
    this.update();
  }

  render() {
    if (isPhone()) {
      return `<h1>Settings</h1><div class="message desktop-only"><strong>Settings are on a computer.</strong>Providers,
        agents, budgets and API keys are set in the full layout; on a phone you can check projects and answer Dragon.</div>`;
    }
    return `<h1>Settings</h1>${this.renderBody()}`;
  }

  private renderBody(): string {
    const s = this._state;
    switch (s.kind) {
      case 'loading':
        return '<b-spinner></b-spinner>';
      case 'signed-out':
        return `<div class="message"><strong>Sign in to change settings.</strong>${escapeHtml(NOT_LET_IN)} <a href="#/login">Sign in</a></div>`;
      case 'error':
        return `<div class="message"><strong>Could not load your settings.</strong>${escapeHtml(s.message)}</div>`;
      case 'loaded': {
        const admin = s.caps.canManageProviders;
        const keys = `<div slot="keys" class="panel">${s.caps.keysEnabled
          ? '<kobold-api-keys-page></kobold-api-keys-page>'
          : `<div class="message keys-off"><strong>API keys are off on this server.</strong>${escapeHtml(s.caps.keysHint ?? '')}</div>`}</div>`;
        return `<b-tabs id="settingsTabs">
          ${admin ? `<div slot="providers" class="panel">${s.caps.providersEnabled
            ? '<kobold-providers-page></kobold-providers-page>'
            : `<div class="message providers-off"><strong>Provider management is off on this server.</strong>${escapeHtml(s.caps.providersHint ?? '')}</div>`}</div>` : ''}
          ${admin && s.caps.providersEnabled ? '<div slot="agents" class="panel"><kobold-agent-providers></kobold-agent-providers></div>' : ''}
          ${keys}
          ${s.caps.canManageBudgets ? '<div slot="budgets" class="panel"><kobold-budgets-tab></kobold-budgets-tab></div>' : ''}
        </b-tabs>`;
      }
    }
  }

  protected onUpdated() {
    const tabs = this.$<BTabs>('#settingsTabs');
    // b-tabs takes its labels from setTabs() and its panels from children slotted by tab id (TASK-112)
    if (!tabs || this._state.kind !== 'loaded') return;
    const caps = this._state.caps;
    const list: { id: string; label: string }[] = [];
    if (caps.canManageProviders) list.push({ id: 'providers', label: 'Providers' });
    // Which provider each agent uses (TASK-192): only where the providers live in the database
    if (caps.canManageProviders && caps.providersEnabled) list.push({ id: 'agents', label: 'Agents' });
    list.push({ id: 'keys', label: 'API keys' }); // every signed-in user (TASK-162)
    if (caps.canManageBudgets) list.push({ id: 'budgets', label: 'Budgets' }); // admins (TASK-163)
    const wanted = this.getAttribute('tab');
    tabs.setTabs(list, list.some((t) => t.id === wanted) ? wanted! : list[0].id);
    // The Agents tab reloads when it is opened: a provider added or changed on the Providers tab must be choosable there
    this.listen<CustomEvent<{ tab: string }>>(tabs, 'tab-change', (e) => {
      if (e.detail.tab === 'agents') void this.$<AgentProvidersTab>('kobold-agent-providers')?.refresh();
      // and the spend beside the budgets moves on
      if (e.detail.tab === 'budgets') void this.$<BudgetsTab>('kobold-budgets-tab')?.refresh();
    });
  }
}

define('kobold-settings-view', SettingsView);
