// The rounds in flight, drawn where they are *now* rather than where the newest
// snapshot left them.
//
// A snapshot is a 15 Hz sample of a round that crosses 70 m between two of them:
// drawn as it arrives, a tracer stands still for three frames and then jumps, and
// a missile's nose turns in four steps.  Every row carries the velocity it was
// sampled with, so the picture does not have to wait for the next sample - from
// the frame a snapshot lands, each round is drawn where that snapshot's own
// velocity says it has got to.  A ballistic round flies in a straight line at a
// constant speed, so this is its path and not an estimate of one; a guided round
// is drawn along the chord through two consecutive samples, which is the same
// straight line with a corner at each sample.  Nothing is held back a sample to
// interpolate between two: a round drawn 66 ms late is a round drawn 66 m behind
// its own impact.
//
// Orientation is the same problem one dimension up, and the answer is a
// quaternion (`core/math.js`): the two attitudes a round was sampled at are
// slerped to the drawn instant, and the arc continued past the newer one at the
// rate the two of them gave.  Interpolating a yaw and a pitch instead would swing
// a turning missile's nose through directions it never took, and a bank carried
// as an angle would jump the long way round at +-pi - 15 Hz samples of a rolling
// airframe cross that line routinely.
//
// A turn rate is not a constant, so the arc carried forward misses by however much
// the rate changed over the segment, and the newest sample puts it right in one
// frame - the munition rolling into its orbit would step 15 degrees.  So the drawn
// attitude is a first-order lag behind that target (`POSE_TAU`): the carry gives
// it a lead of one segment, the lag takes back about half of it, and what is left
// is a turn drawn at the right rate with the corrections smeared over three frames
// instead of landing in one.  Position needs no such thing: a ballistic round's
// error is exactly zero and a guided one's is the chord it was drawn along, some
// centimetres.
//
// This is the drawing, not the fight: nothing here is sent anywhere, and the fire
// control solves its own rounds (`app/systems/aim.js`, `map/predict.js`) without
// reading a row of it.

import { quatEuler, quatSlerp, quatTrack } from '../core/math.js';
import { readFields } from './codec.js';
import { newValues, PROJ_TARGET_LINK, ROUND } from './rows.js';
import { BANK_STEPS } from './wire.js';

// The snapshot cadence, which is the baseline the rotation is carried on until
// two frames have been seen (`Net/Server.cs` `SNAP_EVERY`).
const SEG_DEFAULT = 1 / 15;
const SEG_MIN = 1 / 60;   // s: below this the two frames landed in one frame of ours
const SEG_MAX = 0.5;      // s: above this the wire stalled, and the stall is the baseline
const AGE_MAX = 0.25;     // s: how far past its newest sample a round is carried
const POSE_TAU = 0.04;    // s: the lag the drawn attitude keeps behind the carried one

// One row, minted when the wire first names a round and kept until it stops being
// named.  `ax/ay/az` is the sample the drawn position is measured from, and
// `q0`/`q1` are the two attitudes the drawn one is measured between; `qa` is the
// drawn one, which follows their carry with a lag.
function newRound(id) {
  return {
    id, kind: 0, wid: 0, faction: 0, link: false, gen: 0,
    // the wire's own values and the motion between them: the pair is the baseline
    // the next frame's deltas are measured against (`codec.js`), and what the
    // drawing state below is read off
    v: newValues(ROUND), rate: newValues(ROUND),
    ax: 0, ay: 0, az: 0, vx: 0, vy: 0, vz: 0,
    x: 0, y: 0, z: 0, yaw: 0, pitch: 0, roll: 0,
    q0: new Float32Array(4), q1: new Float32Array(4), qa: new Float32Array(4),
  };
}

