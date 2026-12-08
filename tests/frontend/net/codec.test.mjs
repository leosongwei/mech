// The wire's row codec, decoded by the client: a key row and the delta rows behind
// it (`Net/RowCodec.cs`, `net/codec.js`, `net/rows.js`).
//
// What this file exists for is the *shape* of a decoded row: a single field is one
// number and a repeated one is an array, on both sides of the wire.  A holder that
// gave a single float an array of its own would still decode without throwing, and
// an angle that arrives as `Float32Array(1)` is an angle every camera in the client
// silently drops - 1.54.0 shipped exactly that and the picture went white.  So a
// scalar is asserted to be a number, not merely present.
//
// No server: the blocks are written here, byte for byte, the way `Netcode` writes
// them - five class blocks, then rounds, smoke and the minimap, each only when it
// has a row.

import assert from 'node:assert/strict';
import test from 'node:test';

import { View } from '../../../frontend/src/net/view.js';
import { CLASSES } from '../../../frontend/src/net/rows.js';
import { CLOCK, HEADER, preamble } from '../../../frontend/src/net/wire.js';

const MECH = CLASSES[0];
const SCALE_POS = 0.01;    // metres per step of the position column
const SCALE_VEL = 0.02;
const SCALE_ANG = 0.001;   // radians per step of the hull column
const SCALE_SIGHT = 0.002;

const SIZES = { u8: 1, i8: 1, u16: 2, u32: 4, f32: 4 };

// One key row: the id, then every field of the class in table order.
function keyRow(dv, off, row) {
  dv.setUint32(off, row.id, true);
  let at = off + 4;
  for (const f of MECH.fields) {
    const n = f[2] || 1;
    for (let k = 0; k < n; k++) {
      const value = row[f[0]];
      const v = Array.isArray(value) ? value[k] : value;
      if (v === undefined) { at += SIZES[f[1]]; continue; }
      if (f[1] === 'u8') dv.setUint8(at, v);
      else if (f[1] === 'i8') dv.setInt8(at, v);
      else if (f[1] === 'u16') dv.setUint16(at, v, true);
      else if (f[1] === 'u32') dv.setUint32(at, v, true);
      else dv.setFloat32(at, v, true);
      at += SIZES[f[1]];
    }
  }
  return at;
}

// One delta row: the id, a bit per field that changed, then those fields - a float
// as one signed byte per component of its column's scale.
function deltaRow(dv, off, id, changed) {
  dv.setUint32(off, id, true);
  const nb = (MECH.fields.length + 7) >> 3;
  const mask = new Uint8Array(nb);
  MECH.fields.forEach((f, i) => { if (changed[f[0]] !== undefined) mask[i >> 3] |= 1 << (i & 7); });
  let at = off + 4;
  for (let m = 0; m < nb; m++, at++) dv.setUint8(at, mask[m]);
  MECH.fields.forEach((f) => {
    const q = changed[f[0]];
    if (q === undefined) return;
    const n = f[2] || 1;
    for (let k = 0; k < n; k++) {
      if (f[1] === 'f32') { dv.setInt8(at, q[k]); at += 1; }
      else if (f[1] === 'u8') { dv.setUint8(at, q[k]); at += 1; }
      else if (f[1] === 'u16') { dv.setUint16(at, q[k], true); at += 2; }
      else { dv.setUint32(at, q[k], true); at += 4; }
    }
  });
  return at;
}

function frame(rows) {
  const keys = rows.filter((r) => r.key).length;
  // the blocks are variable now, so the buffer is the worst case and the frame is
  // what the writes ended at
  const bytes = HEADER + preamble(MECH.cols) + rows.length * MECH.bytes;
  const buf = new ArrayBuffer(bytes);
  const dv = new DataView(buf);
  dv.setUint32(0, 0x4843454d, true);          // MECH
  dv.setUint32(4, 30, true);                  // tick
  dv.setUint16(CLOCK, rows.length, true);     // one class block, no rounds
  dv.setUint16(CLOCK + 10, 0, true);
  dv.setUint16(CLOCK + 12, 0, true);
  dv.setUint16(CLOCK + 14, 0, true);
  dv.setUint16(HEADER, keys, true);           // the key rows are the last of the block
  dv.setFloat32(HEADER + 2, SCALE_POS, true);
  dv.setFloat32(HEADER + 6, SCALE_VEL, true);
  dv.setFloat32(HEADER + 10, SCALE_ANG, true);
  dv.setFloat32(HEADER + 14, SCALE_SIGHT, true);
  let off = HEADER + preamble(MECH.cols);
  for (const r of rows) {
    off = r.key ? keyRow(dv, off, r) : deltaRow(dv, off, r.id, r.changed);
  }
  return buf.slice(0, off);
}

