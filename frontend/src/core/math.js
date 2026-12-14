// Small column-major matrix / vector helpers (no dependencies).

export const TAU = Math.PI * 2;

export function mat4() {
  const m = new Float32Array(16);
  m[0] = m[5] = m[10] = m[15] = 1;
  return m;
}

export function perspective(out, fovy, aspect, near, far) {
  const f = 1 / Math.tan(fovy / 2);
  out.fill(0);
  out[0] = f / aspect;
  out[5] = f;
  out[10] = (far + near) / (near - far);
  out[11] = -1;
  out[14] = (2 * far * near) / (near - far);
  return out;
}

export function lookAt(out, eye, center, up) {
  let zx = eye[0] - center[0], zy = eye[1] - center[1], zz = eye[2] - center[2];
  let l = Math.hypot(zx, zy, zz) || 1;
  zx /= l; zy /= l; zz /= l;
  let xx = up[1] * zz - up[2] * zy;
  let xy = up[2] * zx - up[0] * zz;
  let xz = up[0] * zy - up[1] * zx;
  l = Math.hypot(xx, xy, xz) || 1;
  xx /= l; xy /= l; xz /= l;
  const yx = zy * xz - zz * xy;
  const yy = zz * xx - zx * xz;
  const yz = zx * xy - zy * xx;
  out[0] = xx; out[1] = yx; out[2] = zx; out[3] = 0;
  out[4] = xy; out[5] = yy; out[6] = zy; out[7] = 0;
  out[8] = xz; out[9] = yz; out[10] = zz; out[11] = 0;
  out[12] = -(xx * eye[0] + xy * eye[1] + xz * eye[2]);
  out[13] = -(yx * eye[0] + yy * eye[1] + yz * eye[2]);
  out[14] = -(zx * eye[0] + zy * eye[1] + zz * eye[2]);
  out[15] = 1;
  return out;
}

export function multiply(out, a, b) {
  for (let c = 0; c < 4; c++) {
    const b0 = b[c * 4], b1 = b[c * 4 + 1], b2 = b[c * 4 + 2], b3 = b[c * 4 + 3];
    out[c * 4] = a[0] * b0 + a[4] * b1 + a[8] * b2 + a[12] * b3;
    out[c * 4 + 1] = a[1] * b0 + a[5] * b1 + a[9] * b2 + a[13] * b3;
    out[c * 4 + 2] = a[2] * b0 + a[6] * b1 + a[10] * b2 + a[14] * b3;
    out[c * 4 + 3] = a[3] * b0 + a[7] * b1 + a[11] * b2 + a[15] * b3;
  }
  return out;
}

// Rotation = Ry(yaw) * Rz(pitch); local +X is forward, +Y up, +Z right.  `roll` turns
// the body about its own +X afterwards, which is the one thing a wing with ailerons
// does that a hull never does: the up and right axes spin about the nose, positive
// leaning the right wing down (`Systems/Flights/Roll.cs` is the same sign).
// `composeInto` is the same arithmetic straight into an instance buffer at
// `off`: the per-frame path writes thousands of instances and a fresh
// `Float32Array` view per instance was the client's biggest allocation.
export function composeInto(out, off, px, py, pz, yaw, pitch, sx, sy, sz, roll = 0) {
  const cy = Math.cos(yaw), syaw = Math.sin(yaw);
  const cp = Math.cos(pitch), sp = Math.sin(pitch);
  let ux = -cy * sp, uy = cp, uz = -syaw * sp;      // up, before the roll
  let rx = -syaw, ry = 0, rz = cy;                  // right, before the roll
  if (roll) {
    const cr = Math.cos(roll), sr = Math.sin(roll);
    const nu = ux * cr + rx * sr, nv = uy * cr + ry * sr, nw = uz * cr + rz * sr;
    const nr = rx * cr - ux * sr, ns = ry * cr - uy * sr, nt = rz * cr - uz * sr;
    ux = nu; uy = nv; uz = nw; rx = nr; ry = ns; rz = nt;
  }
  out[off + 0] = cy * cp * sx; out[off + 1] = sp * sx; out[off + 2] = syaw * cp * sx; out[off + 3] = 0;
  out[off + 4] = ux * sy; out[off + 5] = uy * sy; out[off + 6] = uz * sy; out[off + 7] = 0;
  out[off + 8] = rx * sz; out[off + 9] = ry * sz; out[off + 10] = rz * sz; out[off + 11] = 0;
  out[off + 12] = px; out[off + 13] = py; out[off + 14] = pz; out[off + 15] = 1;
  return out;
}

