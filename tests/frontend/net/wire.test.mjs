// The wire, end to end: frames the server wrote (`Harness/WireCheck.cs`) decoded by
// the client's own reader (`net/view.js`) and compared with the world values they
// were written from, field by field, in each class's table order.
//
//   ./dotnet.sh run -- --check wire --minutes 1 --dump tests/cases/wire.json
//   node --test tests/frontend/net/wire.test.mjs
//
// What this catches that `codec.test.mjs` cannot: that file writes its own bytes, so
// it proves the two halves of the codec agree with each other and nothing about the
// numbers.  Here the bytes are real, the tables are the shipped ones on both sides,
// and a field whose quantisation is coarser than the claim - one scale per column
// for a whole block - shows up as metres.
//
// The tolerance is the promise, not the current reading: the residual is a *second*
// difference, so the largest step a column can be quantised with is its own
// acceleration over the snapshot interval, and half of that is centimetres even for
// a 40 g terminal manoeuvre.

import assert from 'node:assert/strict';
import test from 'node:test';
import { readFileSync } from 'node:fs';

import { View } from '../../../frontend/src/net/view.js';
import { CLASSES, ROUND } from '../../../frontend/src/net/rows.js';

const FIXTURE = new URL('../../cases/wire.json', import.meta.url);

// What a decoded number is allowed to differ from the world's by.  Position is the
// one the eye is on and is held to a centimetre - a drawn thing that jumps by more
// than that at 15 Hz reads as jitter.  Velocity is the lead ring's business, and an
// angle is a degree of a hull that is redrawn as an eased copy of the sample anyway
// (`view.interpolate`), so both get the room the mechanism needs.
const TOL = {
  pos: 0.01,        // m
  vel: 0.05,        // m/s
  angle: 0.02,      // rad
};

const load = () => JSON.parse(readFileSync(FIXTURE));

// The server's own tables, as it wrote them into the fixture: the client's tables
// are the same list or the frame cannot be read at all, so this is a check on names
// and types as much as on values.
function tables(file) {
  const byName = new Map(CLASSES.map((c) => [c.name, c]));
  return { classes: file.classes.map((c) => c.name), file, byName };
}

test('the two tables describe the same rows', () => {
  const file = load();
  const { classes, byName } = tables(file);
  assert.deepEqual(classes, CLASSES.map((c) => c.name), 'class order differs from the wire');
  for (const c of file.classes) {
    const mine = byName.get(c.name);
    assert.deepEqual(c.fields.map(([n, t, k]) => [n, t, k]),
      mine.fields.map(([n, t, k]) => [n, t, k ?? 1]),
      `${c.name}: field table differs from the wire`);
  }
  const round = file.rounds;
  assert.deepEqual(round.fields, ROUND.fields.map(([n, t, k]) => [n, t, k ?? 1]));
});

// One decoded row's numbers, in the table's order: a float field reads out of the
// frame's float array, an integer out of its integer array, exactly as `RowCodec`
// split them.
function truthValues(fields, row) {
  let fi = 0, ui = 0;
  const out = [];
  for (const [name, ty, n] of fields) {
    for (let k = 0; k < (n || 1); k++) {
      if (ty === 'f32') { out.push({ v: row.f[fi++], name, ty }); continue; }
      // an integer field is packed into the frame's unsigned array: a signed byte
      // travels as its two's complement (`RowCodec.Row.u`)
      let v = row.u[ui++];
      if (ty === 'i8' && v > 0x7f) v -= 0x100;
      out.push({ v, name, ty });
    }
  }
  return out;
}

function decodedValues(fields, v) {
  const out = [];
  for (const [name, ty, n] of fields) {
    const count = n || 1;
    for (let k = 0; k < count; k++) out.push(count === 1 ? v[name] : v[name][k]);
  }
  return out;
}

const ANGLE = new Set(['yaw', 'pitch', 'turret_yaw', 'leg_yaw', 'sight_yaw', 'sight_pitch']);

