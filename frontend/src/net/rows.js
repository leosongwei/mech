// The row layouts, as data: one table per class, and the same table on the server
// (`Net/Netcode.cs`).  A *key row* is these fields in this order at their own
// widths, behind a u32 id; a *delta row* is the same fields measured against the
// values this client already holds (`codec.js`), the id in front and a change mask
// behind it.  Which of the two a row is comes from its block's preamble.
//
// No byte offset is written down anywhere: they fall out of the field order, the
// width of the type and - for a float - the scale column it is quantised with, so
// a width that drifts from the server cannot hide: the cursor misses the block
// behind it and `view.absorb` throws with both numbers.
//
// `bytes` is the key row's width (4 B of id plus the fields), which is what the
// class cost before the codec existed and what an entity still costs on the frame
// it enters.  Every field is carried by its own class only, so a class that does
// not carry one gets its default back before the row is applied (`CLEAR`).

import { TICK_HZ } from '../core/config.js';
import { TAU } from '../core/math.js';

// the measured acceleration's two constants: how long a pull is remembered (a
// hull that stopped pulling reads as stopping in a quarter second, which is the
// scale of its own ramp) and the rate no machine can make, i.e. a hull that did
// not accelerate but moved (`measureAccel`)
const ACC_TAU = 0.25;           // s
const ACC_JUMP = 25;            // m/s^2, against a mech's 9.3 and an APC's 8

export const SIZE = { u8: 1, i8: 1, u16: 2, u32: 4, f32: 4 };

export const TARGET_LINK = 1 << 6;       // MECH / APC flags: shared target observation
export const PROJ_TARGET_LINK = 1 << 0;  // projectile +5: shared guided-round observation
// The round kinds that are a *thing in the air* rather than a tracer: everything
// with a motor and an airframe - the unguided rocket pod, the beam rider, the top
// attack and the loitering munition.  They are the ones a radar answers to, the
// ones the wire's shared bit above is ever set for, and the ones the HUD marks:
// a rocket is as visible to a receiver as a beam rider, and as shootable.
export const AIR_ROUND = { ROCKET: 1, SACLOS: 2, TOP: 3, DRONE: 4 };
export const isAirRound = (kind) => kind === AIR_ROUND.ROCKET
  || kind === AIR_ROUND.SACLOS || kind === AIR_ROUND.TOP || kind === AIR_ROUND.DRONE;

// A float field's fourth element names the scale column it is measured with: the
// position, the velocity, the hull's own angles and (on a mech) the sight's, so a
// crew that swings its head around does not coarsen the hull it is sitting in.
export const CLASSES = [
  {
    name: 'mech',               // everything: hull, arms, magazines, the sight head
    bytes: 80,
    cols: 4,
    fields: [
      ['etype', 'u8'], ['faction', 'u8'], ['owner', 'u8'], ['flags', 'u8'],
      ['target', 'u32'],
      ['pos', 'f32', 3, 0],
      ['yaw', 'f32', 1, 2], ['pitch', 'f32', 1, 2],
      ['turret_yaw', 'f32', 1, 2], ['leg_yaw', 'f32', 1, 2],
      ['vel', 'f32', 3, 1],
      ['hp', 'u16'], ['arm_hp', 'u16', 2],      // left arm, then right
      ['ammo', 'u16', 2], ['mag', 'u16', 2], ['weapon', 'u16', 2],
      ['sight_yaw', 'f32', 1, 3], ['sight_pitch', 'f32', 1, 3],
      ['gaze', 'u16'],                        // where the crew's aperture points
    ],
  },
  {
    name: 'apc',                // turret and velocity, no arms and no sight head
    bytes: 52,
    cols: 3,
    fields: [
      ['etype', 'u8'], ['faction', 'u8'], ['owner', 'u8'], ['flags', 'u8'],
      ['target', 'u32'],
      ['pos', 'f32', 3, 0],
      ['yaw', 'f32', 1, 2], ['pitch', 'f32', 1, 2], ['turret_yaw', 'f32', 1, 2],
      ['vel', 'f32', 3, 1],
      ['hp', 'u16'],
      ['gaze', 'u16'],                        // where the crew's aperture points
    ],
  },
  {
    name: 'base',               // a body, its gun, one hp pool
    bytes: 32,
    cols: 2,
    fields: [
      ['etype', 'u8'], ['faction', 'u8'],
      ['pos', 'f32', 3, 0],
      ['yaw', 'f32', 1, 1], ['pitch', 'f32', 1, 1], ['turret_yaw', 'f32', 1, 1],
      ['hp', 'u16'],
    ],
  },
  {
    name: 'wreck',              // a body, a heading, what it used to be (bits 4-5)
    bytes: 27,
    cols: 2,
    fields: [
      ['etype', 'u8'], ['faction', 'u8'], ['flags', 'u8'],
      ['pos', 'f32', 3, 0],
      ['yaw', 'f32', 1, 1], ['leg_yaw', 'f32', 1, 1],
    ],
  },
  {
    name: 'infantry',           // infantry / civilian / corpse: a point and a heading
    bytes: 22,
    cols: 2,
    fields: [
      ['etype', 'u8'], ['faction', 'u8'],
      ['pos', 'f32', 3, 0],
      ['yaw', 'f32', 1, 1],
    ],
  },
];

