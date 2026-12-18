// The wheeled hull and the fixtures that share its silhouette: an APC, the
// burnt hulk it becomes and the command base.
//
// An APC is the one chassis whose turret is its own: `e.yaw` is the hull it
// drives on, `e.turret` is where the gun points and `e.gaze` is where the
// crew's aperture looks, so its parts hang off three joints of the model
// (`frontend/models/apc.sculta`) while the wheels stay under the hull's ground
// track.  The bore elevates about the gun's trunnion, and the muzzle flash goes
// out along the elevated bore.

import { PRIM } from '../../render/primitives.js';
import { compose } from '../../core/math.js';
import { at } from '../helpers.js';
import { HULK, SOOT, facColor, dim } from '../palette.js';
import { models } from '../models.js';

// The rig is posed in place: one matrix for the hull and a flat list of joint
// triples, both rewritten for every carrier the frame draws rather than
// allocated per entity.  `TINT.panel` is the roof panel's colour, which is the
// side's rather than the file's.
const POSE = new Float32Array(16);
const JOINTS = [];
const TINT = { panel: [0, 0, 0] };

// The 6x6 gun carrier, as the rig in `frontend/models/apc.sculta`: hull, bow,
// armour panel, six wheels, turret, gun and crew's aperture.  A model that has
// not landed yet (or whose file was not shipped) leaves the sky empty rather
// than drawing a machine the rest of the build does not have.
export function apc(b, e, ctx) {
  const rig = models.apc;
  if (!rig) return;
  compose(POSE, e.x, e.y, e.z, e.yaw, 0, 1, 1, 1);
  // A carrier whose aperture has not been reported looks where its gun does.
  const gaze = e.gaze === undefined ? e.turret : e.gaze;
  const cp = Math.cos(e.pitch), sp = Math.sin(e.pitch);
  const fac = facColor(e);
  TINT.panel[0] = fac[0];
  TINT.panel[1] = fac[1];
  TINT.panel[2] = fac[2];
  // Each joint is the world angle the wire sends turned back into its parent's
  // frame: the client's yaw is a negative turn about +Y, its pitch a positive
  // turn about +Z (`render/rig.js`).
  JOINTS.length = 0;
  JOINTS.push('turret', 'y', e.yaw - e.turret,
    'gun', 'z', e.pitch,
    'sight', 'y', e.turret - gaze);
  rig.pose(b, POSE, JOINTS, TINT);
  const af = ctx.flashes && ctx.flashes.get(e.id);
  if (af) {
    // on the bore's mouth: the same point a round leaves from (`Defs.APC_*`), so
    // the flash and the spawned round are one place
    at(b, PRIM.SPHERE, e, e.turret, e.pitch, 0, 2.45 + 1.6 * sp, 0.6 + 1.6 * cp,
      0.8, 0.8, 0.8, [1.0, 0.85, 0.4]);
  }
}

// A hulk: the same silhouette as the living machine, burnt down and dark.
// The server encodes what it used to be in flags bits 4-5.
export function wreck(b, e) {
  const kind = (e.flags >> 4) & 3;
  const yaw = e.yaw;
  const fac = dim(facColor(e), 0.32);
  if (kind === 1) {                       // APC
    at(b, PRIM.BOX, e, yaw, 0.06, 0, 1.05, -0.4, 3.7, 1.2, 2.85, HULK);
    at(b, PRIM.PROW, e, yaw, 0.06, 0, 0.9, 2.0, 1.15, 0.9, 2.85, HULK);
    at(b, PRIM.BOX, e, yaw, 0.06, 0, 1.62, -0.5, 2.9, 0.3, 2.3, fac);
  } else {                                // mech, collapsed on its plenums
    for (const side of [-1, 1]) {
      at(b, PRIM.BOX, e, e.leg, 0, side * 1.32, 0.30, 0, 4.70, 0.46, 1.15, SOOT);
      at(b, PRIM.BOX, e, e.leg, 0.35, side * 1.20, 0.78, 0.1, 1.0, 0.9, 0.75, HULK);
    }
    at(b, PRIM.BOX, e, yaw, 0.12, 0, 1.20, -0.65, 4.05, 1.15, 1.60, HULK);
    at(b, PRIM.BOX, e, yaw, 0.12, 0, 1.90, -0.85, 2.85, 0.50, 1.35, fac);
    at(b, PRIM.NOSE, e, yaw, 0, 0.10, 1.55, 1.75, 2.10, 1.00, 1.25, HULK);
  }
}

export function base(b, e) {
  const fac = facColor(e);
  at(b, PRIM.BOX, e, 0, 0, 0, 9, 0, 46, 18, 34, [0.34, 0.35, 0.38]);
  at(b, PRIM.BOX, e, 0, 0, 0, 19, 0, 28, 4, 20, fac);
  at(b, PRIM.CYL, e, 0, 0, 0, 26, 0, 6, 12, 6, [0.45, 0.46, 0.5]);
  at(b, PRIM.CONE, e, 0, 0, 0, 35, 0, 10, 10, 10, fac);
  for (const [sx, sz] of [[-1, -1], [1, -1], [-1, 1], [1, 1]]) {
    at(b, PRIM.CYL, e, 0, 0, sx * 20, 13, sz * 15, 7, 26, 7, [0.40, 0.41, 0.44]);
    at(b, PRIM.SPHERE, e, 0, 0, sx * 20, 27, sz * 15, 8, 5, 8, fac);
  }
  at(b, PRIM.CYL, e, 0, 0, 0, 34, 0, 0.9, 16, 0.9, [0.6, 0.6, 0.62]);
  at(b, PRIM.BOX, e, 0, 0, 0, 41, 3, 0.4, 3, 7, fac);
  at(b, PRIM.SPHERE, e, 0, 0, 0, 45, 0, 2.5, 2.5, 2.5, [1.0, 0.35, 0.3]);
}
