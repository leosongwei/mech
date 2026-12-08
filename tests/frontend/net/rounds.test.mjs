// A round between two snapshots: where it is drawn, which way it faces, and the
// three rotations the pose is built out of.  The wire is a 15 Hz sample and the
// picture runs at 60: these tests are what says the sample is carried forward
// (position along the velocity, attitude along the arc between two samples)
// rather than stepped once every fourth frame.
//
// No server: a round block is a few dozen bytes and `Rounds.absorb` reads it from
// a `DataView` handed straight to it.

import assert from 'node:assert/strict';
import test from 'node:test';

import { composeInto, quatEuler, quatSlerp, quatTrack } from '../../../frontend/src/core/math.js';
import { Rounds } from '../../../frontend/src/net/rounds.js';
import { preamble, PROJ_STRIDE } from '../../../frontend/src/net/wire.js';
import { ROUND } from '../../../frontend/src/net/rows.js';

const DRONE = 4;
const ROCKET = 1;
const BANK_STEPS = Math.PI / 128;

// One round block, laid out as `Net/RowCodec.cs` writes it: the preamble (every
// row below is a key row, so no scale is used), then 33 B a row.
const PRE = preamble(ROUND.cols);
function block(rows) {
  const dv = new DataView(new ArrayBuffer(PRE + Math.max(0, rows.length) * PROJ_STRIDE));
  dv.setUint16(0, rows.length, true);
  rows.forEach((r, k) => {
    const off = PRE + k * PROJ_STRIDE;
    dv.setUint32(off, r.id, true);
    dv.setUint8(off + 4, r.kind ?? ROCKET);
    dv.setUint8(off + 5, r.wid ?? 9);
    dv.setUint8(off + 6, r.faction ?? 1);
    dv.setUint8(off + 7, r.flags ?? 0);
    dv.setFloat32(off + 8, r.x ?? 0, true);
    dv.setFloat32(off + 12, r.y ?? 0, true);
    dv.setFloat32(off + 16, r.z ?? 0, true);
    dv.setFloat32(off + 20, r.vx ?? 0, true);
    dv.setFloat32(off + 24, r.vy ?? 0, true);
    dv.setFloat32(off + 28, r.vz ?? 0, true);
    dv.setInt8(off + 32, Math.round((r.roll ?? 0) / BANK_STEPS));
  });
  return dv;
}

function feed(rounds, rows, datalink = false) {
  const dv = block(rows);
  const scales = [dv.getFloat32(2, true), dv.getFloat32(6, true)];
  const end = rounds.absorb(dv, PRE, rows.length, rows.length, scales, datalink);
  assert.equal(end, PRE + rows.length * PROJ_STRIDE);
}

// The rotation a quaternion holds, as the matrix `composeInto` would write for it.
function matrixOf(q) {
  const [x, y, z, w] = q;
  return [
    [1 - 2 * (y * y + z * z), 2 * (x * y - z * w), 2 * (x * z + y * w)],
    [2 * (x * y + z * w), 1 - 2 * (x * x + z * z), 2 * (y * z - x * w)],
    [2 * (x * z - y * w), 2 * (y * z + x * w), 1 - 2 * (x * x + y * y)],
  ];
}

function drawMatrix(yaw, pitch, roll) {
  const m = new Float32Array(20);
  composeInto(m, 0, 0, 0, 0, yaw, pitch, 1, 1, 1, roll);
  return [[m[0], m[4], m[8]], [m[1], m[5], m[9]], [m[2], m[6], m[10]]];
}

function assertSameRotation(q, yaw, pitch, roll, what) {
  const a = matrixOf(q), b = drawMatrix(yaw, pitch, roll);
  for (let r = 0; r < 3; r++) {
    for (let c = 0; c < 3; c++) {
      assert.ok(Math.abs(a[r][c] - b[r][c]) < 1e-5,
        `${what}: [${r}][${c}] ${a[r][c]} vs ${b[r][c]}`);
    }
  }
}

