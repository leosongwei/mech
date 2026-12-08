// The residual codec: how a row of fields becomes bytes, once per connection.
//
// A row is a table of fields, each with a wire type.  Every field travels as the
// difference between its current value and the value *this connection last
// decoded*, so a frame says what changed since the frame in front of it rather
// than restating every value in the world.
//
// Nothing in this file knows what a field means.  A float is divided by a scale
// the frame carries - one scale per column, taken from that frame's own largest
// residual - and sent as a signed byte; an integer is re-sent raw when it changed
// and skipped when it did not.  Two row shapes fall out of it:
//
//   key row    id + every field raw, in table order: exactly the row the wire
//              carried before this codec existed.  An entity this connection has
//              not been told about costs a key row once, on the frame it enters.
//   delta row  id + a change mask + only the fields that changed: what the same
//              entity costs on every frame after that.
//
// The float a delta row carries is the *second* difference: how much this frame's
// motion differs from the last one's, not how far the entity moved.  A hull at a
// steady speed, a bullet in flight, a munition circling at its cruise all travel
// the same distance every frame, so "nothing changed" is one zero byte per
// component - and, because what is left is a change of velocity over one frame
// rather than a velocity, a column is no longer coarsened by its fastest row.
// Before this, one 1080 m/s bullet in the round block set a 0.57 m step for a
// 42 m/s munition in the same block, and that munition was drawn half a metre
// wrong and correcting in jumps; the same frame now carries 0.05 m of residual
// for the bullet and millimetres for the munition.
//
// The scale is per column per frame, so a column whose rows are barely changing
// speed is quantised finely and one in a hard manoeuvre is quantised coarsely,
// without either side having to know which of the two it is looking at.  The
// error is bounded by half a scale and never accumulates: the residual is
// measured against the value and the motion the client is *holding*, so each
// frame corrects the last one's rounding instead of carrying it.  That is also
// why the baseline saved below is the reconstructed pair and not the world's -
// the two sides must hold the same numbers, and they do, because both round the
// same expressions to float32 (`Math.fround` on the client).

using System.Buffers.Binary;

namespace Mech.Server;

public static class RowCodec
{
    public enum Ty : byte { F32, U8, I8, U16, U32 }

    /// <summary>One column of a row: what it is called, how it travels, how many
    /// of it there are, and - for a float - which scale column quantises it.</summary>
    public readonly record struct Field(string name, Ty ty, int n, int col);

    public static int width(Ty t) => t switch
    {
        Ty.U8 or Ty.I8 => 1,
        Ty.U16 => 2,
        _ => 4,
    };

    public static int size_of(in Field f) => width(f.ty) * f.n;

    /// <summary>Bytes a row of this table takes in its raw (key) form.</summary>
    public static int raw_bytes(Field[] fields)
    {
        int s = 0;
        foreach (var f in fields) s += size_of(f);
        return s;
    }

    public static int mask_bytes(int fields) => (fields + 7) >> 3;

    /// <summary>The values one row carries: the float components and the integer
    /// elements side by side, which is what keeps an id or an hp exact instead of
    /// rounding it through a float.</summary>
    public sealed class Row
    {
        public readonly float[] f;
        public readonly uint[] u;
        /// <summary>The rate this row is moving at over one frame: the difference
        /// the last frame's reconstruction ended on, which is what the next frame's
        /// residual is measured against (`Block.encode`).</summary>
        public readonly float[] d;
        /// <summary>Whether `d` is still unknown: a row is born with no motion, and
        /// the one sample a frame carries is not a motion until there are two.  Such
        /// a row travels whole - and is left out of the frame's scale, so a round
        /// entering the picture does not coarsen the column for everything already
        /// in it.</summary>
        public bool fresh;
        public Row(int nf, int nu)
        {
            f = new float[nf];
            u = new uint[nu];
            d = new float[nf];
            fresh = true;
        }
    }

    /// <summary>One block's worth of per-connection state: the values this pilot
    /// last decoded, and the scales the frame in front of them carried.</summary>
    public sealed class Block
    {
        public readonly Field[] fields;
        private readonly int[] fslot;      // field index -> its first float component
        private readonly int[] uslot;      // field index -> its first integer element
        public readonly int fslots, uslots, cols, masks, raw;
        /// <summary>Fills a row's value buffers from the world, for the pilot the
        /// frame is being written for: the one place a column name meets the store
        /// (`Netcode.ROUND_FIELDS`).</summary>
        public readonly Action<World, int, int, float[], uint[]> gather;

