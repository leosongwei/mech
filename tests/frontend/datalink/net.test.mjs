import test from 'node:test';
import assert from 'node:assert/strict';

import { Client } from '../../../frontend/src/net/client.js';
import { CLASSES, PROJ_TARGET_LINK, ROUND, ROWS, TARGET_LINK } from '../../../frontend/src/net/rows.js';
import { View } from '../../../frontend/src/net/view.js';
import { BANK_STEPS, CLOCK, HEADER, preamble, PROJ_STRIDE } from '../../../frontend/src/net/wire.js';

const SIZE = { u8: 1, u16: 2, u32: 4, f32: 4 };

function fieldOffset(cls, name) {
  let off = 0;
  for (const f of CLASSES[cls].fields) {
    if (f[0] === name) return off;
    off += SIZE[f[1]] * (f[2] || 1);
  }
  throw new Error(`missing field ${name}`);
}

// One class block, every row whole: the preamble (the key count and one scale per
// column - unused by a key row), then `id` and the class's fields in their order.
function writeBlock(dv, off, cls, rows, seed = {}) {
  // an empty class has no block at all: the header's count alone says so, and the
  // reader skips it without looking for a preamble
  if (rows.length === 0) return off;
  const table = CLASSES[cls];
  dv.setUint16(off, rows.length, true);
  off += 2;
  for (let c = 0; c < table.cols; c++, off += 4) dv.setFloat32(off, 0, true);
  for (const row of rows) {
    dv.setUint32(off, row.id, true);
    off += 4;
    for (const f of table.fields) {
      const size = SIZE[f[1]];
      const count = f[2] || 1;
      for (let k = 0; k < count; k++) {
        const value = row[f[0]] ?? seed[f[0]];
        const v = Array.isArray(value) ? value[k] : value;
        if (v === undefined) continue;
        const at = off + k * size;
        if (f[1] === 'u8') dv.setUint8(at, v);
        else if (f[1] === 'i8') dv.setInt8(at, v);
        else if (f[1] === 'u16') dv.setUint16(at, v, true);
        else if (f[1] === 'u32') dv.setUint32(at, v, true);
        else dv.setFloat32(at, v, true);
      }
      off += size * count;
    }
  }
  return off;
}

// an empty block writes nothing at all, not even a preamble
const blockBytes = (n, cls) => (n === 0 ? 0
  : preamble(cls.cols) + n * cls.bytes);

function snapshot({ mech = [], apc = [], projectiles = [] } = {}) {
  // every row in these frames is a key row, so a block is its preamble plus whole
  // rows (`Net/RowCodec.cs`)
  const bytes = HEADER + blockBytes(mech.length, CLASSES[0]) + blockBytes(apc.length, CLASSES[1])
    + blockBytes(projectiles.length, ROUND);
  const buf = new ArrayBuffer(bytes);
  const dv = new DataView(buf);
  dv.setUint32(0, 0x4843454d, true); // MECH
  dv.setUint32(4, 30, true);
  dv.setUint16(CLOCK, mech.length, true);
  dv.setUint16(CLOCK + 2, apc.length, true);
  dv.setUint16(CLOCK + 10, projectiles.length, true);
  let off = HEADER;
  off = writeBlock(dv, off, 0, mech, { etype: 3, faction: 1 });
  off = writeBlock(dv, off, 1, apc, { etype: 4, faction: 1 });
  if (projectiles.length > 0) {
    dv.setUint16(off, projectiles.length, true);   // every round row is a key
    dv.setFloat32(off + 2, 0, true);               // pos column scale
    dv.setFloat32(off + 6, 0, true);               // vel column scale
    off += preamble(ROUND.cols);
  }
  for (const p of projectiles) {
    dv.setUint32(off, p.id, true);
    dv.setUint8(off + 4, p.kind ?? 2);
    dv.setUint8(off + 5, p.wid ?? 9);
    dv.setUint8(off + 6, p.faction ?? 1);
    dv.setUint8(off + 7, p.flags ?? 0);
    dv.setFloat32(off + 8, p.x ?? 0, true);
    dv.setFloat32(off + 12, p.y ?? 0, true);
    dv.setFloat32(off + 16, p.z ?? 0, true);
    dv.setFloat32(off + 20, p.vx ?? 0, true);
    dv.setFloat32(off + 24, p.vy ?? 0, true);
    dv.setFloat32(off + 28, p.vz ?? 0, true);
    dv.setInt8(off + 32, p.roll ?? 0);
    off += PROJ_STRIDE;
  }
  assert.equal(off, buf.byteLength);
  return buf;
}

