import { Injectable, computed, signal } from '@angular/core';

export type Status = 'pending' | 'queued' | 'building' | 'starting' | 'succeeded' | 'failed' | 'rejected' | 'superseded';
export interface AppInfo {
  id: number; fullName: string; slug: string; branch: string; dockerfile: string; context: string; port: number; memoryMb: number;
  dataPath: string | null; env: string[]; currentSha: string | null; checkError: string | null; checkedAt: string | null; state: string;
  subdomain: string | null; suggestedSubdomain: string; publicDomain: string | null; runningPort: number | null; savedDockerfile: boolean; lastEvent: AppEvent | null;
}
export interface AppEvent { at: string; who: string; action: string; ok: boolean; sha: string | null; message: string | null; author: string | null; detail: string | null; deploymentId: string | null; }
export interface AppUse { cpu: (number | null)[]; cpuNow: number; memoryMb: number; up: string | null; }
export interface Metrics { cpu: (number | null)[]; cpuNow: number; memTotalMb: number; memUsedMb: number; apps: Record<number, AppUse>; }
export interface Deployment {
  id: string; appId: number; fullName: string; branch: string; sha: string; baseSha: string | null; message: string; author: string; commitCount: number;
  files: { name: string; status: string; additions: number; deletions: number }[]; status: Status; createdAt: string; decidedBy: string | null; finishedAt: string | null; error: string | null; warning: string | null; missingDockerfile: boolean;
}
export interface Repo { id: number; fullName: string; private: boolean; defaultBranch: string; pushedAt: string | null; added: boolean; }
export interface Audit { at: string; who: string; action: string; target: string; ok: boolean; }
interface State { apps: AppInfo[]; deployments: Deployment[]; maxMemoryMb: number; vmMemoryMb: number; baseDomain: string | null; }

export interface Draft { candidates: { key: string; label: string }[]; chosen: string; dockerfile: string; dataPath: string | null; memoryMb: number | null; notes: string[]; inRepository: boolean; }
export class ApiError extends Error { constructor(message: string, readonly status: number) { super(message); } }

@Injectable({ providedIn: 'root' })
export class Api {
  readonly user = signal<string | null | undefined>(undefined); // undefined: still checking
  readonly state = signal<State | null>(null);
  readonly metrics = signal<Metrics | null>(null);
  readonly offline = signal<string | null>(null);
  readonly pending = computed(() => this.state()?.deployments.filter(d => d.status === 'pending') ?? []);
  readonly running = computed(() => this.state()?.deployments.filter(d => ['queued', 'building', 'starting'].includes(d.status)) ?? []);

  async call<T = void>(method: string, path: string, body?: unknown): Promise<T> {
    let res: Response;
    try {
      res = await fetch(path, {
        method, credentials: 'same-origin', cache: 'no-store',
        headers: { ...(method !== 'GET' ? { 'X-Ithaca': '1' } : {}), ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}) },
        body: body !== undefined ? JSON.stringify(body) : undefined,
      });
    } catch { throw new ApiError('Cannot reach the panel. Check your VPN.', 0); }
    if (res.status === 401) { this.user.set(null); throw new ApiError('Your session ended. Sign in again.', 401); }
    if (!res.ok) {
      const j = await res.json().catch(() => null) as { error?: string } | null;
      throw new ApiError(j?.error ?? `The request failed (error ${res.status}).`, res.status);
    }
    return (res.status === 204 ? undefined : await res.json()) as T;
  }

  async start() {
    try { this.user.set((await this.call<{ login: string }>('GET', '/api/me')).login); }
    catch (e) { if ((e as ApiError).status !== 401) { this.user.set(null); this.offline.set((e as Error).message); } return; }
    const loop = async () => {
      if (!this.user()) return;
      if (!document.hidden) await this.refresh();
      setTimeout(loop, this.running().length ? 2000 : 5000);
    };
    void loop();
    const measure = async () => {
      if (!this.user()) return;
      if (!document.hidden) await this.measure();
      setTimeout(measure, 10_000);
    };
    void measure();
  }
  async refresh() {
    try { this.state.set(await this.call<State>('GET', '/api/state')); this.offline.set(null); }
    catch (e) { if ((e as ApiError).status !== 401) this.offline.set((e as Error).message); }
  }
  /** Charts are extra: if they fail, the rest of the panel keeps working. */
  async measure() { try { this.metrics.set(await this.call<Metrics>('GET', '/api/metrics')); } catch { /* next time */ } }
  async logout() { await this.call('POST', '/auth/logout'); this.user.set(null); this.state.set(null); }
}
