/**
 * The workspace's Preview (TASK-143, FEATURE-026 D23): the project's public preview, read from
 * `GET /api/v1/projects/{id}/preview`. Published, it is a link that opens the preview in a new tab, and a Manage panel
 * with its address (Copy link), when and what was published, Republish (with the folder), Unpublish, and Keep when the
 * 30-day reminder is out. Unpublished, the panel offers Publish from the suggested folder (`POST …/preview { folder }`).
 * A server without previews says so and offers nothing. A phone shows the link only (its workspace is read only).
 */

import { define, escapeHtml } from 'birko-web-core';
import { KoboldComponent } from './kobold-component.js';
import { createRestClient } from '../services/http.js';
import { layoutMode, onLayoutModeChange } from '../services/layout-mode.js';

export interface PreviewState {
  configured: boolean;
  published: boolean;
  url?: string | null;
  folder?: string | null;
  publishedAt?: string | null;
  bytes?: number | null;
  files?: number | null;
  remindAt?: string | null;
  reminded?: boolean;
  suggestedFolder?: string | null;
}

type State = { kind: 'loading' } | { kind: 'error' } | { kind: 'loaded'; preview: PreviewState };

const folderLabel = (folder: string | null | undefined) => (!folder ? 'the workspace' : folder);

const size = (bytes: number | null | undefined) =>
  bytes == null ? '' : bytes < 1024 ? `${bytes} B` : bytes < 1024 * 1024 ? `${(bytes / 1024).toFixed(1)} KB` : `${(bytes / 1024 / 1024).toFixed(1)} MB`;

export class PreviewLink extends KoboldComponent {
  private _state: State = { kind: 'loading' };
  private _busy = false;
  private _message: { text: string; error: boolean } | null = null;
  private _open = false;
  private _offMode?: () => void;

  static get styles() {
    return `
      :host { display: inline-flex; align-items: center; position: relative; font-size: var(--b-text-sm, 0.8125rem); }
      .off { color: var(--b-text-secondary); }
      .row { display: inline-flex; align-items: center; gap: var(--b-space-xs, 0.25rem); }
      a.open { color: var(--b-color-primary); text-decoration: none; font-weight: var(--b-font-weight-medium, 500); }
      a.open:hover, a.open:focus-visible { text-decoration: underline; }
      .panel { position: absolute; top: calc(100% + 0.25rem); right: 0; z-index: 20; width: min(26rem, 90vw);
        padding: var(--b-space-md, 0.75rem); background: var(--b-bg-elevated); color: var(--b-text);
        border: 1px solid var(--b-border); border-radius: var(--b-radius-lg, 0.5rem); box-shadow: var(--b-shadow-lg, 0 8px 24px rgba(0,0,0,.2)); }
      .panel p { margin: 0 0 var(--b-space-sm, 0.5rem); color: var(--b-text-secondary); }
      .url { font-family: var(--b-font-mono, monospace); word-break: break-all; color: var(--b-text); }
      label { display: block; margin: var(--b-space-sm, 0.5rem) 0 var(--b-space-xs, 0.25rem); color: var(--b-text); }
      input { width: 100%; box-sizing: border-box; padding: 0.375rem 0.5rem; font: inherit; color: var(--b-text);
        background: var(--b-bg); border: 1px solid var(--b-border); border-radius: var(--b-radius-md, 0.375rem); }
      .actions { display: flex; flex-wrap: wrap; gap: var(--b-space-sm, 0.5rem); margin-top: var(--b-space-sm, 0.5rem); }
      .note { font-size: var(--b-text-xs, 0.75rem); }
      .reminded { color: var(--b-color-warning, #b45309); }
      .message { margin-top: var(--b-space-sm, 0.5rem); }
      .message.error { color: var(--b-color-danger); }
    `;
  }

  private get projectId(): string {
    return this.attr('project-id') ?? '';
  }

  private get base(): string {
    return `/projects/${encodeURIComponent(this.projectId)}/preview`;
  }

  protected onMount() {
    this._offMode = onLayoutModeChange(() => this.update());
    void this.load();
  }

  protected onUnmount() {
    this._offMode?.();
  }

  async load(): Promise<void> {
    try {
      const response = await createRestClient().get<PreviewState>(this.base);
      this._state = response.ok && response.data ? { kind: 'loaded', preview: response.data } : { kind: 'error' };
    } catch {
      this._state = { kind: 'error' };
    }
    if (this.isConnected) this.update();
  }

  private async run(action: () => Promise<{ ok: boolean; status: number; data?: unknown }>, done: (data: unknown) => string): Promise<void> {
    if (this._busy) return;
    this._busy = true;
    this._message = null;
    this.update();
    try {
      const response = await action();
      if (response.ok) {
        this._message = { text: done(response.data), error: false };
        await this.load();
      } else {
        const error = (response.data as { error?: string } | undefined)?.error;
        this._message = { text: error ?? `The server answered ${response.status}.`, error: true };
      }
    } catch (error) {
      this._message = { text: error instanceof Error ? error.message : String(error), error: true };
    }
    this._busy = false;
    if (this.isConnected) this.update();
  }

