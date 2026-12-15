/**
 * The workspace's Settings tab (TASK-211): the project's own settings: its decision gate (TASK-023, `kobold-decision-gate-panel`),
 * its lifecycle layer (FEATURE-078 D5) and,
 * while that is on, whether KoboldLair commits the lifecycle files it writes (TASK-213), read from
 * `GET /api/v1/projects/{id}` and switched through `PATCH /api/v1/projects/{id}/lifecycle` ({ enabled } or { commit }). A
 * refused change puts the switch back and says why. Not offered on a phone, whose workspace is read only.
 */

import { define, escapeHtml } from 'birko-web-core';
import { KoboldComponent } from '../components/kobold-component.js';
import { createRestClient } from '../services/http.js';
import { WIDE_MEDIA } from '../services/layout-mode.js';
import './decision-gate-panel.js';

type State = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'loaded'; enabled: boolean; commits: boolean; sandboxMode: string; commandSandbox: string };

/** What each sandbox mode lets a project's agents reach (TASK-246). */
const MODE_TEXT: Record<string, string> = {
  workspace: 'its own folders only',
  relaxed: 'its own folders and the granted external paths',
  strict: 'its own folders only, and no network for commands',
};

export class SettingsTab extends KoboldComponent {
  private _state: State = { kind: 'loading' };
  private _saving = false;
  private _error: string | null = null;

  static get styles() {
    return `
      :host { display: block; min-width: 0; color: var(--b-text); }
      .message { color: var(--b-text-secondary); }
      .panel { max-width: 44rem; padding: var(--b-space-md, 0.75rem) var(--b-space-lg, 1rem);
        background: var(--b-bg-elevated); border: 1px solid var(--b-border); border-radius: var(--b-radius-lg, 0.5rem); }
      @media ${WIDE_MEDIA} { .panel { margin-inline: auto; } } /* centred on a wide screen (TASK-276) */
      .head { display: flex; align-items: center; justify-content: space-between; gap: var(--b-space-md, 0.75rem); }
      h3 { margin: 0; font-size: var(--b-text-base, 0.9375rem); }
      .state { font-size: var(--b-text-sm, 0.8125rem); color: var(--b-text-secondary); min-width: 2rem; text-align: right; }
      .switch { display: flex; align-items: center; gap: var(--b-space-sm, 0.5rem); }
      p.what { margin: var(--b-space-sm, 0.5rem) 0 0; font-size: var(--b-text-sm, 0.8125rem); color: var(--b-text-secondary); }
      p.warning { margin: var(--b-space-sm, 0.5rem) 0 0; font-size: var(--b-text-sm, 0.8125rem); color: var(--b-color-warning, var(--b-color-danger)); }
      ul { margin: var(--b-space-xs, 0.25rem) 0 0; padding-left: 1.25rem; font-size: var(--b-text-sm, 0.8125rem); color: var(--b-text-secondary); }
      .error { margin: var(--b-space-sm, 0.5rem) 0 0; font-size: var(--b-text-sm, 0.8125rem); color: var(--b-color-danger); }
      .sub { margin-top: var(--b-space-md, 0.75rem); padding-top: var(--b-space-sm, 0.5rem); border-top: 1px solid var(--b-border); }
      h4 { margin: 0; font-size: var(--b-text-sm, 0.8125rem); font-weight: var(--b-font-weight-medium, 500); }
    `;
  }

  private get projectId(): string {
    return this.attr('project-id') ?? '';
  }

  protected onMount() {
    void this.load();
  }

  async load(): Promise<void> {
    try {
      const response = await createRestClient().get<{ lifecycleEnabled?: boolean; lifecycleCommits?: boolean; sandboxMode?: string;
        commandSandbox?: string }>(`/projects/${encodeURIComponent(this.projectId)}`);
      this._state = response.ok && response.data
        ? { kind: 'loaded', enabled: response.data.lifecycleEnabled === true, commits: response.data.lifecycleCommits === true,
            sandboxMode: response.data.sandboxMode ?? 'workspace', commandSandbox: response.data.commandSandbox ?? 'environment' }
        : { kind: 'error', message: `The server answered ${response.status}.` };
    } catch (error) {
      this._state = { kind: 'error', message: error instanceof Error ? error.message : String(error) };
    }
    if (this.isConnected) this.update();
  }

