// What a frame costs, on the client's own clock.
//
// The server's `Perf stats` line says how fast the world is ticking; it cannot say
// why the picture froze.  A frame is eleven stages and the browser's own work
// (script, style, layout, paint, GPU) happens after them, so a hitch has three
// possible owners - a stage, the browser, or the wire - and telling them apart
// needs numbers taken inside the frame.
//
// What this records, and nothing else:
//
//   * every frame's interval and every stage's own cost, in a ring buffer, so a
//     report is a window (the last ten seconds by default) and not a lifetime;
//   * a hitch: any frame longer than `HITCH_MS`, with the stage that was running
//     and what was on screen at that moment - the number of rounds, hulls and
//     particles is what ties a 400-munition swarm to a 1 s freeze;
//   * the wire: when the last snapshot arrived and how far apart snapshots are,
//     because a client that has stopped receiving one looks exactly like a client
//     that has stopped drawing.
//
// It is a dev console door (`g.perf`), off unless someone asks it for numbers:
// `g.perf.report()`, `g.perf.reset()`, `g.perf.on = true` for a line every ten
// seconds.  The cost of recording is one `performance.now()` per stage.

const FRAMES = 1200;          // ring size: forty seconds at 30 fps
const STAGES = 12;
const HITCH_MS = 100;         // a frame this long is a visible hitch
const MISSED_MS = 33;         // past this the frame dropped at least one vsync
const AUTO_S = 10;

export class Perf {
  constructor() {
    this.on = false;
    this.costs = new Array(STAGES).fill(0);   // the frame's scratch, reused
    this.lastSnap = -1;
    this.lastAuto = 0;
    this.reset();
  }

  reset() {
    this.frame = new Float32Array(FRAMES);      // interval, ms
    this.work = new Float32Array(FRAMES);       // inside the stages, ms
    this.stage = new Float32Array(FRAMES * STAGES);
    this.count = new Float32Array(FRAMES);      // rounds on screen
    this.units = new Float32Array(FRAMES);      // hulls on screen
    this.n = 0;
    this.head = 0;
    this.hitches = [];
    this.missed = 0;
    this.since = performance.now();
    this.snapshotAt = 0;
    this.snapshotGap = 0;
    this.snapshotMax = 0;
    this.snapshots = 0;
  }

  /// One frame: `ms` is the interval since the last one, `stages` the cost of each
  /// in order, and the two counts what was drawn.
  sample(ms, stages, rounds, units) {
    const i = this.head;
    this.frame[i] = ms;
    this.count[i] = rounds;
    this.units[i] = units;
    let sum = 0;
    for (let s = 0; s < STAGES; s++) {
      const v = s < stages.length ? stages[s] : 0;
      this.stage[i * STAGES + s] = v;
      sum += v;
    }
    this.work[i] = sum;
    this.head = (this.head + 1) % FRAMES;
    if (this.n < FRAMES) this.n++;
    if (ms > MISSED_MS) this.missed++;
    if (ms > HITCH_MS && this.hitches.length < 40) {
      this.hitches.push({
        at: Math.round(performance.now() - this.since),
        ms: Math.round(ms),
        stages: Array.from(stages, (v) => Math.round(v * 10) / 10),
        rounds,
        units,
      });
    }
    if (this.on && performance.now() - this.lastAuto > AUTO_S * 1000) {
      this.lastAuto = performance.now();
      console.log('perf ' + this.line());
    }
  }

  /// A snapshot landed (`view.apply`): how far apart they are, and the worst gap.
  snapshot() {
    const now = performance.now();
    if (this.snapshotAt) {
      this.snapshotGap = now - this.snapshotAt;
      if (this.snapshotGap > this.snapshotMax) this.snapshotMax = this.snapshotGap;
      this.snapshots++;
    }
    this.snapshotAt = now;
  }

  /// The frame's summary over the whole ring, sorted, so the tail is visible.
  stats() {
    const n = this.n;
    if (!n) return null;
    const f = Array.from(this.frame.slice(0, n)).sort((a, b) => a - b);
    const w = Array.from(this.work.slice(0, n)).sort((a, b) => a - b);
    const q = (a, p) => a[Math.min(a.length - 1, Math.floor(a.length * p))];
    return {
      n,
      fps: Math.round(1000 / (f.reduce((s, v) => s + v, 0) / n)),
      frame: { p50: q(f, 0.5), p95: q(f, 0.95), p99: q(f, 0.99), max: f[n - 1] },
      work: { p50: q(w, 0.5), p95: q(w, 0.95), p99: q(w, 0.99), max: w[n - 1] },
      missed: this.missed,
      hitching: this.hitches.length,
      snapshots: this.snapshots,
      snapshotGap: Math.round(this.snapshotGap),
      snapshotMax: Math.round(this.snapshotMax),
    };
  }

  /// Per-stage medians and worsts over the ring: which of the eleven.
  stageStats(names) {
    const n = this.n;
    if (!n) return [];
    const out = [];
    for (let s = 0; s < STAGES; s++) {
      const col = new Float32Array(n);
      for (let i = 0; i < n; i++) col[i] = this.stage[i * STAGES + s];
      const sorted = Array.from(col).sort((a, b) => a - b);
      const total = col.reduce((a, b) => a + b, 0);
      out.push({
        stage: names[s] || String(s),
        avg: Math.round((total / n) * 100) / 100,
        p95: Math.round(sorted[Math.floor(n * 0.95)] * 100) / 100,
        max: Math.round(sorted[n - 1] * 100) / 100,
      });
    }
    return out.sort((a, b) => b.avg - a.avg);
  }

  line() {
    const s = this.stats();
    if (!s) return 'no frames yet';
    return `fps ${s.fps}  frame p50 ${s.frame.p50.toFixed(1)} p95 ${s.frame.p95.toFixed(1)}`
           + ` p99 ${s.frame.p99.toFixed(1)} max ${s.frame.max.toFixed(1)} ms`
           + `  work p50 ${s.work.p50.toFixed(1)} max ${s.work.max.toFixed(1)} ms`
           + `  missed ${s.missed}/${s.n}  hitches ${s.hitching}`
           + `  snapshots ${s.snapshots} gap ${s.snapshotGap}/${s.snapshotMax} ms`;
  }

  /// The full report: the line above, the stage table, and every hitch.
  report(stageNames = []) {
    console.log('=== client perf (' + this.n + ' frames) ===');
    console.log(this.line());
    const st = this.stageStats(stageNames);
    console.log('stage        avg ms  p95    max');
    for (const r of st) {
      console.log(`  ${r.stage.padEnd(10)} ${String(r.avg).padStart(6)} ${String(r.p95).padStart(6)}`
                  + ` ${String(r.max).padStart(6)}`);
    }
    if (this.hitches.length) {
      console.log('hitches:');
      for (const h of this.hitches) {
        console.log(`  t+${h.at}ms ${h.ms} ms  rounds ${h.rounds} units ${h.units}`,
                    h.stages);
      }
    }
    return st;
  }
}
