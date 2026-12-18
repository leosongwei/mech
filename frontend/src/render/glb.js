// The GLB reader: glTF 2.0 binary, read as geometry and a node tree.
//
// The stock shapes are authored in `primitives.js`; a model arrives as a file
// (`frontend/models/*.sculta` -> `*.glb`, `./npm.sh run models`) and a GLB is
// one JSON chunk describing nodes, meshes and materials plus one BIN chunk the
// accessors point into.  This reads both and hands back what `rig.js` poses:
//
//   nodes[i]  = { name, parent, mesh, t: [x,y,z], r: [x,y,z,w], s: [x,y,z] }
//   meshes[i] = { geometry, color: [r,g,b], material }
//
// The geometry keeps the file's own normals - Sculta writes one per face, which
// is the flat shading the body program wants - and sits in metres in glTF's
// Y-up frame, which is that program's own (local +X forward, +Y up, +Z right).
// `color` is the PBR base colour factor brought back to the numbers the model
// scripts were written with: the pipeline draws a raw linear colour and glTF
// stores its factors linear, so the sRGB encode is undone here.

import { BufferGeometry, BufferAttribute } from 'three';

const MAGIC = 0x46546c67;           // "glTF"
const CHUNK_JSON = 0x4e4f534a;
const CHUNK_BIN = 0x004e4942;

const COMPONENT = {
  5120: Int8Array, 5121: Uint8Array, 5122: Int16Array,
  5123: Uint16Array, 5125: Uint32Array, 5126: Float32Array,
};
const WIDTH = { SCALAR: 1, VEC2: 2, VEC3: 3, VEC4: 4, MAT4: 16 };

export function parseGlb(buffer) {
  const chunks = split(buffer);
  const json = chunks.json;
  const bin = chunks.bin;
  return {
    meshes: (json.meshes || []).map((m) => mesh(json, bin, m)),
    nodes: nodes(json),
  };
}

// The container: a 12-byte header and then length-prefixed chunks, of which a
// model needs the description and the vertex data.
function split(buffer) {
  const view = new DataView(buffer);
  if (view.getUint32(0, true) !== MAGIC) throw new Error('glb: not a glTF binary file');
  if (view.getUint32(4, true) !== 2) throw new Error('glb: glTF 2.0 is the only version read');
  const end = Math.min(view.getUint32(8, true), buffer.byteLength);
  let json = null, bin = null;
  for (let at = 12; at + 8 <= end;) {
    const len = view.getUint32(at, true);
    const type = view.getUint32(at + 4, true);
    const body = at + 8;
    if (type === CHUNK_JSON) {
      const text = new TextDecoder().decode(new Uint8Array(buffer, body, len));
      json = JSON.parse(text);
    } else if (type === CHUNK_BIN) {
      bin = buffer.slice(body, body + len);
    }
    at = body + len;
  }
  if (!json || !bin) throw new Error('glb: a JSON chunk and a BIN chunk are both required');
  return { json, bin };
}

// One mesh, one primitive: a Sculta part carries one material, and a node
// draws one mesh.  A primitive with more than one material has to be split in
// the model script rather than guessed at here.
function mesh(json, bin, m) {
  if (m.primitives.length !== 1) {
    throw new Error(`glb: mesh ${m.name || '?'} has ${m.primitives.length} primitives, one is read`);
  }
  const p = m.primitives[0];
  if (p.attributes.NORMAL === undefined) throw new Error(`glb: mesh ${m.name || '?'} has no normals`);
  const geometry = new BufferGeometry();
  geometry.setAttribute('position',
    new BufferAttribute(read(json, bin, p.attributes.POSITION), 3));
  geometry.setAttribute('normal',
    new BufferAttribute(read(json, bin, p.attributes.NORMAL), 3));
  if (p.indices !== undefined) {
    geometry.setIndex(new BufferAttribute(read(json, bin, p.indices), 1));
  }
  const material = p.material === undefined ? null : json.materials[p.material];
  return {
    geometry,
    color: baseColor(material),
    material: material && material.name ? material.name : '',
  };
}

// The base colour factor, decoded out of linear light.  A material with no
// factor is white, which is what the missing colour of a model without
// materials should read as.
function baseColor(material) {
  const f = material && material.pbrMetallicRoughness
    && material.pbrMetallicRoughness.baseColorFactor;
  if (!f) return [1, 1, 1];
  return [toSrgb(f[0]), toSrgb(f[1]), toSrgb(f[2])];
}

function toSrgb(c) {
  return c <= 0.0031308 ? c * 12.92 : 1.055 * Math.pow(c, 1 / 2.4) - 0.055;
}

// An accessor into the BIN chunk, copied out as the tight array the geometry
// wants: the file may interleave its attributes, the buffer may not.
function read(json, bin, index) {
  const a = json.accessors[index];
  const view = json.bufferViews[a.bufferView];
  const width = WIDTH[a.type];
  const Type = COMPONENT[a.componentType];
  if (!Type || !width) throw new Error(`glb: accessor ${index} has an unsupported type`);
  const at = (view.byteOffset || 0) + (a.byteOffset || 0);
  const stride = view.byteStride || Type.BYTES_PER_ELEMENT * width;
  const tight = stride === Type.BYTES_PER_ELEMENT * width;
  const out = new Type(a.count * width);
  if (tight) {
    out.set(new Type(bin, at, a.count * width));
  } else {
    const src = new DataView(bin);
    for (let i = 0; i < a.count; i++) {
      for (let k = 0; k < width; k++) {
        const o = at + i * stride + k * Type.BYTES_PER_ELEMENT;
        out[i * width + k] = Type === Float32Array ? src.getFloat32(o, true)
          : Type === Uint16Array ? src.getUint16(o, true)
            : Type === Uint32Array ? src.getUint32(o, true)
              : Type === Uint8Array ? src.getUint8(o)
                : Type === Int16Array ? src.getInt16(o, true)
                  : Type === Int8Array ? src.getInt8(o)
                    : src.getUint8(o);
      }
    }
  }
  return out;
}

// The node tree, flattening the file's children lists into one parent per
// node: the rig walks it in this array's order of ancestry.
function nodes(json) {
  const src = json.nodes || [];
  const parent = new Array(src.length).fill(-1);
  src.forEach((n, i) => {
    for (const c of n.children || []) parent[c] = i;
  });
  return src.map((n, i) => ({
    name: n.name || '',
    parent: parent[i],
    mesh: n.mesh === undefined ? -1 : n.mesh,
    t: n.translation || [0, 0, 0],
    r: n.rotation || [0, 0, 0, 1],
    s: n.scale || [1, 1, 1],
  }));
}
