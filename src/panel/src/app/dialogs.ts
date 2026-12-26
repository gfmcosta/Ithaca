import { AfterViewInit, Component, ElementRef, OnDestroy, computed, inject, input, output, signal, viewChild } from '@angular/core';
import { DatePipe } from '@angular/common';
import { Api, AppInfo, Audit, Deployment, Draft, Repo } from './api';

/** A window on top of the native <dialog>: focus trap, Esc and inert background come from the browser. */
@Component({
  selector: 'app-modal',
  template: `<dialog #d (close)="closed.emit()" (cancel)="busy() && $event.preventDefault()" [class.wide]="wide()" aria-labelledby="modal-title">
    <header><h2 id="modal-title">{{ title() }}</h2><button type="button" class="quiet" (click)="d.close()" [disabled]="busy()">Close</button></header>
    <ng-content /></dialog>`,
})
export class Modal implements AfterViewInit {
  title = input.required<string>(); wide = input(false); busy = input(false); closed = output();
  private d = viewChild.required<ElementRef<HTMLDialogElement>>('d');
  ngAfterViewInit() { this.d().nativeElement.showModal(); }
}

export interface Target { name: string; sha?: string; note?: string; }

/** Asks for the six-digit code before anything that runs code on the server. */
@Component({
  selector: 'app-code', imports: [Modal],
  template: `<app-modal [title]="title()" [busy]="busy()" (closed)="closed.emit()">
    <form (submit)="go($event)">
      @if (intro()) { <p>{{ intro() }}</p> }
      <ul class="targets">@for (t of targets(); track t.name) { <li><strong>{{ t.name }}</strong> @if (t.sha) { <code>{{ t.sha }}</code> } @if (t.note) { <span class="note">{{ t.note }}</span> }</li> }</ul>
      @if (askData()) { <label class="option"><input type="checkbox" [checked]="data()" (change)="data.set(!data())"> Also delete the stored data (this cannot be undone)</label> }
      @if (needsCode()) { <label class="field">Code from your authenticator app
        <input class="code-input" type="text" inputmode="numeric" autocomplete="one-time-code" maxlength="6" pattern="[0-9]{6}" required autofocus [value]="code()" (input)="code.set($any($event.target).value.trim())">
      </label> }
      @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
      <footer><button class="primary" [class.danger]="danger()" [disabled]="busy() || (needsCode() && code().length !== 6)">{{ busy() ? 'Sending…' : action() }}</button></footer>
    </form></app-modal>`,
})
export class CodeDialog {
  title = input.required<string>(); action = input.required<string>(); targets = input.required<Target[]>(); intro = input(''); needsCode = input(true); danger = input(false); askData = input(false);
  run = input.required<(code: string, data: boolean) => Promise<void>>(); closed = output();
  code = signal(''); data = signal(false); busy = signal(false); error = signal('');
  async go(e: Event) {
    e.preventDefault(); this.busy.set(true); this.error.set('');
    try { await this.run()(this.code(), this.data()); this.closed.emit(); }
    catch (x) { this.error.set((x as Error).message); this.code.set(''); }
    finally { this.busy.set(false); }
  }
}