export function compose(out, px, py, pz, yaw, pitch, sx, sy, sz) {
  const cy = Math.cos(yaw), syaw = Math.sin(yaw);
  const cp = Math.cos(pitch), sp = Math.sin(pitch);
  out[0] = cy * cp * sx; out[1] = sp * sx; out[2] = syaw * cp * sx; out[3] = 0;
  out[4] = -cy * sp * sy; out[5] = cp * sy; out[6] = -syaw * sp * sy; out[7] = 0;
  out[8] = -syaw * sz; out[9] = 0; out[10] = cy * sz; out[11] = 0;
  out[12] = px; out[13] = py; out[14] = pz; out[15] = 1;
  return out;
}

export function transformPoint(m, x, y, z) {
  return [
    m[0] * x + m[4] * y + m[8] * z + m[12],
    m[1] * x + m[5] * y + m[9] * z + m[13],
    m[2] * x + m[6] * y + m[10] * z + m[14],
  ];
}

export function dirFrom(yaw, pitch) {
  const cp = Math.cos(pitch);
  return [cp * Math.cos(yaw), Math.sin(pitch), cp * Math.sin(yaw)];
}

export function wrapPi(a) {
  while (a > Math.PI) a -= Math.PI * 2;
  while (a < -Math.PI) a += Math.PI * 2;
  return a;
}

export function clamp(v, lo, hi) {
  return v < lo ? lo : v > hi ? hi : v;
}

// The vertical field of view a projection wants, from the horizontal one the game is
// drawn at and the window's aspect ratio (width / height).  A view anchored on its
// width is the same picture on every screen; anchored on its height, a wide window
// reaches further round the sides than a tall one.
export function vFov(halfH, aspect) {
  return 2 * Math.atan(Math.tan(halfH) / Math.max(aspect, 1e-3));
}

export function lerp(a, b, t) {
  return a + (b - a) * t;
}

export function lerpAngle(a, b, t) {
  return a + wrapPi(b - a) * t;
}

export function invert4(out, m) {
  const a00 = m[0], a01 = m[1], a02 = m[2], a03 = m[3];
  const a10 = m[4], a11 = m[5], a12 = m[6], a13 = m[7];
  const a20 = m[8], a21 = m[9], a22 = m[10], a23 = m[11];
  const a30 = m[12], a31 = m[13], a32 = m[14], a33 = m[15];
  const b00 = a00 * a11 - a01 * a10, b01 = a00 * a12 - a02 * a10;
  const b02 = a00 * a13 - a03 * a10, b03 = a01 * a12 - a02 * a11;
  const b04 = a01 * a13 - a03 * a11, b05 = a02 * a13 - a03 * a12;
  const b06 = a20 * a31 - a21 * a30, b07 = a20 * a32 - a22 * a30;
  const b08 = a20 * a33 - a23 * a30, b09 = a21 * a32 - a22 * a31;
  const b10 = a21 * a33 - a23 * a31, b11 = a22 * a33 - a23 * a32;
  let det = b00 * b11 - b01 * b10 + b02 * b09 + b03 * b08 - b04 * b07 + b05 * b06;
  if (!det) return out;
  det = 1 / det;
  out[0] = (a11 * b11 - a12 * b10 + a13 * b09) * det;
  out[1] = (a02 * b10 - a01 * b11 - a03 * b09) * det;
  out[2] = (a31 * b05 - a32 * b04 + a33 * b03) * det;
  out[3] = (a22 * b04 - a21 * b05 - a23 * b03) * det;
  out[4] = (a12 * b08 - a10 * b11 - a13 * b07) * det;
  out[5] = (a00 * b11 - a02 * b08 + a03 * b07) * det;
  out[6] = (a32 * b02 - a30 * b05 - a33 * b01) * det;
  out[7] = (a20 * b05 - a22 * b02 + a23 * b01) * det;
  out[8] = (a10 * b10 - a11 * b08 + a13 * b06) * det;
  out[9] = (a01 * b08 - a00 * b10 - a03 * b06) * det;
  out[10] = (a30 * b04 - a31 * b02 + a33 * b00) * det;
  out[11] = (a21 * b02 - a20 * b04 - a23 * b00) * det;
  out[12] = (a11 * b07 - a10 * b09 - a12 * b06) * det;
  out[13] = (a00 * b09 - a01 * b07 + a02 * b06) * det;
  out[14] = (a31 * b01 - a30 * b03 - a32 * b00) * det;
  out[15] = (a20 * b03 - a21 * b01 + a22 * b00) * det;
  return out;
}