        // The values the last frame left this pilot with, keyed by entity.  An id
        // leaves this map when it leaves the frame, exactly as the client drops
        // the row it can no longer see - so "no baseline" and "no row on the
        // client" are the same statement, and a returning entity is a key row.
        private readonly Dictionary<int, Row> rows = new();
        private readonly HashSet<int> spill = new();   // rows a key row has to carry

        /// <summary>The scale this frame carries, per column: its largest residual
        /// over the 127 steps a signed byte holds.</summary>
        public readonly float[] scale;
        /// <summary>The scale the last frame carried.  One outlier is not allowed to
        /// coarsen a column for everybody, so a frame may grow a scale fourfold and
        /// whatever no longer fits travels as a key row instead.</summary>
        private readonly float[] warm;

        private readonly float[] cur_f;
        private readonly uint[] cur_u;
        private readonly HashSet<int> live = new();     // the ids this frame names
        private readonly int[] q;          // the row being written, quantised
        private readonly float[] max_res;

        public Block(Field[] fields, int cols, Action<World, int, int, float[], uint[]> gather)
        {
            this.fields = fields;
            this.cols = cols;
            this.gather = gather;
            masks = mask_bytes(fields.Length);
            fslot = new int[fields.Length];
            uslot = new int[fields.Length];
            int f = 0, u = 0;
            for (int i = 0; i < fields.Length; i++)
            {
                fslot[i] = f;
                uslot[i] = u;
                if (fields[i].ty == Ty.F32) f += fields[i].n; else u += fields[i].n;
            }
            fslots = f;
            uslots = u;
            raw = raw_bytes(fields);
            scale = new float[cols];
            warm = new float[cols];
            cur_f = new float[fslots];
            cur_u = new uint[uslots];
            q = new int[fslots];
            max_res = new float[cols];
        }

        /// <summary>Bytes the preamble takes: the key-row count and one scale per
        /// column.</summary>
        public int preamble => 2 + cols * 4;

        /// <summary>How many bytes a frame of `n` rows of this block can take at
        /// worst: the preamble, then every row as a key row.</summary>
        public int bound(int n) => preamble + n * (4 + masks + raw);

        /// <summary>This frame carries no row of this block: the client throws its
        /// own away, so the baselines go with them and a re-entering entity is a key
        /// row.  The frame writes nothing at all for an empty block, not even a
        /// preamble - the header's own count says it is empty.</summary>
        public void empty() => rows.Clear();

        /// <summary>Forget what this pilot has been told: the next frame is all key
        /// rows.  A snapshot that never reached him (a full send queue) leaves his
        /// rows one frame behind, and a delta against a frame he never saw would put
        /// every row of it in the wrong place for good.</summary>
        public void resync()
        {
            rows.Clear();
            Array.Clear(warm);
        }

        /// <summary>Where this block ends, for a reader that prices a frame instead
        /// of drawing it (`Harness/NetCheck.cs`): the preamble, then each row's own
        /// width - the mask says which fields a delta row carries.</summary>
        public int skip(ReadOnlySpan<byte> buf, int off, int n) => walk(buf, off, n, null);

        /// <summary>The same walk, also naming the rows it passes (`ids`): what
        /// `Harness/WireCheck.cs` needs to ask the world for the truth behind the
        /// very rows a frame carried.</summary>
        public int walk(ReadOnlySpan<byte> buf, int off, int n, List<int>? ids)
        {
            if (n == 0) return off;
            int keys = BinaryPrimitives.ReadUInt16LittleEndian(buf[off..]);
            int at = off + preamble;
            int firstKey = n - keys;
            for (int k = 0; k < n; k++)
            {
                ids?.Add(BinaryPrimitives.ReadInt32LittleEndian(buf[at..]));
                at += 4;                                  // the id
                if (k >= firstKey) { at += raw; continue; }
                int bits = 0;
                for (int m = 0; m < masks; m++) bits |= buf[at + m] << (8 * m);
                at += masks;
                for (int i = 0; i < fields.Length; i++)
                {
                    if ((bits & (1 << i)) == 0) continue;
                    // a float in a delta row is one signed byte per component, not
                    // `size_of`'s four: the scale is what restores the magnitude
                    at += fields[i].ty == Ty.F32 ? fields[i].n : size_of(fields[i]);
                }
            }
            return at;
        }