// A round, in the same shape: the one class whose rows the block header counts
// separately (`Netcode.PROJ_STRIDE` is its key row).
export const ROUND = {
  name: 'round',
  bytes: 33,
  cols: 2,
  fields: [
    ['kind', 'u8'], ['wid', 'u8'], ['faction', 'u8'], ['flags', 'u8'],
    ['pos', 'f32', 3, 0],
    ['vel', 'f32', 3, 1],
    ['bank', 'i8'],
  ],
};

export const ROWS = CLASSES.map((c) => c.bytes);

// How one named field lands on the entity, out of the values holder the codec
// filled.  `k` is the element index of a repeated field: `pos` and `vel` are the
// same three floats whatever the class calls them, and `arm_hp` / `ammo` / `mag` /
// `weapon` are one per arm.
const PUT = {
  etype: (e, v) => { e.type = v.etype; },
  faction: (e, v) => { e.faction = v.faction; },
  owner: (e, v) => { e.owner = v.owner; },
  flags: (e, v) => { e.flags = v.flags; },
  // nothing in the sights is 0xFFFFFFFF on the wire and -1 on this side
  target: (e, v) => { e.target = v.target === 0xFFFFFFFF ? -1 : v.target; },
  // the snapshot's position and heading are the *targets* the render state eases
  // towards (`view.interpolate`); the pose itself is kept next to them
  pos: (e, v) => { e.tx = v.pos[0]; e.ty = v.pos[1]; e.tz = v.pos[2]; },
  yaw: (e, v) => { e.tyaw = v.yaw; },
  pitch: (e, v) => { e.pitch = v.pitch; },
  turret_yaw: (e, v) => { e.turret = v.turret_yaw; },
  leg_yaw: (e, v) => { e.leg = v.leg_yaw; },
  vel: (e, v) => { e.vx = v.vel[0]; e.vy = v.vel[1]; e.vz = v.vel[2]; },
  // the hull pool and then the arms' (`arm_hp` writes into the same array); the
  // wire's column 1 is the torso's old slot and is always zero, so the writer
  // clears the slots behind it and no class has to say so
  hp: (e, v) => { e.hp[0] = v.hp; e.hp[1] = 0; e.hp[2] = 0; e.hp[3] = 0; },
  arm_hp: (e, v) => { e.hp[2] = v.arm_hp[0]; e.hp[3] = v.arm_hp[1]; },
  ammo: (e, v) => { e.ammo[0] = v.ammo[0]; e.ammo[1] = v.ammo[1]; },
  mag: (e, v) => { e.mag[0] = v.mag[0]; e.mag[1] = v.mag[1]; },
  weapon: (e, v) => { e.weapon[0] = v.weapon[0]; e.weapon[1] = v.weapon[1]; },
  // where the crew is looking: `yaw` / `pitch` above are the laid gun
  sight_yaw: (e, v) => { e.syaw = v.sight_yaw; },
  sight_pitch: (e, v) => { e.spitch = v.sight_pitch; },
  // ...and the aperture, which on an AI crew is a different bearing from the gun's
  // (`Systems/AI/Watch.cs`).  Two bytes over the full turn is `Netcode._angle`:
  // 0.0055 deg, far finer than anything reads it.  Eased like `yaw`, because a
  // 150 deg/s sweep sampled at 15 Hz is a 10 deg step per snapshot
  gaze: (e, v) => { e.tgaze = (v.gaze / 65536) * TAU - Math.PI; },
};

