import { Component, computed, effect, inject, signal, untracked } from '@angular/core';
import { DatePipe, DecimalPipe } from '@angular/common';
import { Api, AppEvent, AppInfo, Deployment, Status } from './api';
import { shape } from './chart';
import { Ship, Sky, ThemeSwitch, Waves } from './scene';
import { AuditDialog, CodeDialog, DockerfileDialog, LogDialog, RepoPicker, SettingsDialog, Target } from './dialogs';

const LABEL: Record<Status, string> = { pending: 'Waiting', queued: 'Queued', building: 'Building', starting: 'Starting', succeeded: 'Deployed', failed: 'Failed', rejected: 'Turned away', superseded: 'Superseded' };
type Ask = { title: string; intro?: string; action: string; targets: Target[]; danger?: boolean; askData?: boolean; noCode?: boolean; run: (code: string, data: boolean) => Promise<void> };
type Mooring = { key: string; app: AppInfo; name: string; kind: 'moored' | 'arriving' | 'distress'; color: string; size: number; sink: number; note: string; full: boolean };
type Sort = 'name' | 'cpu' | 'memory' | 'event';
const VERSION = '2.1.0';
/** One colour per app, shared by its sail, charts and place in the memory bar. Amber means "waiting for you", orange "nearly full". */
const SAILS = [1, 2, 3, 4, 5, 6].map(n => `var(--sail-${n})`);
const EVENTS: Record<string, string> = {
  'deploy finished': 'Deployed', 'deploy failed': 'Deploy failed', 'deploy rejected': 'Turned away', 'deploy approved': 'Let in', 'deploy repeated': 'Deploy again', 'repository added': 'Added',
  'app stopped': 'Stopped', 'app started': 'Started', 'app restarted': 'Restarted', 'process killed': 'Process killed', 'address published': 'Published', 'address removed': 'Taken offline',
};

@Component({ selector: 'app-root', imports: [DatePipe, DecimalPipe, Sky, Waves, Ship, ThemeSwitch, AuditDialog, CodeDialog, RepoPicker, SettingsDialog, LogDialog, DockerfileDialog], templateUrl: './app.html' })
export class App {
  api = inject(Api); label = LABEL; version = VERSION; steps: Status[] = ['queued', 'building', 'starting'];
  loginError = new URLSearchParams(location.search).has('error');
  picked = signal(new Set<string>()); ask = signal<Ask | null>(null); adding = signal(false); settings = signal<AppInfo | null>(null); docker = signal<AppInfo | null>(null);
  log = signal<{ title: string; path: string } | null>(null); audit = signal(false); events = signal<{ id: number; list: AppEvent[]; error: string; all: boolean } | null>(null);
  notice = signal<{ text: string; bad: boolean } | null>(null); open = signal<number | null>(null); q = signal(''); sort = signal<Sort>('name');

  chosen = computed(() => this.api.pending().filter(d => this.picked().has(d.id)));
  allApps = computed(() => this.api.state()?.apps ?? []);
  colors = computed(() => new Map([...this.allApps()].sort((a, b) => a.id - b.id).map((a, i) => [a.id, SAILS[i % SAILS.length]])));
  apps = computed(() => {
    const at = (a: AppInfo) => a.lastEvent ? Date.parse(a.lastEvent.at) : 0;
    const by: Record<Sort, (a: AppInfo, b: AppInfo) => number> = { name: () => 0, cpu: (a, b) => (this.use(b)?.cpuNow ?? -1) - (this.use(a)?.cpuNow ?? -1), memory: (a, b) => (this.use(b)?.memoryMb ?? -1) - (this.use(a)?.memoryMb ?? -1), event: (a, b) => at(b) - at(a) };
    return this.allApps().filter(a => this.matches(a.fullName)).sort((a, b) => by[this.sort()](a, b) || this.name(a).localeCompare(this.name(b)) || a.fullName.localeCompare(b.fullName));
  });

