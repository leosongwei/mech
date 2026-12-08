// The client half of `Net/RowCodec.cs`: a row is read as a residual against the
// values this client is already holding, quantised by the scale the frame carries
// for that column.  Nothing here knows what a field means.
//
// Two row shapes, and which one a row is comes from the block's preamble (the
// last `keys` rows of a block are key rows):
//
//   key row    id + every field raw, in table order - the layout a round had
//              before the codec, and what an entity costs the frame it enters on
//   delta row  id + change mask + only the fields that changed, each float a
//              signed byte of its column's scale
//
// The float a delta row carries is the *second* difference - how much this frame's
// motion differs from the last one's - so a row that keeps doing what it was doing
// costs one zero byte per component.  Each row therefore holds two numbers per
// float component: the value, and the motion it is moving by over one frame.  Both
// are applied *onto* what the client holds, and the arithmetic is the server's: every
// multiply and every add is rounded to float32 (`Math.fround`), so both sides hold
// the same pair frame after frame instead of drifting a mantissa apart.  A field
// whose mask bit is clear keeps both, which is what makes an unchanged field free.

const SIZE = { u8: 1, i8: 1, u16: 2, u32: 4, f32: 4 };

// A round's fields, in wire order, as `Net/Netcode.cs` declares them.  The fourth
// element of a float entry is the scale column it is measured with; an integer is
// re-sent raw, and only when it changed.
export const ROUND = [
  ['kind', 'u8', 1],
  ['wid', 'u8', 1],
  ['faction', 'u8', 1],
  ['flags', 'u8', 1],
  ['pos', 'f32', 3, 0],
  ['vel', 'f32', 3, 1],
  ['bank', 'i8', 1],
];

export const ROUND_COLS = 2;

// The holder's shape is the table's (`rows.newValues`): one number per single
// field - integer or float - and an array per repeated one.

// Read one row's fields into `v` (the id has already been read), over or onto
// whatever `v` held, and keep the motion it is moving by in `rate` - the pair is
// the baseline the next frame is measured against, so losing either half puts the
// row in the wrong place for good.  `known` is whether this row was already on the
// client: a whole row carries where the entity stands, and a row that had a value
// here also carries its motion, as the difference of the two - the same subtraction
// the server made (`Net/RowCodec.cs`).  Returns the offset of the next row.
export function readFields(dv, off, fields, scales, v, rate, key, known) {
  let at = off;
  if (key) {
    for (let i = 0; i < fields.length; i++) {
      const f = fields[i];
      if (f[1] !== 'f32') { at = _raw(dv, at, f, v); continue; }
      const n = f[2] || 1;
      for (let k = 0; k < n; k++, at += 4) {
        const cur = dv.getFloat32(at, true);
        const was = known ? _at(v, f[0], k, n) : cur;
        _set(rate, f[0], k, n, Math.fround(cur - was));
        _set(v, f[0], k, n, cur);
      }
    }
    return at;
  }
  const nb = (fields.length + 7) >> 3;
  let bits = 0;
  for (let m = 0; m < nb; m++, at++) bits |= dv.getUint8(at) << (8 * m);
  for (let i = 0; i < fields.length; i++) {
    const f = fields[i];
    const named = (bits & (1 << i)) !== 0;
    if (f[1] !== 'f32') { if (named) at = _raw(dv, at, f, v); continue; }
    const s = scales[f[3]];
    const n = f[2] || 1;
    if (named) {
      for (let k = 0; k < n; k++, at++) {
        // the server's own arithmetic, in its order: the step rounds to float32, the
        // motion takes it, and the value takes the motion - so both sides hold the
        // same pair for as long as the connection lives
        const move = Math.fround(_at(rate, f[0], k, n) + Math.fround(dv.getInt8(at) * s));
        _set(rate, f[0], k, n, move);
      }
    }
    // ...and the value moves by its motion either way: a field this row did not
    // mention is still travelling at the rate the last row that named it left it at
    for (let k = 0; k < n; k++) {
      _set(v, f[0], k, n, Math.fround(_at(v, f[0], k, n) + _at(rate, f[0], k, n)));
    }
  }
  return at;
}

// One field element, however many of it the table declares: a single float or
// integer is one number, a repeated one is an element of its array.  A Float32Array
// rounds on store, so a vector's element lands on the same float32 a scalar does.
function _at(v, name, k, n) {
  return n === 1 ? v[name] : v[name][k];
}

function _set(v, name, k, n, x) {
  if (n === 1) v[name] = x; else v[name][k] = x;
}

function _raw(dv, at, f, v) {
  const n = f[2] || 1;
  const t = f[1];
  for (let k = 0; k < n; k++) {
    let x;
    if (t === 'f32') { x = dv.getFloat32(at, true); at += 4; }
    else if (t === 'u8') { x = dv.getUint8(at); at += 1; }
    else if (t === 'i8') { x = dv.getInt8(at); at += 1; }
    else if (t === 'u16') { x = dv.getUint16(at, true); at += 2; }
    else { x = dv.getUint32(at, true); at += 4; }
    _set(v, f[0], k, n, x);
  }
  return at;
}
