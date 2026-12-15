/**
 * The Settings tab's decision gate (TASK-023, FEATURE-029): when a person decides instead of the agents. Read from
 * `GET /api/v1/projects/{id}/decision-gate` (the project's overrides, the server default and the policy in force);
 * each knob is a select whose first option follows the server default, and a change sends just that knob through
 * `PATCH …/decision-gate` (null to follow the default again). A refused change puts the select back and says why.
 */

import { define, escapeHtml } from 'birko-web-core';
import { KoboldComponent } from '../components/kobold-component.js';
import { createRestClient } from '../services/http.js';
import { WIDE_MEDIA } from '../services/layout-mode.js';

type Knobs = {
  personDecidesFromPriority: string | null;
  personDecidesBelowConfidence: number | null;
  allowAskHuman: boolean | null;
  maxQuestionsPerTask: number | null;
  decisionTimeoutMinutes: number | null;
  planRevisionApproval: boolean | null;
  taskRefinementApproval: boolean | null;
};
type Gate = { overrides: Knobs; serverDefault: Knobs; effective: Knobs };
type State = { kind: 'loading' } | { kind: 'error'; message: string } | { kind: 'loaded'; gate: Gate };
type KnobName = keyof Knobs;

/** Each knob: its label, what it does, and its values as [sent value, shown text]. */
const KNOBS: Array<{ name: KnobName; label: string; what: string; values: Array<[string | number | boolean, string]>; none: string }> = [
  {
    name: 'personDecidesFromPriority', label: 'You decide escalations on tasks at', none: 'Off',
    what: 'An escalation on a task at this priority or above comes to you instead of being handled automatically.',
    values: [['Off', 'Off'], ['Critical', 'Critical'], ['High', 'High and above'], ['Normal', 'Normal and above'], ['Low', 'Every priority']],
  },
  {
    name: 'personDecidesBelowConfidence', label: 'You decide when the Kobold’s confidence is below', none: 'Off',
    what: 'An escalation whose latest reflection reports a lower confidence comes to you.',
    values: [[0, 'Off'], [20, '20%'], [30, '30%'], [40, '40%'], [50, '50%'], [70, '70%']],
  },
  {
    name: 'allowAskHuman', label: 'Kobolds may ask you questions', none: 'Yes',
    what: 'Whether a Kobold may stop and ask you (ask_human).',
    values: [[true, 'Yes'], [false, 'No']],
  },
  {
    name: 'maxQuestionsPerTask', label: 'Questions per task', none: 'No limit',
    what: 'How many questions one task may ask in all.',
    values: [[0, 'No limit'], [1, '1'], [2, '2'], [3, '3'], [5, '5'], [10, '10']],
  },
  {
    name: 'decisionTimeoutMinutes', label: 'A waiting escalation or question times out after', none: 'Never',
    what: 'Then an escalation takes its automatic route, a question is answered “no answer”, and a proposed change is applied. Reviews of finished work never time out.',
    values: [[0, 'Never'], [15, '15 minutes'], [60, '1 hour'], [240, '4 hours'], [1440, '1 day']],
  },
  {
    name: 'planRevisionApproval', label: 'You approve plan revisions', none: 'No',
    what: 'When an escalation makes the planner revise a task’s plan, the revision waits for you to apply it, reject it or ask for another.',
    values: [[true, 'Yes'], [false, 'No']],
  },
  {
    name: 'taskRefinementApproval', label: 'You approve task refinements', none: 'No',
    what: 'When an escalation makes Wyvern split, rewrite, extend or drop a task, the change waits for you to apply it, reject it or ask for another.',
    values: [[true, 'Yes'], [false, 'No']],
  },
];

function isGate(data: unknown): data is Gate {
  const d = data as Partial<Gate> | null | undefined;
  return !!d && typeof d.overrides === 'object' && !!d.overrides && typeof d.serverDefault === 'object' && !!d.serverDefault;
}

export class DecisionGatePanel extends KoboldComponent {
  private _state: State = { kind: 'loading' };
  private _saving = false;
  private _error: string | null = null;