  /** The harbour: a ship per running app, and an amber one for each request. Fuller memory sits lower in the water. */
  fleet = computed(() => {
    const ship = (app: AppInfo, kind: Mooring['kind'], note: string, key: string, full = false): Mooring => ({ key, app, name: this.name(app), kind, note, full, color: this.colors().get(app.id)!, size: app.memoryMb > 256 ? 1.25 : app.memoryMb > 128 ? 1.12 : 1, sink: Math.round(this.fill(app) * 12) });
    const here = this.allApps().filter(a => a.state === 'running' || a.state === 'restarting').map(a => a.state === 'restarting' ? ship(a, 'distress', 'keeps crashing', `${a.id}`) : ship(a, 'moored', this.memoryText(a), `${a.id}`, this.fill(a) >= .9));
    const steps: Partial<Record<Status, string>> = { pending: 'asks to enter', queued: 'next to dock', building: 'building', starting: 'docking' };
    const coming = [...this.api.running(), ...this.api.pending()].map(d => ({ d, a: this.appOf(d) })).filter(x => x.a).map(x => ship(x.a!, 'arriving', steps[x.d.status]!, x.d.id));
    return [...here, ...coming];
  });

  cpu = computed(() => {
    const m = this.api.metrics(); if (!m) return null;
    const known = m.cpu.filter(v => v !== null); const peak = Math.max(0, ...known);
    return { now: Math.round(m.cpuNow), peak: Math.round(peak), minutes: known.length, ...shape(m.cpu, Math.max(peak, 25), 580, 120) };
  });
  /** One scale for all apps, so their lines can be compared. */
  sparks = computed(() => {
    const m = this.api.metrics(); const all = Object.entries(m?.apps ?? {}); const max = Math.max(10, ...all.flatMap(([, a]) => a.cpu.filter(v => v !== null)));
    return new Map(all.map(([id, a]) => [+id, shape(a.cpu, max, 160, 36)]));
  });
  memory = computed(() => {
    const m = this.api.metrics(); if (!m?.memTotalMb) return null;
    const on = this.allApps().filter(a => this.use(a)).map(a => ({ app: a, name: this.name(a), mb: this.use(a)!.memoryMb, color: this.colors().get(a.id)! })).sort((a, b) => b.mb - a.mb);
    const top = on.slice(0, 6), rest = on.slice(6).reduce((n, a) => n + a.mb, 0); const share = (mb: number) => mb / m.memTotalMb * 100;
    const system = Math.max(0, m.memUsedMb - on.reduce((n, a) => n + a.mb, 0));
    // Only apps that are not running yet need new room.
    const waiting = new Set([...this.api.pending(), ...this.api.running()].map(d => d.appId)); const coming = this.allApps().filter(a => a.state === 'none' && waiting.has(a.id)); const next = coming.reduce((n, a) => n + a.memoryMb, 0);
    const limits = this.allApps().filter(a => a.state === 'running' || a.state === 'restarting').reduce((n, a) => n + a.memoryMb, 0) + next;
    return { used: this.size(m.memUsedMb), total: this.size(m.memTotalMb), system: share(system), apps: top.map(a => ({ ...a, share: share(a.mb) })), rest: share(rest), others: on.length - top.length, next: Math.min(share(next), Math.max(0, 100 - share(m.memUsedMb))), nextMb: next, coming, limits, over: limits > m.memTotalMb, room: next > m.memTotalMb - m.memUsedMb, totalMb: m.memTotalMb };
  });

  constructor() {
    if (this.loginError) history.replaceState(null, '', '/');
    void this.api.start();
    effect(() => { const n = this.api.pending().length; document.title = n ? `(${n}) Ithaca` : 'Ithaca'; });
    // Reads the log of the open app again whenever something new happens to it.
    const newest = computed(() => this.allApps().find(a => a.id === this.open())?.lastEvent?.at);
    effect(() => { const id = this.open(); newest(); if (id !== null) untracked(() => void this.loadEvents(id)); });
  }

