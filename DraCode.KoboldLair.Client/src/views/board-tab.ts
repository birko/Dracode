/**
 * The workspace's Board tab (TASK-153, FEATURE-026 D16): the project's tasks in fixed status columns — To do,
 * In progress, Blocked·Failed, Done — on Birko's `b-kanban` (TASK-183). The agents move the cards between columns:
 * those are locked to a person. To do is split into priority lanes (TASK-154): moving a card to another lane, by mouse
 * or keyboard, sets its priority, and a refused change puts it back with the reason. A failed card has Retry. Nothing
 * pushes task changes to a browser, so the board polls while the page is visible. When its own width is narrow (a
 * phone, or Dragon expanded beside it, TASK-152) the columns stack one per row (`stackBelow`) and the cards turn compact.
 * On a phone (TASK-164, D21) the board is read only: the whole board is locked and failed cards have no Retry.
 */

import { define, escapeHtml } from 'birko-web-core';
import type { BKanban, KanbanCard, KanbanColumn } from 'birko-web-components/data';
import { KoboldComponent } from '../components/kobold-component.js';
import { createRestClient } from '../services/http.js';
import { needsYouStore } from '../stores/needs-you-store.js';
import { isPhone, onLayoutModeChange } from '../services/layout-mode.js';

export interface TaskView {
  id: string;
  task: string;
  projectId: string;
  status: string;
  priority: string;
  assignedAgent: string | null;
  featureId: string | null;
  errorMessage: string | null;
  commitFailed: boolean;
  /** The lifecycle state (TASK-210): to do, in progress, verify, done, failed or cancelled. */
  state?: string;
  /** Why the task is blocked (a flag in any state), or null. */
  blocked?: string | null;
}

type ColumnId = 'todo' | 'progress' | 'verify' | 'done' | 'failed';

/** The lifecycle's columns (TASK-210, FEATURE-078 D1); failed and cancelled share the last. */
const COLUMNS: { id: ColumnId; label: string }[] = [
  { id: 'todo', label: 'To do' },
  { id: 'progress', label: 'In progress' },
  { id: 'verify', label: 'Verify' },
  { id: 'done', label: 'Done' },
  { id: 'failed', label: 'Failed · Cancelled' },
];

/** Lifecycle state → column. */
const COLUMN_OF_STATE: Record<string, ColumnId> = {
  'to do': 'todo', 'in progress': 'progress', verify: 'verify', done: 'done', failed: 'failed', cancelled: 'failed',
};

/** A task's lifecycle state, from the server or else from its stored status. */
export function lifecycleState(t: Pick<TaskView, 'state' | 'status'>): string {
  if (t.state) return t.state;
  switch (t.status) {
    case 'Unassigned': case 'BlockedByFailure': return 'to do';
    case 'NotInitialized': case 'Working': case 'AwaitingHumanDecision': return 'in progress';
    case 'Verify': return 'verify';
    case 'Done': return 'done';
    case 'Cancelled': return 'cancelled';
    default: return 'failed';
  }
}

/** Why a task is blocked: the server's flag, or what its stored status says. */
function blockedReason(t: TaskView): string | null {
  if (t.blocked !== undefined) return t.blocked;
  return t.status === 'BlockedByFailure' ? 'blocked by a failed task'
    : t.status === 'AwaitingHumanDecision' ? 'waiting on your answer' : null;
}

/** Whether a person may cancel it here: not done, not cancelled, not waiting on their decision. */
const cancellable = (t: TaskView) =>
  !['done', 'cancelled', 'verify'].includes(lifecycleState(t)) && t.status !== 'AwaitingHumanDecision';

const PRIORITY_ORDER: Record<string, number> = { Critical: 0, High: 1, Normal: 2, Low: 3 };
const PRIORITY_VARIANT: Record<string, string> = { Critical: 'danger', High: 'warning', Normal: 'neutral', Low: 'neutral' };
/** To do's lanes, top first (TASK-154). A lane's id is the priority in lower case, as the priority call takes it. */
const PRIORITIES = ['Critical', 'High', 'Normal', 'Low'];
const LANES = PRIORITIES.map((p) => ({
  id: p.toLowerCase(),
  label: p,
  color: p === 'Critical' ? 'var(--b-color-danger)' : p === 'High' ? 'var(--b-color-warning)' : undefined,
}));
const laneOf = (priority: string) => (PRIORITIES.includes(priority) ? priority.toLowerCase() : 'normal');