        /// <summary>Write this block for `ids`: the preamble, one delta row per
        /// entity this pilot already holds, then a key row for each entity he does
        /// not.  Returns the number of key rows; `off` ends behind the last row.</summary>
        public int encode(World world, int viewer, List<int> ids, byte[] buf, ref int off)
        {
            int head = off;
            // pass one: how much each column's *motion* changes in this frame, over
            // the rows that already have a baseline here.  What is sent is the
            // difference between this frame's step and the last one's, not the step
            // itself: a hull at a steady speed, a bullet in flight, a munition
            // circling at its cruise all move the same distance every frame, and a
            // frame that says "still doing what I was doing" costs one zero byte per
            // component.  It is also what keeps one fast row from coarsening the
            // column for every slow one: 72 m of travel is 0.05 m of *change*.
            Array.Clear(max_res);
            foreach (int eid in ids)
            {
                if (!rows.TryGetValue(eid, out var b) || b.fresh) continue;
                gather(world, eid, viewer, cur_f, cur_u);
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    if (f.ty != Ty.F32) continue;
                    int s = fslot[i];
                    for (int k = 0; k < f.n; k++)
                    {
                        float d = MathF.Abs((cur_f[s + k] - b.f[s + k]) - b.d[s + k]);
                        if (d > max_res[f.col]) max_res[f.col] = d;
                    }
                }
            }
            for (int c = 0; c < cols; c++)
            {
                float s = max_res[c] / 127f;
                if (warm[c] > 0f && s > warm[c] * 4f) s = warm[c] * 4f;
                scale[c] = s;
                warm[c] = s;
            }
            int at = head + 2;                     // the key count, filled in at the end
            for (int c = 0; c < cols; c++) { _wf(buf, at, scale[c]); at += 4; }

            // pass two: plan each row, then write it if it fits a delta row
            spill.Clear();
            foreach (int eid in ids)
            {
                if (!rows.TryGetValue(eid, out var b) || b.fresh) { spill.Add(eid); continue; }
                gather(world, eid, viewer, cur_f, cur_u);
                int bits = 0;
                bool fits = true;
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    bool changed;
                    if (f.ty == Ty.F32)
                    {
                        changed = _quantise(i, f, b, out bool ok);
                        if (!ok) fits = false;
                    }
                    else changed = _int_changed(i, f, b);
                    if (changed) bits |= 1 << i;   // one bit per field, across `masks` bytes
                }
                if (!fits) { spill.Add(eid); continue; }
                int mask_at = at + 4;
                at = mask_at + masks;
                for (int i = 0; i < fields.Length; i++)
                    if ((bits & (1 << i)) != 0)
                        at = _write_delta(buf, at, i, fields[i]);
                _w32(buf, mask_at - 4, (uint)eid);
                for (int m = 0; m < masks; m++) buf[mask_at + m] = (byte)(bits >> (8 * m));
                // the baseline is what the client now holds, not what the world says:
                // the row's motion takes the step the byte carried, and the value
                // moves by that motion, in that order and in float32, so both sides
                // hold the same two numbers
                for (int i = 0; i < fields.Length; i++)
                {
                    var f = fields[i];
                    int s = fslot[i], us = uslot[i];
                    if (f.ty == Ty.F32)
                    {
                        float step = scale[f.col];
                        for (int k = 0; k < f.n; k++)
                        {
                            b.d[s + k] = b.d[s + k] + q[s + k] * step;
                            b.f[s + k] = b.f[s + k] + b.d[s + k];
                        }
                    }
                    else
                    {
                        for (int k = 0; k < f.n; k++) b.u[us + k] = cur_u[us + k];
                    }
                }
            }

            // pass three: whole rows, for the entities this pilot has never been
            // told about and for the ones whose motion outgrew this frame's scale.
            // A whole row says where the entity is, so it has no motion behind it
            // any more - the next frame measures against where it stands.
            foreach (int eid in ids)
            {
                if (!spill.Contains(eid)) continue;
                gather(world, eid, viewer, cur_f, cur_u);
                _w32(buf, at, (uint)eid); at += 4;
                for (int i = 0; i < fields.Length; i++) at = _write_raw(buf, at, i, fields[i]);
                if (rows.TryGetValue(eid, out var r))
                {
                    // the motion is what this whole row says it is: where the entity
                    // stands now, less where the client held it.  Both sides subtract
                    // the same two float32 numbers, so both end up with the same rate
                    // and the next frame is a delta again
                    for (int k = 0; k < fslots; k++) r.d[k] = cur_f[k] - r.f[k];
                    Array.Copy(cur_f, r.f, fslots);
                    Array.Copy(cur_u, r.u, uslots);
                    r.fresh = false;
                }
                else r = rows[eid] = _snapshot();
            }
            _w16(buf, head, spill.Count);