test('quatTrack is the attitude composeInto draws', () => {
  const q = new Float32Array(4);
  const pose = { yaw: 0, pitch: 0, roll: 0 };
  const cases = [
    [0, 0, 0], [0.7, 0.3, 0], [0.7, 0.3, 0.9], [-2.1, -0.4, -1.2], [3, 1.5, 3.1],
  ];
  for (const [yaw, pitch, roll] of cases) {
    const m = drawMatrix(yaw, pitch, roll);
    // the forward the drawn rotation flies along, then the same lean
    quatTrack(q, m[0][0], m[1][0], m[2][0], roll);
    assertSameRotation(q, yaw, pitch, roll, `track ${yaw}/${pitch}/${roll}`);
    // ...and the three angles read back off it are the three angles that drew it
    quatEuler(pose, q);
    assertSameRotation(quatTrack(new Float32Array(4), ...forward(pose), pose.roll),
      yaw, pitch, roll, `euler ${yaw}/${pitch}/${roll}`);
  }
});

function forward(pose) {
  return [Math.cos(pose.pitch) * Math.cos(pose.yaw), Math.sin(pose.pitch),
    Math.cos(pose.pitch) * Math.sin(pose.yaw)];
}

test('slerp takes the short way round and carries on past the newer sample', () => {
  const a = new Float32Array([0, 0, 0, 1]);
  const b = new Float32Array(4);
  const out = new Float32Array(4);
  const pose = { yaw: 0, pitch: 0, roll: 0 };
  // 90 degrees of bank between two samples, drawn at the newer one and then a
  // segment past it: 0 / 45 / 90 / 180
  quatTrack(b, 1, 0, 0, Math.PI / 2);
  const want = [0, 45, 90, 180];
  const args = [0, 0.5, 1, 2];
  args.forEach((t, i) => {
    quatSlerp(out, a, b, t);
    quatEuler(pose, out);
    assert.ok(Math.abs(Math.abs(pose.roll) * 180 / Math.PI - want[i]) < 0.01,
      `t=${t}: roll ${pose.roll * 180 / Math.PI} deg, wanted ${want[i]}`);
  });
});

test('a bank either side of +-pi is interpolated the short way', () => {
  const a = new Float32Array(4), b = new Float32Array(4), out = new Float32Array(4);
  const pose = { yaw: 0, pitch: 0, roll: 0 };
  quatTrack(a, 1, 0, 0, Math.PI - 0.02);
  quatTrack(b, 1, 0, 0, -Math.PI + 0.02);
  quatSlerp(out, a, b, 0.5);
  quatEuler(pose, out);
  // half way across the line is a wing on its back, not a wing the other way up
  assert.ok(Math.abs(Math.abs(pose.roll) - Math.PI) < 1e-3,
    `roll ${pose.roll} should be +-pi`);
});

test('a round is carried past its sample along the velocity that sample carried', () => {
  const rounds = new Rounds();
  feed(rounds, [{ id: 7, x: 100, y: 20, z: -30, vx: 1000, vy: 0, vz: -500 }]);
  // the newest sample is where it is drawn, before a frame has passed
  assert.equal(rounds.list[0].x, 100);
  assert.equal(rounds.list[0].z, -30);
  rounds.step(0);
  assert.ok(Math.abs(rounds.list[0].x - 100) < 1e-4);
  // three frames at 60 Hz: 1000 m/s * 0.05 s
  for (let i = 0; i < 3; i++) rounds.step(1 / 60);
  assert.ok(Math.abs(rounds.list[0].x - 150) < 1e-3, `x ${rounds.list[0].x}`);
  assert.ok(Math.abs(rounds.list[0].z - (-55)) < 1e-3, `z ${rounds.list[0].z}`);
  // the frames it is drawn in move it every frame, which is the whole point
  const p = rounds.list[0];
  const before = p.x;
  rounds.step(1 / 60);
  assert.ok(Math.abs(p.x - before - 1000 / 60) < 1e-3);
});