// ---- rotations as quaternions ------------------------------------------------
// A rotation has two forms here, and each answers one question.  `composeInto`
// writes the matrix, which is what a frame draws with.  A quaternion says what a
// rotation is *between* two others, so an attitude that is sampled at 15 Hz and
// drawn at 60 Hz is held as one (`net/rounds.js`): slerping two quaternions turns
// the short way round on the same sphere, where slerping a yaw and a pitch
// separately would swing a nose through a third direction.  Same frame convention
// as `composeInto`: local +X forward, +Y up, +Z right.  A quaternion is four
// numbers, `x, y, z, w`, in an array of any kind.

// The attitude of a body flying along `f` with its wing leaning `roll` about the
// nose - the flight path from the wire's velocity and the lean from its one bank
// byte (`Net/Netcode.cs` `_bank_byte`).  The level wing is the world's own up
// turned square to the flight path; a round standing on its tail has none, and
// there the lean is taken from a wing pointing north.
export function quatTrack(out, fx, fy, fz, roll = 0) {
  const l = Math.hypot(fx, fy, fz);
  if (l < 1e-6) { out[0] = 0; out[1] = 0; out[2] = 0; out[3] = 1; return out; }
  const x = fx / l, y = fy / l, z = fz / l;
  // up minus its component along the flight path: (0,1,0) - y * f
  let ux = -x * y, uy = 1 - y * y, uz = -z * y;
  let ul = Math.hypot(ux, uy, uz);
  if (ul < 1e-3) { ux = 0; uy = 0; uz = 1; ul = 1; }
  ux /= ul; uy /= ul; uz /= ul;
  // right = forward x up
  let rx = y * uz - z * uy, ry = z * ux - x * uz, rz = x * uy - y * ux;
  if (roll) {
    const cr = Math.cos(roll), sr = Math.sin(roll);
    const nu = ux * cr + rx * sr, nv = uy * cr + ry * sr, nw = uz * cr + rz * sr;
    const nr = rx * cr - ux * sr, ns = ry * cr - uy * sr, nt = rz * cr - uz * sr;
    ux = nu; uy = nv; uz = nw; rx = nr; ry = ns; rz = nt;
  }
  // the basis as a rotation matrix, columns forward / up / right, read back as a
  // quaternion by whichever of the four entries the trace leaves largest
  const m00 = x, m01 = ux, m02 = rx;
  const m10 = y, m11 = uy, m12 = ry;
  const m20 = z, m21 = uz, m22 = rz;
  const tr = m00 + m11 + m22;
  if (tr > 0) {
    const s = Math.sqrt(tr + 1) * 2;
    out[3] = 0.25 * s;
    out[0] = (m21 - m12) / s;
    out[1] = (m02 - m20) / s;
    out[2] = (m10 - m01) / s;
  } else if (m00 > m11 && m00 > m22) {
    const s = Math.sqrt(1 + m00 - m11 - m22) * 2;
    out[3] = (m21 - m12) / s;
    out[0] = 0.25 * s;
    out[1] = (m01 + m10) / s;
    out[2] = (m02 + m20) / s;
  } else if (m11 > m22) {
    const s = Math.sqrt(1 + m11 - m00 - m22) * 2;
    out[3] = (m02 - m20) / s;
    out[0] = (m01 + m10) / s;
    out[1] = 0.25 * s;
    out[2] = (m12 + m21) / s;
  } else {
    const s = Math.sqrt(1 + m22 - m00 - m11) * 2;
    out[3] = (m10 - m01) / s;
    out[0] = (m02 + m20) / s;
    out[1] = (m12 + m21) / s;
    out[2] = 0.25 * s;
  }
  return out;
}