  private matches = (name: string) => name.toLowerCase().includes(this.q().trim().toLowerCase());
  name = (a: AppInfo) => a.fullName.split('/')[1];
  owner = (a: AppInfo) => a.fullName.split('/')[0];
  use = (a: AppInfo) => this.api.metrics()?.apps[a.id];
  fill = (a: AppInfo) => Math.min((this.use(a)?.memoryMb ?? 0) / a.memoryMb, 1);
  size = (mb: number) => mb >= 1000 ? `${(mb / 1024).toFixed(1)} GB` : `${mb} MB`;
  memoryText = (a: AppInfo) => { const u = this.use(a); return u ? `${u.memoryMb} of ${a.memoryMb} MB` : `up to ${a.memoryMb} MB`; };
  eventText = (e: AppEvent) => EVENTS[e.action] ?? e.action[0].toUpperCase() + e.action.slice(1);
  eventNote = (e: AppEvent) => e.sha ? `commit ${this.short(e.sha)}` : e.detail ?? `by ${e.who}`;
  day = (iso: string) => { const d = new Date(iso), n = new Date(); const days = Math.round((new Date(n.getFullYear(), n.getMonth(), n.getDate()).getTime() - new Date(d.getFullYear(), d.getMonth(), d.getDate()).getTime()) / 864e5); return days === 0 ? 'Today' : days === 1 ? 'Yesterday' : ''; };
  short = (s: string | null) => s?.slice(0, 7) ?? '';
  title = (m: string) => m.split('\n')[0];
  isRisky = (n: string) => /(^|\/)(Dockerfile[^/]*|\.dockerignore|package\.json|nuget\.config|\.npmrc)$|\.(csproj|props|targets|sh)$/i.test(n);
  files = (d: Deployment) => [...d.files].sort((a, b) => +this.isRisky(b.name) - +this.isRisky(a.name));
  appOf = (d: Deployment) => this.allApps().find(a => a.id === d.appId);
  deployment = (id: string) => this.api.state()?.deployments.find(d => d.id === id);
  newest = (a: AppInfo) => this.api.state()?.deployments.find(d => d.appId === a.id);
  needsDockerfile = (d: Deployment) => { const a = this.appOf(d); return d.missingDockerfile && a && !a.savedDockerfile ? a : null; };
  link = (d: Deployment) => `https://github.com/${d.fullName}/` + (d.baseSha ? `compare/${d.baseSha}...${d.sha}` : `commit/${d.sha}`);
  dockerfile = (d: Deployment) => `https://github.com/${d.fullName}/blob/${d.sha}/${this.appOf(d)?.dockerfile ?? 'Dockerfile'}`;
  stateText = (a: AppInfo) => ({ running: 'Running', none: 'Not deployed', restarting: 'Crash looping', exited: 'Stopped' })[a.state] ?? a.state;
  stepDone = (d: Deployment, s: Status) => this.steps.indexOf(s) < this.steps.indexOf(d.status);
  pick(id: string) { this.picked.update(s => { const n = new Set(s); n.has(id) ? n.delete(id) : n.add(id); return n; }); }
  toggle(id: number) { this.open.update(o => o === id ? null : id); }
  private async loadEvents(id: number) {
    const all = this.events()?.id === id && this.events()!.all;
    try { const list = await this.api.call<AppEvent[]>('GET', `/api/apps/${id}/events`); if (this.open() === id) this.events.set({ id, list, error: '', all }); }
    catch (e) { if (this.open() === id) this.events.set({ id, list: [], error: (e as Error).message, all }); }
  }
  showAll() { this.events.update(e => e && { ...e, all: true }); }
  /** From a ship to the place where something can be done about it. */
  sail(s: Mooring) { if (s.kind === 'arriving') { const el = document.getElementById('req-' + s.app.id); el?.scrollIntoView({ block: 'center' }); el?.focus({ preventScroll: true }); } else this.show(s.app); }
  show(a: AppInfo) { this.q.set(''); this.open.set(a.id); setTimeout(() => { const el = document.getElementById('app-' + a.id); el?.scrollIntoView({ block: 'center' }); el?.focus(); }); }