  static get styles() {
    return `
      :host { display: block; min-width: 0; color: var(--b-text); }
      .panel { max-width: 44rem; margin-top: var(--b-space-md, 0.75rem); padding: var(--b-space-md, 0.75rem) var(--b-space-lg, 1rem);
        background: var(--b-bg-elevated); border: 1px solid var(--b-border); border-radius: var(--b-radius-lg, 0.5rem); }
      @media ${WIDE_MEDIA} { .panel { margin-inline: auto; } } /* centred on a wide screen (TASK-276) */
      h3 { margin: 0; font-size: var(--b-text-base, 0.9375rem); }
      p.what, .row small { font-size: var(--b-text-sm, 0.8125rem); color: var(--b-text-secondary); }
      p.what { margin: var(--b-space-sm, 0.5rem) 0 0; }
      .row { display: grid; grid-template-columns: 1fr auto; gap: 0 var(--b-space-md, 0.75rem); align-items: center;
        margin-top: var(--b-space-sm, 0.5rem); padding-top: var(--b-space-sm, 0.5rem); border-top: 1px solid var(--b-border); }
      .row label { font-size: var(--b-text-sm, 0.8125rem); font-weight: var(--b-font-weight-medium, 500); }
      .row small { grid-column: 1 / -1; }
      select { font: inherit; font-size: var(--b-text-sm, 0.8125rem); color: var(--b-text); background: var(--b-bg);
        border: 1px solid var(--b-border); border-radius: var(--b-radius-md, 0.375rem); padding: 0.25rem 0.5rem; }
      .error { margin: var(--b-space-sm, 0.5rem) 0 0; font-size: var(--b-text-sm, 0.8125rem); color: var(--b-color-danger); }
      .message { color: var(--b-text-secondary); }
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
      const response = await createRestClient().get<Gate>(`/projects/${encodeURIComponent(this.projectId)}/decision-gate`);
      this._state = !response.ok ? { kind: 'error', message: `The server answered ${response.status}.` }
        : isGate(response.data) ? { kind: 'loaded', gate: response.data }
        : { kind: 'error', message: 'The server’s answer was not a decision gate.' };
    } catch (error) {
      this._state = { kind: 'error', message: error instanceof Error ? error.message : String(error) };
    }
    if (this.isConnected) this.update();
  }

  /** Send one knob: its value, or null to follow the server default again. */
  private async save(name: KnobName, value: string | number | boolean | null): Promise<void> {
    if (this._state.kind !== 'loaded' || this._saving) return;
    this._saving = true;
    this._error = null;
    try {
      const response = await createRestClient().patch<Gate>(`/projects/${encodeURIComponent(this.projectId)}/decision-gate`, { [name]: value });
      if (response.ok && isGate(response.data)) this._state = { kind: 'loaded', gate: response.data };
      else this._error = `Could not change it: the server answered ${response.status}.`;
    } catch (error) {
      this._error = `Could not change it: ${error instanceof Error ? error.message : String(error)}`;
    }
    this._saving = false;
    if (this.isConnected) this.update();
  }

  private shown(knob: (typeof KNOBS)[number], value: unknown): string {
    if (value === null || value === undefined) return knob.none;
    return knob.values.find(([v]) => v === value)?.[1] ?? String(value);
  }

  render() {
    const s = this._state;
    if (s.kind === 'loading') return `<section class="panel"><b-spinner></b-spinner></section>`;
    if (s.kind === 'error') return `<section class="panel"><p class="message"><strong>Could not load the decision gate.</strong> ${escapeHtml(s.message)}</p></section>`;
    const { overrides, serverDefault } = s.gate;
    const rows = KNOBS.map((knob) => {
      const own = overrides[knob.name];
      const options = [`<option value=""${own === null ? ' selected' : ''}>Server default (${escapeHtml(this.shown(knob, serverDefault[knob.name]))})</option>`]
        .concat(knob.values.map(([value, text]) =>
          `<option value="${escapeHtml(JSON.stringify(value))}"${own === value ? ' selected' : ''}>${escapeHtml(text)}</option>`));
      return `
        <div class="row">
          <label for="${knob.name}">${escapeHtml(knob.label)}</label>
          <select id="${knob.name}" data-knob="${knob.name}"${this._saving ? ' disabled' : ''}>${options.join('')}</select>
          <small>${escapeHtml(knob.what)}</small>
        </div>`;
    }).join('');
    return `
      <section class="panel" aria-labelledby="gate-title">
        <h3 id="gate-title">When you decide</h3>
        <p class="what">By default the agents handle escalations themselves. Here you choose when they come to you instead.
          A change applies to the next escalation or question; tasks already waiting stay as they are.</p>
        ${rows}
        ${this._error ? `<p class="error" role="alert">${escapeHtml(this._error)}</p>` : ''}
      </section>`;
  }

  protected onUpdated() {
    for (const select of this.$$<HTMLSelectElement>('select[data-knob]')) {
      // The state decides what each select shows: after a refused change the markup is unchanged, and the browser
      // would otherwise keep the choice that was refused
      if (this._state.kind === 'loaded') {
        const own = this._state.gate.overrides[select.dataset.knob as KnobName];
        select.value = own === null || own === undefined ? '' : JSON.stringify(own);
      }
      this.listen(select, 'change', () => {
        const name = select.dataset.knob as KnobName;
        void this.save(name, select.value === '' ? null : JSON.parse(select.value));
      });
    }
  }
}

define('kobold-decision-gate-panel', DecisionGatePanel);