// What a field reads as on a row of a class that does not carry it.
const CLEAR = {
  owner: (e) => { e.owner = 255; },
  flags: (e) => { e.flags = 0; },
  target: (e) => { e.target = -1; },
  pitch: (e) => { e.pitch = 0; },
  turret_yaw: (e) => { e.turret = 0; },
  leg_yaw: (e) => { e.leg = 0; },
  vel: (e) => { e.vx = 0; e.vy = 0; e.vz = 0; },
  hp: (e) => { e.hp[0] = 0; e.hp[1] = 0; e.hp[2] = 0; e.hp[3] = 0; },
  arm_hp: (e) => { e.hp[2] = 0; e.hp[3] = 0; },
  ammo: (e) => { e.ammo[0] = 0; e.ammo[1] = 0; },
  mag: (e) => { e.mag[0] = 0; e.mag[1] = 0; },
  weapon: (e) => { e.weapon[0] = 0; e.weapon[1] = 0; },
  sight_yaw: (e) => { e.syaw = 0; },
  sight_pitch: (e) => { e.spitch = 0; },
  gaze: (e) => { e.tgaze = 0; },
};

// the union of every name the table mentions, in the order it first appears
const NAMES = [];
for (const c of CLASSES) {
  for (const f of c.fields) if (!NAMES.includes(f[0])) NAMES.push(f[0]);
}

// Two checks at load, so a table that disagrees with the wire fails on the boot
// page instead of as a rifleman with a mech's magazines.
for (const c of CLASSES) {
  let bytes = 4;                    // the id every row opens with
  for (const f of c.fields) {
    bytes += SIZE[f[1]] * (f[2] || 1);
    if (!PUT[f[0]]) throw new Error(`row layout ${c.name}: no reader for ${f[0]}`);
  }
  if (bytes !== c.bytes) {
    throw new Error(`row layout ${c.name}: fields add up to ${bytes} B, the class is ${c.bytes} B`);
  }
  const own = new Set(c.fields.map((f) => f[0]));
  for (const n of NAMES) {
    if (own.has(n) || CLEAR[n]) continue;
    throw new Error(`row layout ${c.name}: no default for ${n}`);
  }
  c.clear = NAMES.filter((n) => !own.has(n) && CLEAR[n]).map((n) => CLEAR[n]);
}
{
  let bytes = 4;
  for (const f of ROUND.fields) bytes += SIZE[f[1]] * (f[2] || 1);
  if (bytes !== ROUND.bytes) {
    throw new Error(`row layout ${ROUND.name}: fields add up to ${bytes} B, not ${ROUND.bytes}`);
  }
}

// The values holder a decoded row lands in: one slot per field, a scalar for a
// single value and an array for a repeated one.  This object *is* the baseline the
// next frame's deltas are measured against.
export function newValues(cls) {
  const c = typeof cls === 'number' ? CLASSES[cls] : cls;
  const v = {};
  for (const f of c.fields) {
    const n = f[2] || 1;
    v[f[0]] = n === 1 ? 0 : (f[1] === 'f32' ? new Float32Array(n) : new Array(n).fill(0));
  }
  return v;
}