            _prune(ids);
            off = at;
            return spill.Count;
        }

        // ----------------------------------------------------------------
        /// <summary>Quantise one float field's change of motion against the row's
        /// baseline.  Returns whether the row has to mention it: a component that
        /// rounds to zero is a component still moving as it was, and the client
        /// carries on with it.  `fits` is false when this frame's scale is too fine
        /// for the change, and the row travels whole.</summary>
        private bool _quantise(int i, in Field f, Row b, out bool fits)
        {
            int s = fslot[i];
            float step = scale[f.col];
            bool nonzero = false;
            fits = true;
            for (int k = 0; k < f.n; k++)
            {
                float d = (cur_f[s + k] - b.f[s + k]) - b.d[s + k];
                int v = step > 0f ? (int)MathF.Round(d / step) : 0;
                if (v > 127 || v < -127) fits = false;
                q[s + k] = v;
                if (v != 0) nonzero = true;
            }
            return nonzero;
        }

        private bool _int_changed(int i, in Field f, Row b)
        {
            int s = uslot[i];
            for (int k = 0; k < f.n; k++)
                if (cur_u[s + k] != b.u[s + k]) return true;
            return false;
        }

        private int _write_delta(byte[] buf, int at, int i, in Field f)
        {
            if (f.ty == Ty.F32)
            {
                int s = fslot[i];
                for (int k = 0; k < f.n; k++) buf[at++] = (byte)(sbyte)q[s + k];
                return at;
            }
            int us = uslot[i];
            for (int k = 0; k < f.n; k++) at = _write_one(buf, at, f.ty, cur_u[us + k]);
            return at;
        }

        private int _write_raw(byte[] buf, int at, int i, in Field f)
        {
            if (f.ty == Ty.F32)
            {
                int s = fslot[i];
                for (int k = 0; k < f.n; k++) { _wf(buf, at, cur_f[s + k]); at += 4; }
                return at;
            }
            int us = uslot[i];
            for (int k = 0; k < f.n; k++) at = _write_one(buf, at, f.ty, cur_u[us + k]);
            return at;
        }

        private static int _write_one(byte[] buf, int at, Ty t, uint v)
        {
            switch (t)
            {
                case Ty.U8 or Ty.I8: buf[at] = (byte)v; return at + 1;
                case Ty.U16: _w16(buf, at, (int)v); return at + 2;
                default: _w32(buf, at, v); return at + 4;
            }
        }

        private Row _snapshot()
        {
            var r = new Row(fslots, uslots);
            Array.Copy(cur_f, r.f, fslots);
            Array.Copy(cur_u, r.u, uslots);
            return r;
        }

        /// <summary>An id the frame did not name is a row the client threw away, and
        /// the baseline has to go with it: one side holding a row the other does not
        /// is a delta row the client cannot apply.  The count alone says nothing -
        /// one entity leaving and another arriving is the same count - so the ids are
        /// matched, into the same set every frame.</summary>
        private void _prune(List<int> ids)
        {
            live.Clear();
            foreach (int eid in ids) live.Add(eid);
            List<int>? gone = null;
            foreach (int eid in rows.Keys)
                if (!live.Contains(eid)) (gone ??= new List<int>()).Add(eid);
            if (gone is null) return;
            foreach (int eid in gone) rows.Remove(eid);
        }

        private static void _w16(byte[] b, int o, int v) =>
            BinaryPrimitives.WriteUInt16LittleEndian(b.AsSpan(o), (ushort)v);
        private static void _w32(byte[] b, int o, uint v) =>
            BinaryPrimitives.WriteUInt32LittleEndian(b.AsSpan(o), v);
        private static void _wf(byte[] b, int o, float v) =>
            BinaryPrimitives.WriteSingleLittleEndian(b.AsSpan(o), v);
    }
}
