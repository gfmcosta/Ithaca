export interface Shape { line: string; fill: string; }

/** A smooth line through one value per minute. Minutes without data leave a gap instead of a false zero. */
export function shape(values: (number | null)[], max: number, w: number, h: number): Shape {
  const runs: [number, number][][] = []; let run: [number, number][] = [];
  values.forEach((v, i) => {
    if (v === null) { if (run.length) runs.push(run); run = []; return; }
    run.push([i / Math.max(values.length - 1, 1) * w, h - 2 - Math.min(v / max, 1) * (h - 6)]);
  });
  if (run.length) runs.push(run);
  const y = (n: number) => Math.max(1, Math.min(h - 1, n)).toFixed(1);
  let line = '', fill = '';
  for (let p of runs) {
    if (p.length === 1) p = [[Math.max(p[0][0] - w / 60, 0), p[0][1]], p[0]];
    let d = `M${p[0][0].toFixed(1)} ${y(p[0][1])}`;
    for (let i = 0; i < p.length - 1; i++) {
      const a = p[Math.max(i - 1, 0)], b = p[i], c = p[i + 1], e = p[Math.min(i + 2, p.length - 1)];
      d += `C${(b[0] + (c[0] - a[0]) / 6).toFixed(1)} ${y(b[1] + (c[1] - a[1]) / 6)} ${(c[0] - (e[0] - b[0]) / 6).toFixed(1)} ${y(c[1] - (e[1] - b[1]) / 6)} ${c[0].toFixed(1)} ${y(c[1])}`;
    }
    line += d; fill += `${d}V${h}H${p[0][0].toFixed(1)}Z`;
  }
  return { line, fill };
}