// The rotation a fraction `t` of the way from `a` to `b` along the sphere they
// share.  `t` past 1 continues the same arc at the same rate, which is how a
// round's attitude is dead-reckoned past the newest sample it was sent in: the
// two samples give the rate, the age of the newest one gives how far to carry it.
// Two attitudes are the same rotation up to sign, and the short way round is the
// half with the positive dot product.
export function quatSlerp(out, a, b, t) {
  const ax = a[0], ay = a[1], az = a[2], aw = a[3];
  let bx = b[0], by = b[1], bz = b[2], bw = b[3];
  let d = ax * bx + ay * by + az * bz + aw * bw;
  if (d < 0) { d = -d; bx = -bx; by = -by; bz = -bz; bw = -bw; }
  if (d > 0.9995) {
    // this close, the arc is a straight line in the four numbers
    const s = 1 - t;
    let ox = ax * s + bx * t, oy = ay * s + by * t;
    let oz = az * s + bz * t, ow = aw * s + bw * t;
    const l = Math.hypot(ox, oy, oz, ow) || 1;
    out[0] = ox / l; out[1] = oy / l; out[2] = oz / l; out[3] = ow / l;
    return out;
  }
  const th = Math.acos(d), st = Math.sin(th);
  const ka = Math.sin((1 - t) * th) / st, kb = Math.sin(t * th) / st;
  out[0] = ax * ka + bx * kb;
  out[1] = ay * ka + by * kb;
  out[2] = az * ka + bz * kb;
  out[3] = aw * ka + bw * kb;
  return out;
}

// The three angles `composeInto` takes, read back off a quaternion: `out.yaw`,
// `out.pitch` and `out.roll`, the same order and the same signs, so
// `composeInto(out, …, yaw, pitch, sx, sy, sz, roll)` draws exactly the rotation
// the quaternion holds.  `roll` is what is left over once the nose has turned:
// the angle between the body's own up and the level up the yaw and pitch leave.
export function quatEuler(out, q) {
  const x = q[0], y = q[1], z = q[2], w = q[3];
  const m00 = 1 - 2 * (y * y + z * z);   // forward
  const m10 = 2 * (x * y + z * w);
  const m20 = 2 * (x * z - y * w);
  const yaw = Math.atan2(m20, m00);
  const pitch = Math.asin(clamp(m10, -1, 1));
  const cy = Math.cos(yaw), sy = Math.sin(yaw);
  const cp = Math.cos(pitch), sp = Math.sin(pitch);
  const ux = -cy * sp, uy = cp, uz = -sy * sp;    // up, before the roll
  const rx = -sy, ry = 0, rz = cy;                // right, before the roll
  const bx = 2 * (x * y - z * w), by = 1 - 2 * (x * x + z * z), bz = 2 * (y * z + x * w);
  out.yaw = yaw;
  out.pitch = pitch;
  out.roll = Math.atan2(bx * rx + by * ry + bz * rz, bx * ux + by * uy + bz * uz);
  return out;
}
