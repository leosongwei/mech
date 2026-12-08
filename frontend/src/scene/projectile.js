// A round in flight: a tracer as one unlit pyramid stretched along its own
// path, everything guided as a body and a nose with the motor's flame behind,
// and the loitering munition as its own airframe with no flame at all.
//
// The pieces are laid out along the round's *flight* path (`pitch`), never its
// ground track: `at` only lays an offset out in the yaw plane, so a climbing
// rocket would keep its nose and its flame in the air where a level one has
// them and the pieces would come apart.
//
// Where the row is and which way it faces is the net layer's answer, not this
// one's: a round between two 15 Hz samples is drawn carried forward along its own
// velocity, and its attitude is a quaternion slerped across the same interval,
// handed over as the three angles the renderer takes (`net/rounds.js`).  This file
// draws the round at `p.x, p.y, p.z` facing `p.yaw, p.pitch, p.roll` and asks
// nothing about how they were arrived at.

import { PRIM } from '../render/primitives.js';
import { FORWARD, at } from './helpers.js';

// `proj_kind` 4: the loitering munition (`Defs.PROJ_DRONE`).  It is the one
// round drawn as an aircraft rather than as a body with a plume, so it is told
// apart here rather than in the shared body below.
const DRONE = 4;
const DRONE_HULL = [0.82, 0.84, 0.86];   // the airframe's grey-white
const DRONE_LENS = [0.06, 0.11, 0.28];   // the seeker's dark blue window

export function projectile(b, p, ctx) {
  const defs = ctx.defs;
  const wd = (defs && defs[p.wid]) || null;
  const col = wd ? wd.color : [1, 0.8, 0.3];
  const speed = Math.hypot(p.vx, p.vy, p.vz);
  if (speed < 1e-3) return;
  const yaw = p.yaw;
  const pitch = p.pitch;
  const fake = { x: p.x, y: p.y, z: p.z };
  if (p.kind === 0) {
    // tracer: a flat-shaded four-sided pyramid stretched along the flight
    // path, centred on the round and drawn unlit so it stays the weapon's
    // colour. the flat face leads and the point trails, like the streak the
    // eye keeps after the round has gone by. the bore sizes it, so a 12.7 mm
    // round reads thinner than a 30 mm cannon shell
    const cal = (wd && wd.cal) || 12.7;
    const len = Math.min(16, speed * 0.014);
    const wid = Math.max(0.08, cal * 0.011);
    at(b, PRIM.PYRAMID, fake, yaw, FORWARD + pitch + Math.PI, 0, 0, 0, wid, len, wid, col);
  } else if (p.kind === DRONE) {
    // The airframe is one mesh and one instance (`PRIM.DRONE`, scaled by the
    // round's own `body`: across, then along the bore), and the seeker window
    // is the second: a lens whose diameter is the fuselage's square side, half
    // proud of the nose.  The round has a ducted fan, so nothing burns behind
    // it - no flame here, and no trail either (`fx/dispatch.js`).
    //
    // The wing leans: `roll` is the bank the server flies the airframe at, so a
    // round turning onto a hull is drawn with the wing it is pulling with, and one
    // crossing the ring leans the same way it does.  Nothing else on the field rolls,
    // which is why this one number rides the wire and no hull carries one.  It is a
    // turn about the round's own +X, so this airframe is laid out in the frame
    // `compose` turns and takes the bare `pitch` - the stock primitives' `FORWARD`
    // puts their nose on +Y, where the roll would swing them sideways instead.
    const size = (wd && wd.body) || [0.18, 1.50];
    const side = size[0], len = size[1];
    const put = (mesh, d, sx, sy, sz, colour) => at(b, mesh, fake, yaw,
      pitch, 0, d * Math.sin(pitch), d * Math.cos(pitch), sx, sy, sz, colour,
      undefined, p.roll);
    put(PRIM.DRONE, 0, len, side, side, DRONE_HULL);
    put(PRIM.SPHERE, len * 0.5, side, side, side, DRONE_LENS);
  } else {
    // Every piece sits `d` metres along the round's own flight path, not along
    // its ground track: `at` only lays an offset out in the yaw plane, so a
    // rocket climbing away would keep its nose, body and flame in the air
    // where a level one would have them - the pieces come apart.
    const put = (mesh, d, sx, sy, sz, colour) => at(b, mesh, fake, yaw,
      FORWARD + pitch, 0, d * Math.sin(pitch), d * Math.cos(pitch), sx, sy, sz, colour);
    // Every round the table fires a motor, a wing or a warhead with names its
    // own size (`body`, the (across, long) pair in metres): a missile is drawn
    // the size of the mouth it leaves from, not at a size picked to be read at
    // 2 km.  The pair here is what an entry without one falls back to.
    const size = (wd && wd.body) || [0.18, 1.50];
    const bd = size[0], bl = size[1];
    put(PRIM.CYL, bl * -0.19, bd, bl, bd, [0.78, 0.78, 0.8]);
    put(PRIM.CONE, bl * 0.44, bd, bl * 0.34, bd, col);
    put(PRIM.SPHERE, bl * -0.75, bd * 3.1, bd * 3.1, bd * 3.1, [1.0, 0.72, 0.25]);
  }
}