  private async act(f: () => Promise<unknown>, done = '') { this.notice.set(null); try { await f(); await this.api.refresh(); if (done) this.notice.set({ text: done, bad: false }); } catch (e) { this.notice.set({ text: (e as Error).message, bad: true }); } }
  private post = (p: string, b: unknown = {}) => this.api.call('POST', p, b);

  approve(list: Deployment[]) {
    const items = list.map(d => ({ id: d.id, sha: d.sha }));
    this.ask.set({ title: list.length > 1 ? `Let ${list.length} apps in` : 'Let it in', intro: 'Builds this exact commit and runs it on your server.', action: list.length > 1 ? `Let ${list.length} in` : 'Let it in',
      targets: list.map(d => ({ name: d.fullName, sha: this.short(d.sha), note: this.title(d.message) + (this.goesTo(d) ? `. Goes live at ${this.goesTo(d)}` : '') })),
      run: async code => { await this.post('/api/deployments/approve', { items, code }); this.picked.set(new Set()); this.notice.set(null); await this.api.refresh(); } });
  }
  repeat(d: Deployment) {
    this.ask.set({ title: 'Deploy again', intro: 'Rebuilds this commit and replaces the version that is running.', action: 'Deploy', targets: [{ name: d.fullName, sha: this.short(d.sha), note: this.title(d.message) }],
      run: async code => { await this.post(`/api/deployments/${d.id}/repeat`, { code }); await this.api.refresh(); } });
  }
  startApp(a: AppInfo) { this.ask.set({ title: 'Start app', action: 'Start', targets: [{ name: a.fullName, sha: this.short(a.currentSha) }], run: async code => { await this.post(`/api/apps/${a.id}/start`, { code }); await this.api.refresh(); } }); }
  stop(a: AppInfo) { this.ask.set({ title: 'Stop app', intro: 'The site goes down until you start it again, which asks for your code.', action: 'Stop', noCode: true, targets: [{ name: a.fullName }], run: async () => { await this.post(`/api/apps/${a.id}/stop`); await this.api.refresh(); } }); }
  removeApp(a: AppInfo) {
    this.ask.set({ title: 'Remove app', intro: 'Deletes the container, images, settings, variables and public address. The GitHub repository is not touched.', action: 'Remove', danger: true, askData: !!a.dataPath, targets: [{ name: a.fullName }],
      run: async (code, deleteData) => { await this.post(`/api/apps/${a.id}/remove`, { code, deleteData }); await this.api.refresh(); } });
  }
  /** Address set in Settings, whether or not it is live yet. */
  wanted = (a: AppInfo) => { const b = this.api.state()?.baseDomain; return b && a.subdomain ? `${a.subdomain}.${b}` : null; };
  goesTo = (d: Deployment) => { const a = this.appOf(d); return a ? this.wanted(a) : null; };
  publish(a: AppInfo) {
    this.ask.set({ title: 'Publish app', intro: 'Anyone on the internet will be able to open it.', action: 'Publish', targets: [{ name: a.fullName, note: this.wanted(a) ?? '' }],
      run: async code => { await this.post(`/api/apps/${a.id}/publish`, { code }); await this.api.refresh(); } });
  }
  unpublish(a: AppInfo) { this.ask.set({ title: 'Take offline', intro: 'Removes the public address. The app keeps running and later deploys stay private.', action: 'Take offline', noCode: true, targets: [{ name: a.fullName, note: a.publicDomain ?? '' }], run: async () => { await this.post(`/api/apps/${a.id}/unpublish`); await this.api.refresh(); } }); }
  reject(d: Deployment) { void this.act(() => this.post(`/api/deployments/${d.id}/reject`), `Turned away ${d.fullName} ${this.short(d.sha)}. If you change your mind, it is in the app's log.`); }
  async check(a: AppInfo) {
    const had = this.api.pending().some(d => d.appId === a.id);
    await this.act(() => this.post(`/api/apps/${a.id}/check`));
    if (!this.notice()) this.notice.set({ bad: false, text: this.api.pending().some(d => d.appId === a.id) && !had ? `There is a new commit in ${a.fullName}.` : `No new commits in ${a.fullName}.` });
  }
}
