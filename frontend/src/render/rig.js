// A rig: a GLB's node tree cut into the groups that move as one, each group one
// merged geometry on one body layer, and the one call the emitters make to draw
// it.
//
// The model script (`frontend/models/*.sculta`) authors every part in its own
// material; a rig bakes those parts into the groups the game moves:
//
//   body      everything that does not turn, the wheels and hatches included
//   panel     the parts the caller tints - a side's roof panel keeps its own
//             draw call because its colour arrives per entity, not from the file
//   turret    the turret box, the gun's sight block and the crew's post
//   gun       the barrel
//   sight     the crew's aperture head and its lens
//
// A group is one geometry with the parts' materials baked into a per-vertex
// colour (`VCOLOR`, `render/shaders/world.js`), so a carrier is five instances
// in five draw calls however many parts its file has.  A joint is a group
// turned about one of its own axes: ['turret', 'y', a] - right-handed, so the
// client's yaw (which turns +X toward +Z) is a negative turn about +Y and its
// pitch (which lifts +X toward +Y) a positive turn about +Z.
//
// The frame is glTF's and the body program's at once (local +X forward, +Y up,
// +Z right, metres), so a node's transform is used as the file states it and
// the model script's `pivot` decides where a joint's origin sits.

import { BufferGeometry, BufferAttribute } from 'three';

const S = 16;
const IDENTITY = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1];
const WHITE = [1, 1, 1];

// out = a * b, column-major 4x4 arrays read and written at their own offsets.
function mul(out, oo, a, ao, b, bo) {
  for (let c = 0; c < 4; c++) {
    const j = bo + c * 4;
    const b0 = b[j], b1 = b[j + 1], b2 = b[j + 2], b3 = b[j + 3];
    for (let r = 0; r < 4; r++) {
      out[oo + c * 4 + r] = a[ao + r] * b0 + a[ao + 4 + r] * b1
        + a[ao + 8 + r] * b2 + a[ao + 12 + r] * b3;
    }
  }
  return out;
}

// A node's own matrix: translate, rotate (its quaternion), scale.
function trs(t, q, s) {
  const out = new Float64Array(S);
  const x = q[0], y = q[1], z = q[2], w = q[3];
  const xx = x * x, yy = y * y, zz = z * z;
  const xy = x * y, xz = x * z, yz = y * z;
  const wx = w * x, wy = w * y, wz = w * z;
  const sx = s[0], sy = s[1], sz = s[2];
  out[0] = (1 - 2 * (yy + zz)) * sx;
  out[1] = (2 * (xy + wz)) * sx;
  out[2] = (2 * (xz - wy)) * sx;
  out[4] = (2 * (xy - wz)) * sy;
  out[5] = (1 - 2 * (xx + zz)) * sy;
  out[6] = (2 * (yz + wx)) * sy;
  out[8] = (2 * (xz + wy)) * sz;
  out[9] = (2 * (yz - wx)) * sz;
  out[10] = (1 - 2 * (xx + yy)) * sz;
  out[12] = t[0];
  out[13] = t[1];
  out[14] = t[2];
  out[15] = 1;
  return out;
}

// A turn about one of the node's own axes.
function rot(axis, angle) {
  const c = Math.cos(angle), s = Math.sin(angle);
  const out = new Float64Array(IDENTITY);
  if (axis === 'x') { out[5] = c; out[6] = s; out[9] = -s; out[10] = c; }
  else if (axis === 'y') { out[0] = c; out[2] = -s; out[8] = s; out[10] = c; }
  else { out[0] = c; out[1] = s; out[4] = -s; out[5] = c; }
  return out;
}

// One geometry out of many: the parts of a group in that group's own frame,
// each part's material baked into a per-vertex colour.
function merge(parts) {
  let verts = 0, indices = 0;
  for (const p of parts) {
    verts += p.geometry.getAttribute('position').count;
    indices += p.geometry.index.count;
  }
  const pos = new Float32Array(verts * 3);
  const nrm = new Float32Array(verts * 3);
  const col = new Float32Array(verts * 3);
  const idx = verts > 65535 ? new Uint32Array(indices) : new Uint16Array(indices);
  let v = 0, k = 0;
  for (const p of parts) {
    const g = p.geometry;
    const gp = g.getAttribute('position').array;
    const gn = g.getAttribute('normal').array;
    const gi = g.index.array;
    const m = p.matrix, c = p.color;
    const base = v;
    for (let i = 0; i < gp.length; i += 3) {
      const x = gp[i], y = gp[i + 1], z = gp[i + 2];
      pos[v * 3] = m[0] * x + m[4] * y + m[8] * z + m[12];
      pos[v * 3 + 1] = m[1] * x + m[5] * y + m[9] * z + m[13];
      pos[v * 3 + 2] = m[2] * x + m[6] * y + m[10] * z + m[14];
      const nx = m[0] * gn[i] + m[4] * gn[i + 1] + m[8] * gn[i + 2];
      const ny = m[1] * gn[i] + m[5] * gn[i + 1] + m[9] * gn[i + 2];
      const nz = m[2] * gn[i] + m[6] * gn[i + 1] + m[10] * gn[i + 2];
      const len = Math.hypot(nx, ny, nz) || 1;
      nrm[v * 3] = nx / len;
      nrm[v * 3 + 1] = ny / len;
      nrm[v * 3 + 2] = nz / len;
      col[v * 3] = c[0];
      col[v * 3 + 1] = c[1];
      col[v * 3 + 2] = c[2];
      v++;
    }
    for (let i = 0; i < gi.length; i++) idx[k + i] = gi[i] + base;
    k += gi.length;
  }
  const out = new BufferGeometry();
  out.setAttribute('position', new BufferAttribute(pos, 3));
  out.setAttribute('normal', new BufferAttribute(nrm, 3));
  out.setAttribute('aColor', new BufferAttribute(col, 3));
  out.setIndex(new BufferAttribute(idx, 1));
  return out;
}

