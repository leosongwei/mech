// The model gallery: pieces a console script puts in mid-air, drawn every frame
// by the emitters the snapshot goes through - so what is on show is the model
// the game draws, not a copy of it, and two of them can stand side by side while
// a match runs behind them.
//
// A piece is the *row's* own shape: a round is a weapon id, its `proj_kind` and
// the pose it is drawn at, a hull is a unit `etype`, and both names are resolved
// through the client's copy of the tables (`defs.weapons` / `defs.units`), never
// written down twice. The pieces are plain objects in two arrays that
// `app/frame.js` hands to `emitUnits` / `emitProjectiles` after the snapshot's own.
//
// Place and facing are the caller's: `x` / `y` / `z` in world metres, `yaw` /
// `pitch` in radians. A piece asked for without a position lands in a row in
// front of the pilot's own hull - `AHEAD` metres along it, `UP` above it, one
// `SLOT` to the right per piece already on show - so two models asked for in one
// breath stand side by side.
//
// The console door is `g.show`:
//
//   g.show({ round: 'loiter' })                            a loitering munition
//   g.show({ round: 'saclos', yaw: 0, x, y, z })           any round, by weapon key
//   g.show({ hull: 'mech', weapon: ['ac30', 'loiter'] })   a hull, by unit key
//   g.show({ round: 'loiter', roll: 0.6 })                 ... banked 34 degrees
//   g.show({ hull: 'apc', pitch: 0.2 })
//   g.show()        what is on show, with every piece's settled place
//   g.show(null)    take it all away

import { dirFrom } from '../core/math.js';

// `proj_kind` by the table's own `kind` string (`Defs.PROJ_*` on the wire).
const ROUND_KIND = { bullet: 0, rocket: 1, saclos: 2, top: 3, drone: 4 };

const AHEAD = 18;       // m in front of the pilot's hull: a round is whole at this range
const UP = 2;           // m above its feet, i.e. at the sight's height
const SLOT = 4;         // m between two pieces of the default row
const SPEED = 40;       // m/s the fake round flies at: only its direction is read
const MAX = 32;         // pieces on show at once

export function newShowcase() {
  return { units: [], projectiles: [], pieces: [] };
}

export function showcase(app, spec) {
  const box = app.showcase;
  if (spec === undefined) return box.pieces;
  if (spec === null || spec === false) {
    box.units.length = 0;
    box.projectiles.length = 0;
    box.pieces.length = 0;
    return box.pieces;
  }
  if (box.pieces.length >= MAX) throw new Error(`show: ${MAX} pieces are already on show`);
  const i = box.pieces.length;
  const at = placeOf(app, spec, i);
  const piece = { x: at.x, y: at.y, z: at.z, yaw: at.yaw, pitch: at.pitch };
  box.pieces.push(piece);
  // the id is negative: no hull on the wire wears one, so no model mistakes a
  // gallery piece for itself (`ownId`) or for a hull it has rounds for
  const id = -(i + 1);
  if (spec.round !== undefined) {
    // a round: the weapon's kind picks the model, its id the size and colour the
    // table gives it
    const wd = weaponDef(app, spec.round);
    const kind = ROUND_KIND[wd.kind];
    if (kind === undefined) throw new Error(`show: "${wd.key}" is a ${wd.kind} round, which has no model`);
    const d = dirFrom(at.yaw, at.pitch);
    // `roll` is the bank the model is hung at: a round that flies leans, so the same
    // number that comes off the wire can be posed here to look at it
    box.projectiles.push({
      id, kind, wid: wd.wid, x: at.x, y: at.y, z: at.z,
      vx: d[0] * SPEED, vy: d[1] * SPEED, vz: d[2] * SPEED,
      yaw: at.yaw, pitch: at.pitch,
      roll: spec.roll === undefined ? 0 : spec.roll,
    });
    piece.round = wd.key;
    if (spec.roll !== undefined) piece.roll = spec.roll;
  } else if (spec.hull !== undefined) {
    // a hull: the unit table's type picks the model, `weapon` what hangs on its arms
    const ud = unitDef(app, spec.hull);
    const arms = (spec.weapon === undefined ? [] : [].concat(spec.weapon))
      .map((w) => weaponDef(app, w).wid);
    box.units.push({
      id, type: ud.type, faction: spec.faction === undefined ? app.playerFaction : spec.faction,
      flags: 0, x: at.x, y: at.y, z: at.z,
      yaw: at.yaw, pitch: at.pitch, leg: at.yaw, turret: 0,
      syaw: at.yaw, spitch: 0, gaze: at.yaw,
      hp: [1, 1, 1, 1], weapon: [arms[0] || 0, arms[1] || 0], mag: [40, 40],
    });
    piece.hull = ud.key;
    piece.weapon = (spec.weapon === undefined ? [] : [].concat(spec.weapon));
  } else {
    box.pieces.pop();
    throw new Error('show: a piece is { round: <weapon key> } or { hull: <unit key> }');
  }
  return box.pieces;
}

// Where the piece goes: the caller's own numbers, or the next free slot of the
// row in front of the pilot - in the hull's own frame, so the row turns with it.
function placeOf(app, spec, slot) {
  const own = app.ownEntity();
  const ox = own ? own.x : 0, oy = own ? own.y : 0, oz = own ? own.z : 0;
  const base = own ? own.yaw : 0;
  const cy = Math.cos(base), sy = Math.sin(base);
  return {
    x: spec.x === undefined ? ox + cy * AHEAD - sy * slot * SLOT : spec.x,
    y: spec.y === undefined ? oy + UP : spec.y,
    z: spec.z === undefined ? oz + sy * AHEAD + cy * slot * SLOT : spec.z,
    yaw: spec.yaw === undefined ? base : spec.yaw,
    pitch: spec.pitch === undefined ? 0 : spec.pitch,
  };
}

// A hull by the unit table's own key (`mech`, `apc`, `rifleman`, `bunker`...).
function unitDef(app, name) {
  const units = app.defs.units || {};
  for (const key of Object.keys(units)) {
    if (units[key] && units[key].key === name) return { type: +key, key: units[key].key };
  }
  throw new Error(`show: no unit keyed "${name}"`);
}

// A weapon by its table key (`loiter`, `saclos`, `ac30`...) or by its id.
function weaponDef(app, what) {
  const table = app.defs.weapons || {};
  if (typeof what === 'number') {
    const wd = table[what];
    if (!wd) throw new Error(`show: no weapon ${what}`);
    return wd;
  }
  for (const key of Object.keys(table)) {
    if (table[key] && table[key].key === what) return table[key];
  }
  throw new Error(`show: no weapon keyed "${what}"`);
}