export class Rounds {
  constructor() {
    this.by = new Map();      // id -> row, held across snapshots
    this.list = [];           // the same rows in wire order: what the emitters walk
    this.age = 0;             // s since the newest snapshot landed
    this.seg = SEG_DEFAULT;   // s between the two newest snapshots
    this.gen = 0;             // the snapshot a row must carry to stay listed
    this.pose = { yaw: 0, pitch: 0, roll: 0 };
    this.q = new Float32Array(4);
  }

  // Decode the snapshot's round block; `off` is where it starts, and the offset of
  // the block behind it comes back.
  absorb(dv, off, n, keys, scales, datalink) {
    // the age the last frame reached is the span between these two samples, and it
    // is what the rotation is carried past the newer one at
    if (this.age > SEG_MIN) this.seg = Math.min(this.age, SEG_MAX);
    this.age = 0;
    const gen = ++this.gen;
    const list = new Array(n);
    // the last `keys` rows of the block are whole rows, the rest are deltas against
    // the values this client already holds (`codec.js`)
    const firstKey = n - keys;
    for (let k = 0; k < n; k++) {
      const id = dv.getUint32(off, true);
      let r = this.by.get(id);
      const fresh = !r;
      if (fresh) {
        r = newRound(id);
        this.by.set(id, r);
      }
      r.gen = gen;
      const key = k >= firstKey;
      if (!key && fresh) {
        throw new Error(`snapshot: round ${id} arrived as a delta row with no row to delta against`);
      }
      off = readFields(dv, off + 4, ROUND.fields, scales, r.v, r.rate, key, !fresh);
      r.kind = r.v.kind;
      r.wid = r.v.wid;
      r.faction = r.v.faction;
      r.link = datalink && !!(r.v.flags & PROJ_TARGET_LINK);
      r.ax = r.v.pos[0];
      r.ay = r.v.pos[1];
      r.az = r.v.pos[2];
      r.vx = r.v.vel[0];
      r.vy = r.v.vel[1];
      r.vz = r.v.vel[2];
      // the attitude this sample carries: the track its own velocity gives, with
      // the one bank byte off the wire (zero for every kind that does not lean)
      if (!fresh) r.q0.set(r.q1);   // the sample this one is a segment away from
      quatTrack(r.q1, r.vx, r.vy, r.vz, r.v.bank * BANK_STEPS);
      if (fresh) {
        // a round first named is drawn where that sample put it, facing it: with
        // nothing to interpolate from, the arc out of it is a point
        r.q0.set(r.q1);
        r.qa.set(r.q1);
        r.x = r.ax; r.y = r.ay; r.z = r.az;
        this.face(r, r.q1);
      }
      list[k] = r;
    }
    // whatever this frame did not name has landed or left the tier
    for (const [id, r] of this.by) if (r.gen !== gen) this.by.delete(id);
    this.list = list;
    return off;
  }

  // Move the picture on: every round has advanced along its own velocity since the
  // sample it was last seen in, and turned towards where the arc between its last
  // two attitudes says it has got to.  `dt` is the frame's own, in seconds.
  step(dt) {
    this.age = Math.min(this.age + dt, AGE_MAX);
    // one segment past the newer sample is `1 + age/seg` of the way from the older
    const t = 1 + this.age / this.seg;
    const k = 1 - Math.exp(-dt / POSE_TAU);
    const q = this.q;
    const list = this.list;
    for (let i = 0; i < list.length; i++) {
      const r = list[i];
      r.x = r.ax + r.vx * this.age;
      r.y = r.ay + r.vy * this.age;
      r.z = r.az + r.vz * this.age;
      // the carried attitude, then the drawn one lagging behind it: the newest
      // sample lands as a correction smeared over `POSE_TAU`, not as a step
      quatSlerp(q, r.q0, r.q1, t);
      quatSlerp(r.qa, r.qa, q, k);
      this.face(r, r.qa);
    }
  }

  // The three angles `composeInto` draws with, off an attitude
  face(r, q) {
    const p = quatEuler(this.pose, q);
    r.yaw = p.yaw;
    r.pitch = p.pitch;
    r.roll = p.roll;
  }
}
