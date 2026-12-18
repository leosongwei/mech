// The models the world draws from GLB: loaded once, at boot, and posed by the
// emitters.
//
// A model is a Sculta script under `frontend/models/` (`./npm.sh run models`
// writes its `.glb` beside it) read by `render/glb.js` into a node tree and
// baked by `render/rig.js` into the groups that move as one - its joints and
// the materials a caller tints.  The registry is the plain object the emitters
// read: an entity whose model has not landed yet draws nothing.
//
// The load is awaited in `app/boot.js` before the lobby is released, so the
// first frame already has every model in it.

import apcUrl from '../../models/apc.glb';
import { parseGlb } from '../render/glb.js';
import { Rig } from '../render/rig.js';

// instances per model part: a battle fields dozens of carriers, a range three
const CAP = 512;

export const models = { apc: null };

export async function loadModels(renderer) {
  const [apc] = await Promise.all([read(apcUrl)]);
  models.apc = new Rig(parseGlb(apc), (geometry) => renderer.addPrimitive(geometry, CAP), {
    // the three nodes the carrier turns (`apc.sculta`'s groups), and the roof
    // panel, whose colour is the side's rather than the file's
    joints: ['turret', 'gun', 'sight'],
    tint: ['panel'],
    cap: CAP,
  });
}

async function read(url) {
  const res = await fetch(url);
  if (!res.ok) throw new Error(`model ${url}: HTTP ${res.status}`);
  return res.arrayBuffer();
}