const spot = {
  id: 7, etype: 3, faction: 1, owner: 2, flags: 0x40, target: 9,
  pos: [10, 20, 30], yaw: 0.5, pitch: 0.25, turret_yaw: -0.5, leg_yaw: 0.125,
  vel: [1, 0, -1], hp: 120, arm_hp: [50, 40], ammo: [400, 40], mag: [400, 40],
  weapon: [2, 3], sight_yaw: 0.5, sight_pitch: -0.1, gaze: 20000,
};

test('a key row lands on the entity, one number per single field', () => {
  const view = new View();
  view.absorb(frame([{ key: true, ...spot }]));
  const e = view.entities.get(7);
  assert.ok(e, 'the row named an entity');
  // the shape: a single float or integer is a number, not a holder of one
  for (const [name, value] of [['tyaw', e.tyaw], ['pitch', e.pitch], ['turret', e.turret],
    ['leg', e.leg], ['syaw', e.syaw], ['spitch', e.spitch], ['gaze', e.gaze]]) {
    assert.equal(typeof value, 'number', `${name} is a number`);
    assert.ok(Number.isFinite(value), `${name} is finite`);
  }
  assert.equal(e.type, 3);
  assert.equal(e.faction, 1);
  assert.equal(e.owner, 2);
  assert.equal(e.tx, 10);
  assert.equal(e.ty, 20);
  assert.equal(e.tz, 30);
  assert.equal(e.tyaw, 0.5);
  assert.equal(e.pitch, 0.25);
  assert.equal(e.turret, -0.5);
  assert.equal(e.leg, 0.125);
  assert.equal(e.vx, 1);
  assert.equal(e.vz, -1);
  assert.equal(e.hp[0], 120);
  assert.deepEqual(e.hp.slice(2), [50, 40]);
  assert.deepEqual(e.ammo, [400, 40]);
  assert.deepEqual(e.weapon, [2, 3]);
  assert.equal(e.syaw, 0.5);
  assert.equal(e.spitch, Math.fround(-0.1));
  assert.equal(e.target, 9);
});

test('a delta row is applied to what the client holds, and only to what changed', () => {
  const view = new View();
  view.absorb(frame([{ key: true, ...spot }]));
  const before = view.entities.get(7);
  assert.equal(before.tx, 10);

  // position two steps right, three down, one back; the hull turned five steps and
  // the sight two; an integer only travels when it changes
  view.absorb(frame([{
    id: 7, changed: {
      pos: [2, -3, 1], yaw: [5], sight_yaw: [2], ammo: [398, 40],
    },
  }]));
  const e = view.entities.get(7);
  assert.equal(e.tx, Math.fround(Math.fround(2 * SCALE_POS) + 10));
  assert.equal(e.ty, Math.fround(Math.fround(-3 * SCALE_POS) + 20));
  assert.equal(e.tz, Math.fround(Math.fround(1 * SCALE_POS) + 30));
  assert.equal(e.tyaw, Math.fround(Math.fround(5 * SCALE_ANG) + Math.fround(0.5)));
  assert.equal(e.syaw, Math.fround(Math.fround(2 * SCALE_SIGHT) + Math.fround(0.5)));
  assert.deepEqual(e.ammo, [398, 40], 'an integer that changed is exact');
  // ...and what the row did not mention is where it was
  assert.equal(e.pitch, 0.25);
  assert.equal(e.turret, -0.5);
  assert.equal(e.hp[0], 120);
  assert.equal(e.tz, Math.fround(30.01));
});

test('a delta row for an entity the client never saw is a protocol error, not a guess', () => {
  const view = new View();
  assert.throws(() => view.absorb(frame([{ id: 99, changed: { yaw: [3] } }])),
    /delta row with no row to delta against/);
});