const STATUS_NOTE: Record<string, string> = {
  NotInitialized: 'Starting',
};

/** How often the board refreshes while the page is visible. */
export const BOARD_REFRESH_MS = 5000;
const ERROR_PREVIEW = 160;
/** Below this board width the columns stack (b-kanban `stackBelow`). */
const STACK_BELOW = '44rem';

/** A task's title: the first non-empty line of its description, without Markdown heading or list marks. */
export function taskTitle(task: string): string {
  const line = task.split('\n').map((l) => l.trim()).find((l) => l.length > 0) ?? '';
  return line.replace(/^#+\s*/, '').replace(/^[-*]\s+/, '').replace(/\*\*/g, '');
}

/** What b-kanban's `card-move` carries that the board reads. */
interface CardMove {
  card: KanbanCard;
  fromLane?: string;
  toLane?: string;
}

type BoardState =
  | { kind: 'loading' }
  | { kind: 'error'; message: string }
  | { kind: 'loaded'; tasks: TaskView[] };

export class BoardTab extends KoboldComponent {
  private _state: BoardState = { kind: 'loading' };
  private _timer: ReturnType<typeof setTimeout> | null = null;
  private _retrying = new Set<string>();
  private _retryErrors = new Map<string, string>();
  /** Cards asking "cancel it?", being cancelled, and why a cancel was refused (TASK-210). */
  private _confirmingCancel = new Set<string>();
  private _cancelling = new Set<string>();
  private _cancelErrors = new Map<string, string>();
  private _kanban: BKanban | null = null;
  /** Priorities being saved, by task id: the card stays in its new lane while a refresh still has the old one. */
  private _priorityChanges = new Map<string, string>();
  private _moveError: string | null = null;
  /** A phone shows the board read only. */
  private _readOnly = isPhone();
  private _unsubscribeLayout: (() => void) | null = null;
  private _onVisibility = () => { if (document.visibilityState === 'visible') void this.refresh(); };

  static get styles() {
    return `
      :host { display: block; min-width: 0; color: var(--b-text); }
      b-kanban { --b-kanban-col-min-width: 0; --b-kanban-col-max-width: none; }
      .message { color: var(--b-text-secondary); }
      .move-error { margin: 0 0 var(--b-space-sm, 0.5rem); color: var(--b-color-danger-text, var(--b-color-danger)); font-size: var(--b-text-sm, 0.8125rem); }
      .move-error[hidden] { display: none; }
      .read-only-note { margin: 0 0 var(--b-space-sm, 0.5rem); color: var(--b-text-secondary); font-size: var(--b-text-sm, 0.8125rem); }
    `;
  }

  protected onMount() {
    document.addEventListener('visibilitychange', this._onVisibility);
    this._unsubscribeLayout = onLayoutModeChange(() => {
      if (this._readOnly === isPhone()) return;
      this._readOnly = isPhone();
      this.update();
      if (this._kanban) this.configure(this._kanban);
    });
    void this.refresh();
  }

  protected onUnmount() {
    document.removeEventListener('visibilitychange', this._onVisibility);
    this._unsubscribeLayout?.();
    if (this._timer) clearTimeout(this._timer);
    this._timer = null;
  }

  /** Load the tasks, then come back in BOARD_REFRESH_MS while mounted and visible. */
  async refresh(): Promise<void> {
    if (this._timer) clearTimeout(this._timer);
    this._timer = null;
    const id = this.attr('project-id');
    if (!id) return;
    const before = JSON.stringify(this._state);
    try {
      const response = await createRestClient().get<TaskView[]>(`/projects/${encodeURIComponent(id)}/tasks`);
      if (response.ok && Array.isArray(response.data)) this._state = { kind: 'loaded', tasks: response.data };
      else if (this._state.kind !== 'loaded') this._state = { kind: 'error', message: `The server answered ${response.status}.` };
    } catch (error) {
      if (this._state.kind !== 'loaded') this._state = { kind: 'error', message: error instanceof Error ? error.message : String(error) };
    }
    if (!this.isConnected) return;
    if (JSON.stringify(this._state) !== before) this.show(); // an unchanged board keeps its DOM (focus, hover)
    if (document.visibilityState === 'visible') this._timer = setTimeout(() => void this.refresh(), BOARD_REFRESH_MS);
  }

  /**
   * Show the current state. While the board stays on screen its cards are handed to it: a re-render of this view only
   * syncs the `b-kanban` element's attributes and never reaches its cards.
   */
  private show(): void {
    const tasks = this._state.kind === 'loaded' && this._state.tasks.length ? this._state.tasks : null;
    if (tasks && this._kanban?.isConnected) this._kanban.setCards(this.cards(tasks));
    else this.update();
  }

  render() {
    const state = this._state;
    if (state.kind === 'loading') return `<b-spinner></b-spinner>`;
    if (state.kind === 'error') {
      return `<p class="message"><strong>Could not load the tasks.</strong> ${escapeHtml(state.message)}</p>`;
    }
    if (state.tasks.length === 0) {
      return `<p class="message"><strong>No tasks yet.</strong> Wyvern breaks the specification into tasks once it is
        approved.</p>`;
    }
    // The error line is always rendered, so b-kanban keeps its place and is never rebuilt by a re-render.
    const note = this._readOnly
      ? `<p class="read-only-note">Read only here. Reprioritising, Retry and Cancel are on a computer.</p>`
      : '';
    return `${note}<p class="move-error" role="alert"${this._moveError ? '' : ' hidden'}>${escapeHtml(this._moveError ?? '')}</p>
      <b-kanban empty-text="Nothing here"></b-kanban>`;
  }

  protected onUpdated() {
    const kanban = this.$('b-kanban') as BKanban | null;
    if (kanban === this._kanban) return;
    this._kanban = kanban;
    if (!kanban || this._state.kind !== 'loaded') return;
    this.configure(kanban);
    // Only To do takes a person's moves, and only between its lanes: every other column is locked.
    kanban.addEventListener('card-move', (e) => void this.moved((e as CustomEvent<CardMove>).detail));
    // Retry is the card's own control: b-kanban starts no drag and fires no card-click for it.
    kanban.shadowRoot!.addEventListener('click', (e) => {
      const button = e.composedPath().find((n): n is HTMLElement => n instanceof HTMLElement && n.matches('b-button[data-action]'));
      if (!button) return;
      const id = button.dataset.task!;
      switch (button.dataset.action) {
        case 'retry': void this.retry(id); break;
        case 'cancel': this.askCancel(id, true); break;
        case 'keep': this.askCancel(id, false); break;
        case 'confirm-cancel': void this.cancel(id); break;
      }
    });
  }

  /** The board's columns and cards; on a phone the whole board is locked. */
  private configure(kanban: BKanban): void {
    if (this._state.kind !== 'loaded') return;
    kanban.setConfig({
      columns: COLUMNS.map((c): KanbanColumn => c.id === 'todo'
        ? { id: c.id, label: c.label, lanes: LANES, defaultLane: 'normal', sortable: false }
        : { id: c.id, label: c.label, locked: true, sortable: false }),
      cards: this.cards(this._state.tasks),
      renderCard: (card) => this.renderCard(card.metadata!.task as TaskView),
      stackBelow: STACK_BELOW,
      maxNestingDepth: 0,
      locked: this._readOnly,
    });
  }

  /** The tasks as b-kanban cards, each column in priority order, To do's in their priority's lane. */
  private cards(tasks: TaskView[]): KanbanCard[] {
    return tasks
      .map((t) => {
        const priority = this._priorityChanges.get(t.id);
        return priority ? { ...t, priority } : t;
      })
      .sort((a, b) => (PRIORITY_ORDER[a.priority] ?? 9) - (PRIORITY_ORDER[b.priority] ?? 9))
      .map((t, i) => ({
        id: t.id,
        columnId: COLUMN_OF_STATE[lifecycleState(t)] ?? 'todo',
        laneId: laneOf(t.priority),
        title: taskTitle(t.task),
        order: i,
        color: t.status === 'Failed' ? 'var(--b-color-danger)' : undefined,
        // The card re-renders when any of this changes.
        metadata: {
          task: t, retrying: this._retrying.has(t.id), retryError: this._retryErrors.get(t.id) ?? null,
          confirming: this._confirmingCancel.has(t.id), cancelling: this._cancelling.has(t.id), cancelError: this._cancelErrors.get(t.id) ?? null,
        },
      }));
  }

  /**
   * A card's content. It renders inside b-kanban's shadow root, where this view's stylesheet does not reach, so it is
   * styled inline. A stacked board shows each title on one line.
   */
  private renderCard(t: TaskView): string {
    const failed = t.status === 'Failed';
    const state = lifecycleState(t);
    const compact = this._kanban?.hasAttribute('stacked') ?? false;
    const error = (failed || state === 'cancelled') && t.errorMessage
      ? t.errorMessage.length > ERROR_PREVIEW ? `${t.errorMessage.slice(0, ERROR_PREVIEW)}…` : t.errorMessage
      : '';
    const retryError = this._retryErrors.get(t.id);
    const cancelError = this._cancelErrors.get(t.id);
    const note = STATUS_NOTE[t.status];
    const blocked = blockedReason(t);
    const small = 'font-size:var(--b-text-xs, 0.75rem);';
    const muted = `${small} color:var(--b-text-muted);`;
    const errorStyle = `margin:var(--b-space-xs, 0.25rem) 0 0; ${small} color:var(--b-color-danger-text, var(--b-color-danger)); overflow-wrap:anywhere;`;
    const title = escapeHtml(taskTitle(t.task));
    return `
      <div class="task" data-task-id="${escapeHtml(t.id)}" data-status="${escapeHtml(t.status)}" style="flex:1; min-width:0;">
        <p class="title" title="${title}" style="margin:0; font-weight:var(--b-font-weight-medium, 500); overflow-wrap:anywhere;
          display:-webkit-box; -webkit-line-clamp:${compact ? 1 : 2}; -webkit-box-orient:vertical; overflow:hidden;">${title}</p>
        <div class="meta" style="display:flex; flex-wrap:wrap; align-items:center; gap:var(--b-space-xs, 0.25rem); margin-top:var(--b-space-xs, 0.25rem);">
          <b-badge variant="${PRIORITY_VARIANT[t.priority] ?? 'neutral'}">${escapeHtml(t.priority)}</b-badge>
          <span class="agent" style="${muted}">${escapeHtml(t.assignedAgent || 'no agent yet')}</span>
          ${note ? `<span class="note" style="${muted}">· ${escapeHtml(note)}</span>` : ''}
          ${blocked ? `<span class="blocked" style="${small} max-width:100%; padding:0 var(--b-space-xs, 0.25rem); border-radius:var(--b-radius-full, 999px);
            background:var(--b-badge-warning-bg, var(--b-color-warning-light)); color:var(--b-badge-warning-text, var(--b-color-warning-text, var(--b-color-warning))); font-weight:var(--b-font-weight-medium, 500); overflow-wrap:anywhere;">${escapeHtml(blocked)}</span>` : ''}
        </div>
        ${error ? `<p class="error" style="${errorStyle}">${escapeHtml(error)}</p>` : ''}
        ${retryError ? `<p class="error retry-error" style="${errorStyle}">${escapeHtml(retryError)}</p>` : ''}
        ${cancelError ? `<p class="error cancel-error" style="${errorStyle}">${escapeHtml(cancelError)}</p>` : ''}
        ${this._readOnly ? '' : this.actions(t, failed)}
      </div>`;
  }

  /** A card's controls: Retry on a failed task; Cancel, asked once more, on one that can still be cancelled. */
  private actions(t: TaskView, failed: boolean): string {
    const id = escapeHtml(t.id);
    const button = (action: string, label: string, variant: string, extra = '') =>
      `<b-button class="${action}" size="sm" variant="${variant}" data-action="${action}" data-task="${id}" ${extra}>${label}</b-button>`;
    const buttons: string[] = [];
    if (failed) buttons.push(button('retry', 'Retry', 'secondary', this._retrying.has(t.id) ? 'loading' : ''));
    if (cancellable(t)) {
      if (this._confirmingCancel.has(t.id) || this._cancelling.has(t.id)) {
        buttons.push(button('confirm-cancel', 'Cancel it', 'danger', this._cancelling.has(t.id) ? 'loading' : ''));
        buttons.push(button('keep', 'Keep', 'ghost'));
      } else {
        buttons.push(button('cancel', 'Cancel', 'ghost'));
      }
    }
    return buttons.length
      ? `<div class="actions" style="display:flex; flex-wrap:wrap; gap:var(--b-space-xs, 0.25rem); margin-top:var(--b-space-xs, 0.25rem);">${buttons.join('')}</div>`
      : '';
  }

  /** A card moved to another lane of To do: save its new priority, or put it back and say why. */
  private async moved({ card, fromLane, toLane }: CardMove): Promise<void> {
    const priority = PRIORITIES.find((p) => p.toLowerCase() === toLane);
    if (!priority || toLane === fromLane || this._state.kind !== 'loaded') return;
    const title = taskTitle((card.metadata?.task as TaskView | undefined)?.task ?? card.title);
    this._priorityChanges.set(card.id, priority);
    this.setMoveError(null);
    let error: string | null = null;
    try {
      const response = await createRestClient().post<{ error?: string }>(`/tasks/${encodeURIComponent(card.id)}/priority`, { priority: toLane });
      if (response.ok && this._state.kind === 'loaded') {
        this._state = { kind: 'loaded', tasks: this._state.tasks.map((t) => (t.id === card.id ? { ...t, priority } : t)) };
      } else if (!response.ok) {
        error = response.data?.error ?? `the server answered ${response.status}`;
      }
    } catch (e) {
      error = e instanceof Error ? e.message : String(e);
    }
    this._priorityChanges.delete(card.id);
    if (!this.isConnected) return;
    if (error) {
      if (!this._kanban?.revertMove(card.id)) this.show(); // a refresh since the move: redraw from the tasks instead
      this.setMoveError(`Could not move “${title}” to ${priority}: ${error}`);
    } else {
      this.show();
    }
  }

  private setMoveError(message: string | null): void {
    if (message === this._moveError) return;
    this._moveError = message;
    this.update();
  }

  /** Show or withdraw the "cancel it?" step on a card. */
  private askCancel(taskId: string, asking: boolean): void {
    if (asking) this._confirmingCancel.add(taskId);
    else this._confirmingCancel.delete(taskId);
    this._cancelErrors.delete(taskId);
    this.show();
  }

  /** Cancel a task (TASK-210): the server cancels it where Drake works from; the card moves to Failed · Cancelled. */
  private async cancel(taskId: string): Promise<void> {
    if (this._cancelling.has(taskId) || this._state.kind !== 'loaded') return;
    this._cancelling.add(taskId);
    this.show();
    try {
      const response = await createRestClient().post<{ error?: string }>(`/tasks/${encodeURIComponent(taskId)}/cancel`,
        { reason: 'from the board' });
      if (response.ok && this._state.kind === 'loaded') {
        this._state = {
          kind: 'loaded',
          tasks: this._state.tasks.map((t) => (t.id === taskId
            ? { ...t, status: 'Cancelled', state: 'cancelled', blocked: null, errorMessage: 'Cancelled: from the board' } : t)),
        };
        void needsYouStore.refresh();
      } else if (!response.ok) {
        this._cancelErrors.set(taskId, `Could not cancel it: ${response.data?.error ?? `the server answered ${response.status}`}.`);
      }
    } catch (error) {
      this._cancelErrors.set(taskId, `Could not cancel it: ${error instanceof Error ? error.message : String(error)}`);
    }
    this._cancelling.delete(taskId);
    this._confirmingCancel.delete(taskId);
    if (this.isConnected) this.show();
  }

  /** Put a failed task back to To do; the server resets it where Drake works from (TASK-153). */
  private async retry(taskId: string): Promise<void> {
    if (this._retrying.has(taskId) || this._state.kind !== 'loaded') return;
    this._retrying.add(taskId);
    this._retryErrors.delete(taskId);
    this.show();
    try {
      const response = await createRestClient().post<{ status?: string; error?: string }>(`/tasks/${encodeURIComponent(taskId)}/retry`);
      if (response.ok && this._state.kind === 'loaded') {
        this._state = {
          kind: 'loaded',
          tasks: this._state.tasks.map((t) => (t.id === taskId ? { ...t, status: 'Unassigned', state: 'to do', errorMessage: null } : t)),
        };
        void needsYouStore.refresh(); // a retried task no longer needs the person (TASK-147)
      } else if (!response.ok) {
        this._retryErrors.set(taskId, response.data?.error ?? `Retry failed: the server answered ${response.status}.`);
      }
    } catch (error) {
      this._retryErrors.set(taskId, `Retry failed: ${error instanceof Error ? error.message : String(error)}`);
    }
    this._retrying.delete(taskId);
    if (this.isConnected) this.show();
  }
}

define('kobold-board-tab', BoardTab);