test('row widths stay fixed and entity link follows the init capability', () => {
  assert.deepEqual(ROWS, [80, 52, 32, 27, 22]);
  assert.equal(PROJ_STRIDE, 33);
  const view = new View();
  const frame = snapshot({
    mech: [{ id: 10, flags: TARGET_LINK }],
    apc: [{ id: 11, flags: TARGET_LINK }],
  });
  view.absorb(frame);
  assert.equal(view.entities.get(10).link, false);
  assert.equal(view.entities.get(11).link, false);

  view.datalink = true;
  view.absorb(frame);
  assert.equal(view.entities.get(10).link, true);
  assert.equal(view.entities.get(11).link, true);

  view.absorb(snapshot({ mech: [{ id: 10, flags: 0 }] }));
  assert.equal(view.entities.get(10).link, false, 'a cleared bit must not inherit an old link');
});

test('a round\'s bank arrives as a signed byte of 1.4 degrees', () => {
  // a round is drawn facing the track its own velocity gives, leaning the bank the
  // byte carries (`net/rounds.js`), so a row needs a velocity to have an attitude
  const frame = snapshot({
    projectiles: [
      { id: 30, kind: 4, roll: 51, vx: 300 },   // a wing 64 deg over
      { id: 31, kind: 4, roll: -32, vx: 300 },  // and one 45 deg the other way
      { id: 32, kind: 1, roll: 0, vx: 300 },    // a rocket has no aileron to lean with
    ],
  });
  const view = new View();
  view.absorb(frame);
  const [hot, cold, rocket] = view.projectiles;
  // the byte is a step of the bank, and the bank is read back off the drawn
  // attitude, so the two agree to well inside a step (1.4 deg)
  assert.ok(Math.abs(hot.roll - 51 * BANK_STEPS) < 1e-4, `bank ${hot.roll}`);
  assert.ok(Math.abs(cold.roll - (-32 * BANK_STEPS)) < 1e-4, `bank ${cold.roll}`);
  assert.ok(Math.abs(hot.roll - 72 * Math.PI / 180) < 0.02, `bank ${hot.roll}`);
  assert.equal(rocket.roll, 0);
});

test('projectile +7 bit0 decodes without touching position or velocity', () => {
  assert.equal(PROJ_TARGET_LINK, 1);
  const frame = snapshot({
    projectiles: [
      { id: 20, flags: 1, x: 10, y: 20, z: 30, vx: 40, vy: 50, vz: 60 },
      { id: 21, flags: 0xfe, x: 70, y: 80, z: 90 },
    ],
  });
  const view = new View();
  view.absorb(frame);
  assert.equal(view.projectiles[0].link, false);
  view.datalink = true;
  view.absorb(frame);
  assert.deepEqual(view.projectiles.map((p) => p.link), [true, false]);
  assert.deepEqual(
    [view.projectiles[0].x, view.projectiles[0].y, view.projectiles[0].z,
      view.projectiles[0].vx, view.projectiles[0].vy, view.projectiles[0].vz],
    [10, 20, 30, 40, 50, 60]);
  assert.deepEqual(
    [view.projectiles[1].x, view.projectiles[1].y, view.projectiles[1].z],
    [70, 80, 90]);
});

test('an id past 65535 stays its own row: ids are minted once and never recycled', () => {
  const big = 70000, twin = big + 65536;
  const view = new View();
  view.absorb(snapshot({ mech: [{ id: big, pos: [1, 0, 0] }, { id: twin, pos: [2, 0, 0] }] }));
  assert.equal(view.entities.size, 2);
  assert.equal(view.entities.get(big).tx, 1);
  assert.equal(view.entities.get(twin).tx, 2);
});

test('init datalink is optional and only the value 1 enables decoding', async () => {
  const original = globalThis.WebSocket;
  class FakeSocket {
    constructor() { this.readyState = 0; }
  }
  globalThis.WebSocket = FakeSocket;
  try {
    for (const [payload, expected] of [[{ t: 'init' }, false], [{ t: 'init', datalink: 1 }, true]]) {
      const client = new Client('ws://test');
      const connected = client.connect();
      client.ws.onmessage({ data: JSON.stringify(payload) });
      await connected;
      assert.equal(client.view.datalink, expected);
    }
  } finally {
    globalThis.WebSocket = original;
  }
});