@Component({
  selector: 'app-repos', imports: [Modal, DatePipe],
  template: `<app-modal title="Add repositories" [wide]="true" [busy]="busy()" (closed)="closed.emit()">
    <div class="filters">
      <label class="field">Search<input type="search" autofocus [value]="q()" (input)="q.set($any($event.target).value)"></label>
      <label class="field">Account<select (change)="owner.set($any($event.target).value)"><option value="">All</option>@for (o of owners(); track o) { <option [value]="o">{{ o }}</option> }</select></label>
    </div>
    @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
    @if (!repos()) { @if (!error()) { <p class="empty">Reading your repositories from GitHub…</p> } }
    @else if (!shown().length) { <p class="empty">Nothing found. If a repository is missing, install the GitHub App on that account and give it access.</p> }
    @else {
      <label class="option all"><input type="checkbox" [checked]="allChecked()" (change)="toggleAll()"> Select all shown</label>
      <ul class="repos">@for (r of shown(); track r.id) {
        <li><label [class.used]="r.added"><input type="checkbox" [disabled]="r.added" [checked]="r.added || sel().has(r.id)" (change)="toggle(r.id)">
          <span class="name">{{ r.fullName }}</span><span class="note">{{ r.added ? 'already added' : r.private ? 'private' : 'public' }}</span><span class="note">{{ r.pushedAt | date: 'd MMM y' }}</span></label></li> }
      </ul> }
    <footer><span class="note">Adding does not deploy anything: it only creates requests.</span><button type="button" class="primary" [disabled]="!sel().size || busy()" (click)="add()">{{ busy() ? 'Adding…' : 'Add ' + (sel().size || '') }}</button></footer>
  </app-modal>`,
})
export class RepoPicker {
  private api = inject(Api); closed = output();
  repos = signal<Repo[] | null>(null); q = signal(''); owner = signal(''); sel = signal(new Set<number>()); busy = signal(false); error = signal('');
  owners = computed(() => [...new Set((this.repos() ?? []).map(r => r.fullName.split('/')[0]))].sort());
  shown = computed(() => (this.repos() ?? []).filter(r => (!this.owner() || r.fullName.startsWith(this.owner() + '/')) && r.fullName.toLowerCase().includes(this.q().trim().toLowerCase())));
  allChecked = computed(() => { const f = this.shown().filter(r => !r.added); return f.length > 0 && f.every(r => this.sel().has(r.id)); });
  constructor() { this.api.call<Repo[]>('GET', '/api/repos').then(r => this.repos.set(r), e => this.error.set(e.message)); }
  toggle(id: number) { this.sel.update(s => { const n = new Set(s); n.has(id) ? n.delete(id) : n.add(id); return n; }); }
  toggleAll() { const all = this.allChecked(); this.sel.update(s => { const n = new Set(s); for (const r of this.shown()) if (!r.added) all ? n.delete(r.id) : n.add(r.id); return n; }); }
  async add() {
    this.busy.set(true); this.error.set('');
    try { await this.api.call('POST', '/api/apps', { repoIds: [...this.sel()] }); await this.api.refresh(); this.closed.emit(); }
    catch (e) { this.error.set((e as Error).message); } finally { this.busy.set(false); }
  }
}