// A row's own object: the render state the interpolation eases, the fields every
// class may write, the two-slot arrays a mech or an APC fills, and the wire's own
// pair - `v`, the values the last frame left on this row, and `rate`, the motion
// between them, which is what the next frame's deltas are measured against.
export function newEntity(id) {
  return { id, x: 0, y: 0, z: 0, yaw: 0, pitch: 0, turret: 0, leg: 0, syaw: 0, spitch: 0,
    gaze: 0, tgaze: 0, link: false, cls: -1, v: null, rate: null,
    vx: 0, vy: 0, vz: 0, hp: [0, 0, 0, 0], ammo: [0, 0], mag: [0, 0], weapon: [0, 0] };
}

// Everything this class's layout does not write, back to its default.
export function resetRow(e, cls) {
  const clear = CLASSES[cls].clear;
  for (let i = 0; i < clear.length; i++) clear[i](e);
}

// A decoded row, applied to the entity: the fields this class carries, then the
// render-state bookkeeping every row shares.
export function applyRow(e, cls, datalink = false) {
  const v = e.v;
  for (const f of CLASSES[cls].fields) PUT[f[0]](e, v);
  e.link = datalink && (cls === 0 || cls === 1) && !!(e.flags & TARGET_LINK);
  e.tpitch = e.pitch;
  e.tturret = e.turret;
  e.tleg = e.leg;
  e.tsyaw = e.syaw;
  e.tspitch = e.spitch;
  if (!e.init) {
    e.x = e.tx; e.y = e.ty; e.z = e.tz;
    e.yaw = e.tyaw; e.init = true;
  }
  // the authoritative position this snapshot carries, kept next to the smoothed
  // one: automation and the debug teleport loop read `px/pz` when they want where
  // the server says the hull is, not where it is drawn
  e.px = e.tx; e.py = e.ty; e.pz = e.tz;
  // a smoothed copy of the hull's own velocity, for the lead rings and the speed
  // readout: the wire is a 15 Hz sample and the marker does not need to twitch
  // with it
  if (e.mvx === undefined) {
    e.mvx = e.vx; e.mvy = e.vy; e.mvz = e.vz;
  } else {
    e.mvx += (e.vx - e.mvx) * 0.5;
    e.mvy += (e.vy - e.mvy) * 0.5;
    e.mvz += (e.vz - e.mvz) * 0.5;
  }
}

// How hard a hull is pulling is not on the wire and cannot be: nobody broadcasts
// how much throttle is down.  It is measured off the one thing that is sent - two
// velocity samples, differenced over the ticks between them - and that
// measurement is smoothed with a *time constant* rather than a fixed per-frame
// gain, so a lost or a held frame lengthens the baseline instead of making the
// estimator quicker or slower.  Two samples are the shortest baseline on purpose:
// a hull's pull changes on the scale of its own ramp (a mech reaches its limit in
// a second), so a trend fitted over half a second would still be reporting the
// turn it was in.  `game._leadMarkers` puts the result in the pre-aim ring as
// `ax` / `az`.
export function measureAccel(e, tick) {
  if (e.avt === undefined) {
    e.pvx = e.vx; e.pvz = e.vz; e.avt = tick; e.ax = 0; e.az = 0;
  } else if (tick > e.avt) {
    const dt = (tick - e.avt) / TICK_HZ;
    const sx = (e.vx - e.pvx) / dt, sz = (e.vz - e.pvz) / dt;
    e.pvx = e.vx; e.pvz = e.vz; e.avt = tick;
    // a jump no machine can make is not a pull: a respawn, a teleport, an id
    // handed back to a new hull.  Drop the history instead of nearly capping it,
    // so the ring does not carry a phantom acceleration for a few frames
    if (sx * sx + sz * sz > ACC_JUMP * ACC_JUMP) {
      e.ax = 0; e.az = 0;
    } else {
      const k = 1 - Math.exp(-dt / ACC_TAU);
      e.ax += (sx - e.ax) * k;
      e.az += (sz - e.az) * k;
    }
  }
}