  private publish(): Promise<void> {
    const folder = (this.$('input.folder') as HTMLInputElement | null)?.value.trim();
    return this.run(
      () => createRestClient().post(this.base, { folder: folder ?? null }),
      (data) => {
        const skipped = (data as { skipped?: string[] } | undefined)?.skipped ?? [];
        return skipped.length > 0 ? `Published. Left out: ${skipped.join(', ')}.` : 'Published.';
      });
  }

  private unpublish(): Promise<void> {
    return this.run(() => createRestClient().delete(this.base), () => 'Unpublished. Its address no longer answers.');
  }

  private keep(): Promise<void> {
    return this.run(() => createRestClient().post(`${this.base}/keep`, {}), () => 'Kept. The next reminder comes in 30 days.');
  }

  private async copy(url: string): Promise<void> {
    try {
      await navigator.clipboard.writeText(url);
      this._message = { text: 'Link copied.', error: false };
    } catch {
      this._message = { text: 'Could not copy; select the address instead.', error: true };
    }
    this.update();
  }

  render() {
    const s = this._state;
    if (s.kind !== 'loaded') return '';
    const p = s.preview;
    const phone = layoutMode() === 'phone';
    if (!p.configured) return phone ? '' : `<span class="off" title="Previews are switched on by the server's administrator">Preview: not set up on this server</span>`;

    const link = p.published && p.url
      ? `<a class="open" href="${escapeHtml(p.url)}" target="_blank" rel="noopener noreferrer">Preview ↗</a>`
      : '';
    if (phone) return link;

    const panel = !this._open ? '' : p.published ? `
      <div class="panel" role="dialog" aria-label="Preview">
        <p>Anyone with this link can open it:</p>
        <p class="url">${escapeHtml(p.url ?? '')}</p>
        <p class="note">Published ${p.publishedAt ? escapeHtml(new Date(p.publishedAt).toLocaleString()) : ''} from
          ${escapeHtml(folderLabel(p.folder))}: ${p.files ?? 0} file(s), ${escapeHtml(size(p.bytes))}.</p>
        ${p.reminded ? `<p class="reminded">It has been public for 30 days. Keep it, or unpublish it.</p>` : ''}
        <label for="folder">Folder of the workspace</label>
        <input id="folder" class="folder" value="${escapeHtml(p.folder ?? '')}" placeholder="the workspace"${this._busy ? ' disabled' : ''}>
        <div class="actions">
          <b-button size="sm" variant="secondary" class="copy">Copy link</b-button>
          <b-button size="sm" variant="primary" class="publish"${this._busy ? ' disabled' : ''}>Republish</b-button>
          ${p.reminded ? `<b-button size="sm" variant="secondary" class="keep"${this._busy ? ' disabled' : ''}>Keep</b-button>` : ''}
          <b-button size="sm" variant="danger" class="unpublish"${this._busy ? ' disabled' : ''}>Unpublish</b-button>
        </div>
        ${this.messageHtml()}
      </div>` : `
      <div class="panel" role="dialog" aria-label="Publish a preview">
        <p>Publishes the project's built files as a public preview: anyone with the link can open it. Nothing is built;
          hidden files and links are left out.</p>
        ${p.suggestedFolder == null ? `<p>No folder of the workspace holds an index.html yet; name the one to publish.</p>` : ''}
        <label for="folder">Folder of the workspace</label>
        <input id="folder" class="folder" value="${escapeHtml(p.suggestedFolder ?? '')}" placeholder="the workspace"${this._busy ? ' disabled' : ''}>
        <div class="actions">
          <b-button size="sm" variant="primary" class="publish"${this._busy ? ' disabled' : ''}>Publish</b-button>
        </div>
        ${this.messageHtml()}
      </div>`;

    return `
      <span class="row">
        ${link}
        <b-button size="sm" variant="ghost" class="manage" aria-expanded="${this._open}">${p.published ? 'Manage' : 'Publish preview'}</b-button>
      </span>
      ${panel}`;
  }

  private messageHtml(): string {
    return this._message
      ? `<p class="message${this._message.error ? ' error' : ''}" role="${this._message.error ? 'alert' : 'status'}">${escapeHtml(this._message.text)}</p>`
      : '';
  }

  protected onUpdated() {
    this.on('b-button.manage', 'click', () => { this._open = !this._open; this._message = null; this.update(); });
    this.on('b-button.publish', 'click', () => void this.publish());
    this.on('b-button.unpublish', 'click', () => void this.unpublish());
    this.on('b-button.keep', 'click', () => void this.keep());
    const s = this._state;
    if (s.kind === 'loaded' && s.preview.url) {
      const url = s.preview.url;
      this.on('b-button.copy', 'click', () => void this.copy(url));
    }
  }
}

define('kobold-preview-link', PreviewLink);