  /** Save one of the two switches: { enabled } for the layer, { commit } for committing its files. */
  private async save(change: { enabled: boolean } | { commit: boolean }): Promise<void> {
    if (this._state.kind !== 'loaded' || this._saving) return;
    this._saving = true;
    this._error = null;
    try {
      const response = await createRestClient().patch(`/projects/${encodeURIComponent(this.projectId)}/lifecycle`, change);
      if (response.ok && this._state.kind === 'loaded') {
        this._state = 'enabled' in change
          ? { ...this._state, enabled: change.enabled }
          : { ...this._state, commits: change.commit };
      }
      if (!response.ok) this._error = `Could not change it: the server answered ${response.status}.`;
    } catch (error) {
      this._error = `Could not change it: ${error instanceof Error ? error.message : String(error)}`;
    }
    this._saving = false;
    if (this.isConnected) this.update();
  }

  render() {
    const s = this._state;
    if (s.kind === 'loading') return `<b-spinner></b-spinner>`;
    if (s.kind === 'error') return `<p class="message"><strong>Could not load the project's settings.</strong> ${escapeHtml(s.message)}</p>`;
    return `
      <section class="panel">
        <div class="head">
          <h3 id="lifecycle-title">Lifecycle layer</h3>
          <div class="switch">
            <span class="state">${s.enabled ? 'On' : 'Off'}</span>
            <b-switch class="lifecycle" name="lifecycle" aria-labelledby="lifecycle-title"${s.enabled ? ' checked' : ''}${this._saving ? ' disabled' : ''}></b-switch>
          </div>
        </div>
        <p class="what">When it is on, a finished task is held to more than its own promises:</p>
        <ul>
          <li>checker agents confirm it built what was asked, look for likely bugs and for stale comments;</li>
          <li>a task that keeps failing its checks comes to you instead of failing;</li>
          <li>repeated failures and monitor alerts become tracked fix tasks.</li>
        </ul>
        <p class="what">Questions climb the agent chain either way. Turning it off removes nothing already recorded.</p>
        ${s.enabled ? `
        <div class="sub">
          <div class="head">
            <h4 id="commits-title">KoboldLair commits its lifecycle files</h4>
            <div class="switch">
              <span class="commits-state">${s.commits ? 'On' : 'Off'}</span>
              <b-switch class="commits" name="commits" aria-labelledby="commits-title"${s.commits ? ' checked' : ''}${this._saving ? ' disabled' : ''}></b-switch>
            </div>
          </div>
          <p class="what">The README, AGENTS.md, CHANGELOG and features it writes at the repository root. Off, they are left
            for you to review and commit; on by default for a project KoboldLair created, off for an imported one.</p>
        </div>` : ''}
        ${this._error ? `<p class="error" role="alert">${escapeHtml(this._error)}</p>` : ''}
      </section>
      <section class="panel commands">
        <h3>Commands</h3>
        <p class="what">Sandbox mode: <strong class="sandbox-mode">${escapeHtml(s.sandboxMode)}</strong>
          (${escapeHtml(MODE_TEXT[s.sandboxMode] ?? MODE_TEXT.workspace)}).</p>
        ${s.commandSandbox === 'bubblewrap'
          ? `<p class="what command-sandbox">Kobolds' commands and verification steps see only this project's folder${s.sandboxMode === 'relaxed' ? ' and its granted paths' : ''}, with none of the server's secrets.</p>`
          : `<p class="warning command-sandbox" role="status">Commands are not sandboxed on this server: they run without the server's secrets, but can reach any file the server can.</p>`}
      </section>
      <kobold-decision-gate-panel project-id="${escapeHtml(this.projectId)}" data-morph="skip"></kobold-decision-gate-panel>`;
  }

  protected onUpdated() {
    const toggle = this.$('b-switch.lifecycle');
    if (toggle) this.listen<CustomEvent<{ checked: boolean }>>(toggle, 'change', (e) => void this.save({ enabled: e.detail.checked }));
    const commits = this.$('b-switch.commits');
    if (commits) this.listen<CustomEvent<{ checked: boolean }>>(commits, 'change', (e) => void this.save({ commit: e.detail.checked }));
  }
}

define('kobold-settings-tab', SettingsTab);
