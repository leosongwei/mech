// The picture: every row the wire has told us about, and the state those rows are
// drawn with between snapshots.
//
// `absorb` decodes one snapshot frame - the five class blocks, the projectiles,
// the smoke, the minimap's contacts - into the maps and lists the rest of the
// client reads by name.  The rows themselves are laid out in `rows.js`; this file
// is the state they live in, and the one owner of what a frame did *not* mention.
// A unit or a canister is eased towards the newest sample; a round is carried
// past it at its own velocity (`rounds.js`), because a round is never drawn late.

import { wrapPi } from '../core/math.js';
import { readFields } from './codec.js';
import { applyRow, CLASSES, measureAccel, newEntity, newValues, resetRow, ROUND } from './rows.js';
import { Rounds } from './rounds.js';
import { CLOCK, CONTACT_QUANT, CONTACT_STRIDE, HEADER, preamble, SMOKE_STRIDE,
  setBuffer } from './wire.js';

export class View {
  constructor() {
    this.datalink = false;       // the init payload's optional capability declaration
    this.entities = new Map();
    this.rounds = new Rounds();  // the rounds in flight, and the motion they are drawn with
    this.projectiles = this.rounds.list;
    this.smoke = [];            // canisters in flight and deployed puffs
    this.smokeBy = new Map();   // the same rows, by id, for `absorb`'s own lookups
    // the minimap's own list: every unit on the field, updated at 3.75 Hz
    // (`CONTACT_EVERY`), independent of what the snapshot's tier sphere carries
    this.contacts = [];
    this.seq = 0;               // snapshots received, lets the HUD throttle work
    this.tick = 0;              // the server tick the newest frame belongs to
    this.gen = 0;               // the generation a row must carry to stay listed
  }