test('the next sample is picked up where the picture already was', () => {
  const rounds = new Rounds();
  feed(rounds, [{ id: 7, x: 0, y: 0, z: 0, vx: 600, vy: 0, vz: 0 }]);
  // a whole snapshot interval drawn at 60 Hz: 40 m, which is where the next sample
  // puts the round too
  for (let i = 0; i < 4; i++) rounds.step(1 / 60);
  const drawn = rounds.list[0].x;
  assert.ok(Math.abs(drawn - 40) < 1e-3, `drawn ${drawn}`);
  feed(rounds, [{ id: 7, x: 41, y: 0, z: 0, vx: 600, vy: 0, vz: 0 }]);
  rounds.step(0);
  // the sample is the picture's new anchor: the one metre it disagrees by is the
  // correction between what the velocity predicted and what the wire measured
  assert.equal(rounds.list[0].x, 41);
});

test('a loitering munition rolls across two samples instead of in four steps', () => {
  const rounds = new Rounds();
  feed(rounds, [{ id: 3, kind: DRONE, x: 0, y: 100, z: 0, vx: 120, vy: 0, vz: 0, roll: 0.2 }]);
  rounds.step(0);
  const r = rounds.list[0];
  const first = r.roll;
  assert.ok(Math.abs(first - 0.2) < 0.02, `bank ${first}`);
  feed(rounds, [{ id: 3, kind: DRONE, x: 0, y: 100, z: 0, vx: 120, vy: 0, vz: 0, roll: 0.6 }]);
  // the interval between the two samples was one frame of drawing
  const seen = [];
  for (let i = 0; i < 4; i++) {
    rounds.step(1 / 60);
    seen.push(r.roll);
  }
  for (let i = 1; i < seen.length; i++) {
    assert.ok(seen[i] > seen[i - 1], `bank went ${seen.join(', ')}`);
    assert.ok(seen[i] - seen[i - 1] < 0.4, `bank jumped ${seen[i - 1]} -> ${seen[i]}`);
  }
  assert.ok(seen[0] > first, 'the first drawn frame already leaned further');
  assertSameRotation(quatTrack(new Float32Array(4), 1, 0, 0, r.roll), r.yaw, r.pitch, r.roll,
    'the drawn pose is the drawn bank about the drawn track');
});

test('a round named for the first time keeps the attitude it was sampled at', () => {
  const rounds = new Rounds();
  feed(rounds, [{ id: 5, kind: DRONE, x: 0, y: 0, z: 0, vx: 200, vy: 0, vz: 0, roll: 0.4 }]);
  rounds.step(0);
  const r = rounds.list[0];
  const want = r.roll;
  assert.ok(Math.abs(want - 0.4) < 0.02, `bank ${want}`);
  // one sample is not an arc: carrying it forward leaves it exactly where it was
  for (let i = 0; i < 6; i++) {
    rounds.step(1 / 60);
    assert.ok(Math.abs(r.roll - want) < 1e-4, `bank drifted to ${r.roll}`);
    assert.ok(Math.abs(r.pitch) < 1e-6 && Math.abs(r.yaw) < 1e-6, 'no turn was sampled');
  }
});

test('a round the snapshot stops naming is gone that frame', () => {
  const rounds = new Rounds();
  feed(rounds, [{ id: 1 }, { id: 2 }]);
  assert.equal(rounds.list.length, 2);
  feed(rounds, [{ id: 2, x: 5 }]);
  rounds.step(1 / 60);
  assert.equal(rounds.list.length, 1);
  assert.equal(rounds.by.size, 1);
  assert.equal(rounds.list[0].id, 2);
});

test('the shared bit is only read when the server declares the capability', () => {
  const rounds = new Rounds();
  feed(rounds, [{ id: 1, kind: ROCKET, flags: 1 }]);
  assert.equal(rounds.list[0].link, false);
  feed(rounds, [{ id: 1, kind: ROCKET, flags: 1 }], true);
  assert.equal(rounds.list[0].link, true);
});
