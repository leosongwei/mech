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
// A delta row is applied *onto* the values the client holds, and the arithmetic
// is the server's: the multiply and the add are each rounded to float32
// (`Math.fround`), so both sides hold the same number frame after frame instead of
// drifting a mantissa apart.  A field whose mask bit is clear keeps the value it
// had, which is what makes an unchanged field free.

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
// whatever `v` held.  Returns the offset of the next row.
export function readFields(dv, off, fields, scales, v, key) {
  let at = off;
  if (key) {
    for (let i = 0; i < fields.length; i++) at = _raw(dv, at, fields[i], v);
    return at;
  }
  const nb = (fields.length + 7) >> 3;
  let bits = 0;
  for (let m = 0; m < nb; m++, at++) bits |= dv.getUint8(at) << (8 * m);
  for (let i = 0; i < fields.length; i++) {
    if ((bits & (1 << i)) === 0) continue;
    const f = fields[i];
    if (f[1] !== 'f32') { at = _raw(dv, at, f, v); continue; }
    const s = scales[f[3]];
    const n = f[2] || 1;
    for (let k = 0; k < n; k++, at++) {
      // the server's own arithmetic: the multiply rounds to float32, then the add,
      // so both sides hold the same number for as long as the connection lives
      const next = Math.fround(Math.fround(dv.getInt8(at) * s) + _at(v, f[0], k, n));
      _set(v, f[0], k, n, next);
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