  // Decode one snapshot body.  The clock block has already been read (`Client`),
  // so `this.tick` is the tick this frame belongs to, and the rows are measured
  // against it.
  absorb(buf) {
    const dv = setBuffer(buf);
    this.seq += 1;
    const gen = ++this.gen;
    let off = HEADER;
    // Each class block is its own preamble (how many of its rows are key rows, and
    // one scale per column) behind `count` rows: deltas for the entities this client
    // already holds, then a whole row for each one it does not (`codec.js`).
    for (let cls = 0; cls < CLASSES.length; cls++) {
      const n = dv.getUint16(CLOCK + cls * 2, true);
      if (n === 0) continue;
      const table = CLASSES[cls];
      const keys = dv.getUint16(off, true);
      const scales = new Array(table.cols);
      for (let c = 0; c < table.cols; c++) scales[c] = dv.getFloat32(off + 2 + c * 4, true);
      off += preamble(table.cols);
      const firstKey = n - keys;
      for (let k = 0; k < n; k++) {
        const id = dv.getUint32(off, true);
        const key = k >= firstKey;
        let e = this.entities.get(id);
        let known = true;
        if (!e) {
          known = false;
          // a delta row is measured against a row this client holds: a delta for an
          // id it has never been told about means the two baselines disagree, and
          // applying it to a zeroed holder draws a hull somewhere it never was
          if (!key) throw new Error(`snapshot: unit ${id} arrived as a delta row with no row to delta against`);
          e = newEntity(id);
          this.entities.set(id, e);
        }
        // a row is decoded into a holder shaped like its class's table, and that
        // holder is the baseline: the class never changes inside a round, but an id
        // handed back to the next round does - and that row is a key row
        if (e.cls !== cls) {
          if (!key) throw new Error(`snapshot: unit ${id} changed class on a delta row`);
          e.v = newValues(cls);
          e.rate = newValues(cls);
          e.cls = cls;
          known = false;
        }
        off = readFields(dv, off + 4, table.fields, scales, e.v, e.rate, key, known);
        resetRow(e, cls);
        applyRow(e, cls, this.datalink);
        measureAccel(e, this.tick);
        e.gen = gen;
      }
    }

    // The round block: the residual codec's preamble (how many of its rows are key
    // rows, and one scale per column), then the rows themselves - deltas for the
    // rounds this client already holds, key rows for the ones it does not.
    const nProj = dv.getUint16(CLOCK + 10, true);
    const scales = new Array(ROUND.cols).fill(0);
    if (nProj > 0) {
      const roundKeys = dv.getUint16(off, true);
      for (let c = 0; c < ROUND.cols; c++) scales[c] = dv.getFloat32(off + 2 + c * 4, true);
      off += preamble(ROUND.cols);
      off = this.rounds.absorb(dv, off, nProj, roundKeys, scales, this.datalink);
    } else {
      // an empty block writes nothing at all, not even a preamble
      this.rounds.absorb(dv, off, 0, 0, scales, this.datalink);
    }
    this.projectiles = this.rounds.list;

    // smoke: a short-lived cloud and the canisters on their way to become one.
    // Positions are interpolated like the units, so a canister does not stutter
    // at the 15 Hz snapshot rate.
    const nSmoke = dv.getUint16(CLOCK + 12, true);
    const smoke = [];
    for (let k = 0; k < nSmoke; k++) {
      const id = dv.getUint32(off, true);
      const flags = dv.getUint8(off + 32);
      const x = dv.getFloat32(off + 4, true);
      const y = dv.getFloat32(off + 8, true);
      const z = dv.getFloat32(off + 12, true);
      const rx = dv.getFloat32(off + 16, true);
      const ry = dv.getFloat32(off + 20, true);
      const rz = dv.getFloat32(off + 24, true);
      const t = dv.getFloat32(off + 28, true);
      const prev = this.smokeBy.get(id);
      smoke.push(prev
        ? { id, canister: !!(flags & 1), x: prev.x, y: prev.y, z: prev.z,
            tx: x, ty: y, tz: z, rx, ry, rz, t }
        : { id, canister: !!(flags & 1), x, y, z, tx: x, ty: y, tz: z, rx, ry, rz, t });
      off += SMOKE_STRIDE;
    }
    this.smoke = smoke;
    // the same map refilled, so a steady fifty puffs a second does not cost a map
    // and fifty pair arrays per frame
    this.smokeBy.clear();
    for (let k = 0; k < smoke.length; k++) this.smokeBy.set(smoke[k].id, smoke[k]);

    // the minimap block rides every 8th tick (`CONTACT_EVERY`), so an empty list
    // means "no new picture this frame" - keep the last one
    const nContacts = dv.getUint16(CLOCK + 14, true);
    if (nContacts > 0) {
      const contacts = new Array(nContacts);
      for (let k = 0; k < nContacts; k++) {
        const raw = dv.getUint8(off + 5);
        contacts[k] = {
          x: dv.getUint16(off, true) * CONTACT_QUANT,
          z: dv.getUint16(off + 2, true) * CONTACT_QUANT,
          faction: dv.getUint8(off + 4),
          etype: raw & 0x7f,
          // the side is remembering where this one was, not looking at it: the point is
          // the last place it was seen (`CONTACT_STALE`)
          stale: (raw & 0x80) !== 0,
        };
        off += CONTACT_STRIDE;
      }
      this.contacts = contacts;
    }

    // ...and the frame ends here.  A table whose widths are wrong reads every
    // block behind the rows off target and lands short of the last byte, so the
    // frame's own length is the second half of the check above.
    if (off !== buf.byteLength) {
      throw new Error(`snapshot: the frame is ${buf.byteLength} B, the blocks were read to ${off} B`);
    }

    // whatever the frame did not mention is gone (a tier edge, a death, a wreck
    // cleaned up): this is the only place that knows the field is a set of rows
    // and not a database.  A row carries the generation of the snapshot that last
    // named it, so the sweep is one compare per entity instead of a `Set` filled
    // and thrown away every frame.
    for (const [id, e] of this.entities) {
      if (e.gen !== gen) this.entities.delete(id);
    }
  }

  // smooth the render state towards the last snapshot
  interpolate(alpha, dt) {
    // the rounds are not eased towards a sample, they are carried past it: the row
    // knows its own velocity and its own turn (`rounds.js`)
    this.rounds.step(dt);
    for (const p of this.smoke) {
      p.x += (p.tx - p.x) * alpha;
      p.y += (p.ty - p.y) * alpha;
      p.z += (p.tz - p.z) * alpha;
    }
    for (const e of this.entities.values()) {
      e.x += (e.tx - e.x) * alpha;
      e.y += (e.ty - e.y) * alpha;
      e.z += (e.tz - e.z) * alpha;
      e.yaw += wrapPi(e.tyaw - e.yaw) * alpha;
      e.pitch += (e.tpitch - e.pitch) * alpha;
      e.turret += wrapPi(e.tturret - e.turret) * alpha;
      e.leg += wrapPi(e.tleg - e.leg) * alpha;
      e.syaw += wrapPi(e.tsyaw - e.syaw) * alpha;
      e.spitch += (e.tspitch - e.spitch) * alpha;
      e.gaze += wrapPi(e.tgaze - e.gaze) * alpha;
    }
  }
}