function tolerance(name, ty) {
  if (ty !== 'f32') return 0;
  if (name === 'pos') return TOL.pos;
  if (name === 'vel') return TOL.vel;
  if (ANGLE.has(name)) return TOL.angle;
  return TOL.pos;
}

// Every row of every frame, against the values the server gathered for it.
function compare(file, view, frame, worst) {
  const { classes, byName } = tables(file);
  for (let c = 0; c < classes.length; c++) {
    const table = byName.get(classes[c]);
    for (const row of frame.units[c]) {
      const e = view.entities.get(row.id);
      assert.ok(e, `unit ${row.id} (${table.name}) is in the frame and not on the client`);
      const want = truthValues(table.fields, row);
      const got = decodedValues(table.fields, e.v);
      for (let i = 0; i < want.length; i++) {
        const w = want[i];
        const delta = w.ty === 'f32' ? Math.abs(got[i] - w.v) : (got[i] === w.v ? 0 : Infinity);
        const key = `${table.name}.${w.name}`;
        const slot = worst.get(key) || { delta: 0, ui: 0, tick: 0 };
        if (delta > slot.delta) worst.set(key, { delta, ui: w.v, tick: frame.tick });
      }
    }
  }
  const round = file.rounds;
  for (const row of frame.rounds) {
    const r = view.rounds.by.get(row.id);
    assert.ok(r, `round ${row.id} is in the frame and not on the client`);
    const want = truthValues(round.fields, row);
    const got = decodedValues(round.fields, r.v);
    for (let i = 0; i < want.length; i++) {
      const w = want[i];
      const delta = w.ty === 'f32' ? Math.abs(got[i] - w.v) : (got[i] === w.v ? 0 : Infinity);
      const key = `round.${w.name}`;
      const slot = worst.get(key) || { delta: 0, ui: 0, tick: 0 };
      if (delta > slot.delta) worst.set(key, { delta, ui: w.v, tick: frame.tick });
    }
  }
}

test('every decoded row is the row the server wrote', () => {
  const file = load();
  const { classes, byName } = tables(file);
  const view = new View();
  view.datalink = true;
  const worst = new Map();
  let rows = 0;
  for (const frame of file.frames) {
    const buf = Buffer.from(frame.snap, 'base64');
    view.tick = frame.tick;
    view.absorb(buf.buffer.slice(buf.byteOffset, buf.byteOffset + buf.byteLength));
    compare(file, view, frame, worst);
    rows += frame.rounds.length + frame.units.reduce((n, u) => n + u.length, 0);
  }
  const lines = [...worst].sort((a, b) => b[1].delta - a[1].delta);
  console.log(`  ${file.frames.length} frames, ${rows} rows`);
  for (const [key, w] of lines.slice(0, 12)) {
    console.log(`  ${key.padEnd(22)} max |error| ${w.delta.toPrecision(3)}  (value ${w.ui}, tick ${w.tick})`);
  }
  // the claim, asserted per field: a float field never differs by more than the
  // class's own tolerance, an integer never differs at all
  for (const c of file.classes) {
    const table = byName.get(c.name);
    for (const [name, ty] of c.fields) {
      const slot = worst.get(`${table.name}.${name}`);
      if (!slot) continue;
      const tol = tolerance(name, ty);
      assert.ok(slot.delta <= tol,
        `${table.name}.${name}: off by ${slot.delta.toPrecision(3)} (limit ${tol}) at tick ${slot.tick}`);
    }
  }
  for (const [name, ty] of file.rounds.fields) {
    const slot = worst.get(`round.${name}`);
    if (!slot) continue;
    const tol = tolerance(name, ty);
    assert.ok(slot.delta <= tol,
      `round.${name}: off by ${slot.delta.toPrecision(3)} (limit ${tol}) at tick ${slot.tick}`);
  }
});