@Component({
  selector: 'app-settings', imports: [Modal],
  template: `<app-modal [title]="app().fullName" [wide]="true" [busy]="busy()" (closed)="closed.emit()">
    <form #f (submit)="save($event, f)">
      <div class="grid">
        @if (base(); as b) { <label class="field span2">Public address<span class="suffix"><input name="subdomain" autocapitalize="none" spellcheck="false" placeholder="leave empty to keep it private" [value]="app().suggestedSubdomain" [attr.aria-invalid]="field() === 'subdomain' || null"><span>.{{ b }}</span></span>@if (field() === 'subdomain') { <span class="error" role="alert">{{ error() }}</span> }</label> }
        <label class="field">Branch<input name="branch" required [value]="app().branch" [attr.aria-invalid]="field() === 'branch' || null">@if (field() === 'branch') { <span class="error" role="alert">{{ error() }}</span> }</label>
        <label class="field">Port inside the container<input name="port" type="number" min="1" max="65535" required [value]="app().port" [attr.aria-invalid]="field() === 'port' || null">@if (field() === 'port') { <span class="error" role="alert">{{ error() }}</span> }</label>
        <label class="field">Dockerfile<input name="dockerfile" required [value]="app().dockerfile" [attr.aria-invalid]="field() === 'dockerfile' || null">@if (field() === 'dockerfile') { <span class="error" role="alert">{{ error() }}</span> }</label>
        <label class="field">Project folder<input name="context" required [value]="app().context" [attr.aria-invalid]="field() === 'context' || null">@if (field() === 'context') { <span class="error" role="alert">{{ error() }}</span> }</label>
        <label class="field">Memory limit (MB)<input name="memoryMb" type="number" min="64" [max]="max()" required [value]="app().memoryMb" [attr.aria-invalid]="field() === 'memoryMb' || null">@if (field() === 'memoryMb') { <span class="error" role="alert">{{ error() }}</span> }</label>
        <label class="field">Data folder to keep<input name="dataPath" placeholder="e.g. /app/data" [value]="app().dataPath ?? ''" [attr.aria-invalid]="field() === 'dataPath' || null">@if (field() === 'dataPath') { <span class="error" role="alert">{{ error() }}</span> }</label>
      </div>
      <h3>Environment variables</h3>
      <p class="note">Stored encrypted and never shown again. To change a value, enter the name again.</p>
      <ul class="envs">@for (k of app().env; track k) { <li [class.struck]="removed().has(k)"><code>{{ k }}</code><button type="button" class="quiet" (click)="drop(k)">{{ removed().has(k) ? 'Keep' : 'Remove' }}</button></li> }
        @for (r of rows(); track r) { <li class="new"><input aria-label="Variable name" placeholder="NAME" [name]="'k' + r" autocomplete="off" spellcheck="false"><input aria-label="Value" placeholder="value" type="password" [name]="'v' + r" autocomplete="new-password"></li> }</ul>
      <button type="button" class="quiet" (click)="rows.update(add)">Add variable</button>
      @if (rows().length) { <label class="field">Code from your authenticator app<input class="code-input" name="code" type="text" inputmode="numeric" autocomplete="one-time-code" maxlength="6" pattern="[0-9]{6}"><span class="note">Only needed to set variables, because they can change what an app does.</span></label> }
      @if (error() && !field()) { <p class="error" role="alert">{{ error() }}</p> }
      <footer><span class="note">Changes apply on the next approved deploy.</span><button class="primary" [disabled]="busy()">{{ busy() ? 'Saving…' : 'Save' }}</button></footer>
    </form></app-modal>`,
})
export class SettingsDialog {
  private api = inject(Api); app = input.required<AppInfo>(); max = input.required<number>(); base = input<string | null>(null); closed = output();
  removed = signal(new Set<string>()); rows = signal<number[]>([]); field = signal(''); busy = signal(false); error = signal('');
  add = (r: number[]) => [...r, r.length];
  drop(k: string) { this.removed.update(s => { const n = new Set(s); n.has(k) ? n.delete(k) : n.add(k); return n; }); }
  async save(e: Event, f: HTMLFormElement) {
    e.preventDefault(); this.field.set(''); const d = new FormData(f); const s = (k: string) => String(d.get(k) ?? '').trim(); const setEnv: Record<string, string> = {};
    for (const r of this.rows()) if (s('k' + r)) setEnv[s('k' + r)] = String(d.get('v' + r) ?? '');
    this.busy.set(true); this.error.set('');
    try {
      await this.api.call('PUT', `/api/apps/${this.app().id}`, { branch: s('branch'), dockerfile: s('dockerfile'), context: s('context'), port: +s('port'), memoryMb: +s('memoryMb'), dataPath: s('dataPath') || null, subdomain: this.base() ? s('subdomain') : null, setEnv, removeEnv: [...this.removed()], code: s('code') || null });
      await this.api.refresh(); this.closed.emit();
    } catch (x) {
      const m = (x as Error).message; this.error.set(m);
      const where = ([[/^Branch/, 'branch'], [/^Public address/, 'subdomain'], [/\bport\b/i, 'port'], [/^Dockerfile/, 'dockerfile'], [/^Project folder/, 'context'], [/^Memory/, 'memoryMb'], [/^Data folder/, 'dataPath']] as const).find(([r]) => r.test(m))?.[1] ?? '';
      this.field.set(where); if (where) (f.elements.namedItem(where) as HTMLElement).focus();
    } finally { this.busy.set(false); }
  }
}

@Component({
  selector: 'app-log', imports: [Modal],
  template: `<app-modal [title]="title()" [wide]="true" (closed)="closed.emit()">@if (error()) { <p class="error" role="alert">{{ error() }}</p> }<pre #p tabindex="0">{{ text() || 'Nothing logged yet.' }}</pre></app-modal>`,
})
export class LogDialog implements AfterViewInit, OnDestroy {
  private api = inject(Api); title = input.required<string>(); path = input.required<string>(); closed = output();
  text = signal(''); error = signal(''); private p = viewChild.required<ElementRef<HTMLElement>>('p'); private t?: ReturnType<typeof setTimeout>;
  ngAfterViewInit() { void this.load(); }
  ngOnDestroy() { clearTimeout(this.t); }
  private async load() {
    try {
      const n = (await this.api.call<{ text: string }>('GET', this.path())).text; const el = this.p().nativeElement; const end = el.scrollHeight - el.scrollTop - el.clientHeight < 40;
      this.error.set(''); if (n !== this.text()) { this.text.set(n); if (end) setTimeout(() => el.scrollTop = el.scrollHeight); }
    } catch (e) { this.error.set((e as Error).message); }
    this.t = setTimeout(() => this.load(), 2500);
  }
}