// The nodes in ancestry order, roots first.
function ancestry(nodes) {
  const children = nodes.map(() => []);
  const order = [];
  nodes.forEach((nd, i) => { if (nd.parent >= 0) children[nd.parent].push(i); });
  const walk = (i) => {
    order.push(i);
    for (const c of children[i]) walk(c);
  };
  nodes.forEach((nd, i) => { if (nd.parent < 0) walk(i); });
  if (order.length !== nodes.length) throw new Error('glb: the node tree has a cycle');
  return order;
}

// The tree cut into the groups `joints` names (plus the root group and one
// group per tinted material).  Every part is placed on the one that moves with
// it, its own chain of static ancestors folded into the group's frame.
function cut(glb, joints, tint) {
  const nodes = glb.nodes;
  const jointSet = new Set(joints);
  const tintSet = new Set(tint);
  const order = ancestry(nodes);
  // chain[i]: from the nearest joint ancestor (or the model root) down to i,
  // inclusive of i's own transform and exclusive of the joint's own.
  const chain = new Array(nodes.length);
  const groupOf = new Array(nodes.length);          // nearest joint ancestor, -1 at the root
  const groups = [{ root: -1, name: '', tint: '', parent: -1, local: new Float64Array(IDENTITY), color: WHITE, parts: [] }];
  const index = new Map([[-1, 0]]);
  for (const i of order) {
    const nd = nodes[i];
    const local = trs(nd.t, nd.r, nd.s);
    const p = nd.parent;
    const pChain = p < 0 ? new Float64Array(IDENTITY) : chain[p];
    if (jointSet.has(nd.name)) {
      groupOf[i] = i;
      groups.push({
        root: i, name: nd.name, tint: '', parent: p < 0 ? 0 : index.get(groupOf[p]),
        local: mul(new Float64Array(S), 0, pChain, 0, local, 0), color: WHITE, parts: [],
      });
      index.set(i, groups.length - 1);
      chain[i] = new Float64Array(IDENTITY);
      continue;
    }
    groupOf[i] = p < 0 ? -1 : groupOf[p];
    chain[i] = mul(new Float64Array(S), 0, pChain, 0, local, 0);
    if (nd.mesh < 0) continue;
    const m = glb.meshes[nd.mesh];
    const base = index.get(groupOf[i]);
    let at = base;
    if (tintSet.has(m.material)) {
      // the tinted parts of a group keep a draw call of their own, hung off the
      // same pivot: their colour is the caller's, so it cannot be baked
      const key = `${base}|${m.material}`;
      at = index.get(key);
      if (at === undefined) {
        const g = groups[base];
        groups.push({ root: g.root, name: '', tint: m.material, parent: g.parent, local: g.local, color: m.color, parts: [] });
        at = groups.length - 1;
        index.set(key, at);
      }
    }
    groups[at].parts.push({
      geometry: m.geometry, matrix: chain[i], color: tintSet.has(m.material) ? WHITE : m.color,
    });
  }
  return groups.filter((g) => g.parts.length > 0);
}

export class Rig {
  // `addPrimitive(geometry, cap)` registers one group's geometry as a body
  // layer and answers the primitive index it was given.
  constructor(glb, addPrimitive, { joints = [], tint = [], cap = 512 } = {}) {
    this.groups = cut(glb, joints, tint);
    for (const g of this.groups) {
      g.prim = addPrimitive(merge(g.parts), cap);
      delete g.parts;
      delete g.root;
    }
    this.byName = new Map();
    this.groups.forEach((g, i) => { if (g.name) this.byName.set(g.name, i); });
    this.world = new Float64Array(this.groups.length * S);
    this.tmp = new Float64Array(S);
    this.axisOf = new Array(this.groups.length).fill('y');
    this.angleOf = new Float64Array(this.groups.length);
    this.touched = [];
  }

  // `root` is the model's own world matrix (16 floats, column-major), `joints`
  // a flat list of [name, axis, angle] triples, and `colors` an optional table
  // of material name -> colour for the groups a caller tints (a side's roof
  // panel, a burnt hull).
  pose(bodies, root, joints, colors) {
    for (let k = 0; k < joints.length; k += 3) {
      const i = this.byName.get(joints[k]);
      if (i === undefined) continue;
      this.axisOf[i] = joints[k + 1];
      this.angleOf[i] = joints[k + 2];
      this.touched.push(i);
    }
    for (let i = 0; i < this.groups.length; i++) {
      const g = this.groups[i];
      const o = i * S;
      if (g.parent < 0) mul(this.world, o, root, 0, g.local, 0);
      else mul(this.world, o, this.world, g.parent * S, g.local, 0);
      const a = this.angleOf[i];
      if (a !== 0) {
        // the joint turns about its own axis, after it has been placed
        mul(this.tmp, 0, this.world, o, rot(this.axisOf[i], a), 0);
        this.world.set(this.tmp, o);
      }
      const c = g.tint ? ((colors && colors[g.tint]) || g.color) : WHITE;
      bodies.putMatrix(g.prim, this.world, o, c[0], c[1], c[2], 1);
    }
    for (let k = 0; k < this.touched.length; k++) this.angleOf[this.touched[k]] = 0;
    this.touched.length = 0;
  }
}
