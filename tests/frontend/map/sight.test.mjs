// The number under the centre cross, client side (`map/predict.js::sightPoint`).
// Its obstacle column is the eye's rule - the ground plus a building's roof
// (`Terrain.sight_at`) - so a ray that clears the rooftops ranges against
// nothing at all and the cross reads red `-`, while a ray that meets a facade
// stops on it.
import { test } from 'node:test';
import assert from 'node:assert';

import { MapData } from '../../../frontend/src/map/index.js';
import { sightPoint } from '../../../frontend/src/map/predict.js';
import { TILE_BUILDING } from '../../../frontend/src/map/tiles.js';

const TILE = 16;
const W = 100;                    // 1600 m of field
const H = 100;
const GROUND = 100;
const ROOF = 20;                  // a town of five-storey blocks
const MAX = 4000;                 // the range every zero setting shares

// a flat field, with one long row of blocks east of the eye: the town starts at
// column `i0` and runs to the edge of the map
function town(i0) {
  const heights = new Float32Array(W * H).fill(GROUND);
  const tiles = new Uint8Array(W * H);
  const zeros = new Uint8Array(W * H);
  const walls = new Uint8Array(W * H);
  const j0 = 800 / TILE;
  for (let j = j0 - 2; j <= j0 + 2; j++) {
    for (let i = i0; i < W; i++) {
      tiles[j * W + i] = TILE_BUILDING;
      walls[j * W + i] = ROOF;
    }
  }
  return new MapData(W, H, TILE, heights, tiles, zeros, walls);
}

const eye = [800, GROUND + 5.05, 800];
const east = (pitch) => [Math.cos(pitch), Math.sin(pitch), 0];

test('a cross in the sky ranges against nothing', () => {
  // the town is 960 m out and 20 m tall: at 0.3 rad the ray is 290 m up by then
  const map = town(60);
  assert.equal(sightPoint(map, ...eye, east(0.3), MAX, [], 0, 0), null);
  // and over open ground the same ray names no point either
  const open = town(W);            // no block painted at all
  assert.equal(sightPoint(open, ...eye, east(0.3), MAX, [], 0, 0), null);
  assert.equal(sightPoint(open, ...eye, east(0.0), MAX, [], 0, 0), null);
});

test('a cross on a facade stops on the facade', () => {
  const map = town(60);
  const p = sightPoint(map, ...eye, east(0.05), MAX, [], 0, 0);
  assert.ok(p, 'the walk went through the wall');
  const d = Math.hypot(p.x - eye[0], p.z - eye[2]);
  // the face stands at x = 960, 160 m east of the eye
  assert.ok(d > 150 && d < 170, `the reading is on the face: ${d}`);
});

test('a cross on the ground stops on the ground', () => {
  const open = town(W);
  const p = sightPoint(open, ...eye, east(-0.1), MAX, [], 0, 0);
  assert.ok(p, 'the walk missed the plain');
  const d = Math.hypot(p.x - eye[0], p.z - eye[2]);
  // 5.05 m up, 0.1 rad down: 50.3 m out
  assert.ok(Math.abs(d - 5.05 / Math.tan(0.1)) < 0.5, `ground reading ${d}`);
});