@Component({
  selector: 'app-audit', imports: [Modal, DatePipe],
  template: `<app-modal title="Log of all apps" [wide]="true" (closed)="closed.emit()">
    @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
    @if (list(); as l) {
      <label class="field">Search<input type="search" autofocus [value]="q()" (input)="q.set($any($event.target).value)"></label>
      <ul class="events all-events">@for (x of shown(); track $index) { <li [class.failed]="!x.ok"><span class="when">{{ x.at | date: 'd MMM, HH:mm:ss' }}</span><strong>{{ x.action }}</strong><span class="what">{{ x.target }}<small>by {{ x.who }}</small></span></li> } @empty { <li>Nothing found.</li> }</ul>
      <p class="note">The last {{ l.length }} entries. The complete log is audit.jsonl, in the data volume.</p>
    } @else if (!error()) { <p class="empty" role="status">Reading the log…</p> }</app-modal>`,
})
export class AuditDialog {
  private api = inject(Api); closed = output(); list = signal<Audit[] | null>(null); error = signal(''); q = signal('');
  shown = computed(() => { const q = this.q().trim().toLowerCase(); return (this.list() ?? []).filter(x => `${x.action} ${x.target} ${x.who}`.toLowerCase().includes(q)); });
  constructor() { this.api.call<Audit[]>('GET', '/api/audit').then(l => this.list.set(l), e => this.error.set(e.message)); }
}

/** Opens GitHub's own editor with the file filled in. Needs no permission from the GitHub App: the owner creates the pull request there. */
export const proposeUrl = (a: AppInfo, text: string) => `https://github.com/${a.fullName}/new/${a.branch.split('/').map(encodeURIComponent).join('/')}?filename=${encodeURIComponent(a.dockerfile)}&value=${encodeURIComponent(text)}`;

@Component({
  selector: 'app-dockerfile', imports: [Modal],
  template: `<app-modal [title]="'Dockerfile for ' + app().fullName" [wide]="true" [busy]="busy()" (closed)="closed.emit()">
    @if (done()) {
      <div class="stack">
        <p>{{ queued() ? 'Saved and queued for deploy.' : 'Saved. It is used from the next deploy on.' }}</p>
        @if (warning()) { <p class="error" role="alert">{{ warning() }}</p> }
        @if (prUrl()) { <p>Pull request opened: <a [href]="prUrl()" target="_blank" rel="noopener noreferrer">{{ prUrl() }}</a></p> }
        @else {
          <p>Optional: add it to the repository too, so the project works outside Ithaca. GitHub opens with the file filled in. Commit it to a <strong>new branch</strong> and it becomes a pull request.</p>
          <footer><button type="button" (click)="closed.emit()">Not now</button><a class="btn primary" [href]="propose()" target="_blank" rel="noopener noreferrer">Open pull request on GitHub</a></footer>
        }
      </div>
    } @else if (loading()) { <p class="empty" role="status">Reading the project from GitHub…</p> }
    @else {
      <form (submit)="save($event)">
        @if (fail()) { <p class="error" role="alert">{{ fail() }}</p> }
        @if (draft(); as d) {
          @if (d.candidates.length > 1) { <label class="field">Project<select (change)="load($any($event.target).value)">@for (c of d.candidates; track c.key) { <option [value]="c.key" [selected]="c.key === d.chosen">{{ c.label }}</option> }</select></label> }
          @else { <p>Detected <strong>{{ d.candidates[0].label }}</strong>.</p> }
          @if (d.inRepository) { <p class="note">The repository already has a Dockerfile. If you save this one, Ithaca uses this one instead.</p> }
          @if (d.notes.length) { <ul class="notes">@for (n of d.notes; track n) { <li>{{ n }}</li> }</ul> }
        }
        <label class="field">Dockerfile<textarea class="editor" rows="16" spellcheck="false" autocapitalize="none" required [value]="text()" (input)="text.set($any($event.target).value)"></textarea></label>
        @if (draft()?.dataPath && !app().dataPath) { <label class="option"><input type="checkbox" [checked]="keep()" (change)="keep.set(!keep())"> Keep {{ draft()!.dataPath }} between deploys</label> }
        @if (target(); as t) { <label class="option"><input type="checkbox" [checked]="deploy()" (change)="deploy.set(!deploy())"><span>Approve and deploy commit <code>{{ t.sha.slice(0, 7) }}</code> now</span></label> }
        @if (oneClick()) { <label class="option"><input type="checkbox" [checked]="pr()" (change)="pr.set(!pr())"> Also open a pull request with this file</label> }
        <label class="field">Code from your authenticator app<input class="code-input" type="text" inputmode="numeric" autocomplete="one-time-code" maxlength="6" pattern="[0-9]{6}" required [value]="code()" (input)="code.set($any($event.target).value.trim())"></label>
        @if (error()) { <p class="error" role="alert">{{ error() }}</p> }
        <footer>
          @if (app().savedDockerfile) { <button type="button" class="quiet" (click)="regenerate()">Generate again</button><button type="button" class="quiet" (click)="forget()">Go back to the repository's</button> }
          <button class="primary" [disabled]="busy() || code().length !== 6 || !text().trim()">{{ busy() ? 'Saving…' : deploy() && target() ? 'Save and deploy' : 'Save' }}</button></footer>
      </form>
    }</app-modal>`,
})
export class DockerfileDialog {
  private api = inject(Api); app = input.required<AppInfo>(); latest = input<Deployment | undefined>(); closed = output();
  draft = signal<Draft | null>(null); text = signal(''); loading = signal(true); fail = signal(''); error = signal(''); busy = signal(false); code = signal('');
  deploy = signal(true); keep = signal(true); pr = signal(false); oneClick = signal(false); done = signal(false); queued = signal(false); prUrl = signal(''); warning = signal('');
  /** Newest commit, unless it is already being deployed. */
  target = computed(() => { const d = this.latest(); return d && !['queued', 'building', 'starting'].includes(d.status) && d.branch === this.app().branch ? d : null; });
  propose = computed(() => proposeUrl(this.app(), this.text()));
  private url = () => `/api/apps/${this.app().id}/dockerfile`;
  async ngOnInit() {
    try { const s = await this.api.call<{ text: string | null; oneClick: boolean }>('GET', this.url()); this.oneClick.set(s.oneClick); if (s.text) { this.text.set(s.text); this.loading.set(false); return; } } catch { /* the draft reports the problem */ }
    await this.load();
  }
  regenerate() { void this.load(); }
  async load(project: string | null = null) {
    this.loading.set(true); this.fail.set('');
    try { const d = await this.api.call<Draft>('POST', this.url() + '/draft', { project }); this.draft.set(d); this.text.set(d.dockerfile); }
    catch (e) { this.fail.set((e as Error).message); } finally { this.loading.set(false); }
  }
  async save(e: Event) {
    e.preventDefault(); this.busy.set(true); this.error.set(''); const d = this.draft(); const t = this.target(); const go = this.deploy() && !!t;
    try {
      const r = await this.api.call<{ url: string | null; warning: string | null }>('POST', this.url(), { code: this.code(), text: this.text(), dataPath: this.keep() ? d?.dataPath ?? null : null, memoryMb: d?.memoryMb ?? null, deploy: go, sha: t?.sha ?? null, pullRequest: this.pr() });
      this.queued.set(go); this.prUrl.set(r.url ?? ''); this.warning.set(r.warning ?? ''); this.done.set(true); void this.api.refresh();
    } catch (x) { this.error.set((x as Error).message); this.code.set(''); } finally { this.busy.set(false); }
  }
  async forget() { try { await this.api.call('POST', this.url() + '/forget', {}); await this.api.refresh(); this.closed.emit(); } catch (x) { this.error.set((x as Error).message); } }
}
