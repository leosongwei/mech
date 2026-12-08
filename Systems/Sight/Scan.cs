// What is in an aperture: one geometry, four questions per candidate, answered the
// same way for a machine's crew and for a guided round.
//
// A head that wants to find something hands its eye, its axis, its cone and its
// recognition range (`Systems/Sight/Columns.cs`) and gets back the hulls that pass:
//
//   * **hostile** - the candidate fights for somebody else (`combat` by faction);
//   * **in the cone** - the angle from the axis is inside `gaze_fov`.  A machine's
//     window is 40 deg either side, a loitering round's 4, the top attack's 3: one
//     law, three numbers, and the difference between "sweeping a lane" and "staring
//     down a nose" is the aperture and nothing else;
//   * **recognisable** - inside `min(gaze_reach, resolve(etype))`: a crew picks a hull
//     out at its type's `sight`, a round only when the hull fills `gaze_resolve` of
//     its own view (`Defs.resolve_range`);
//   * **allowed** - a hull may carry a whitelist of types it will fight at all
//     (`UnitDef.targets`), and a seeker will only ever take something `lockable`.
//
// The line of sight is *not* asked here.  A cast is the expensive half, and which
// candidates deserve one is the ranking's business: a crew casts at the six most
// threatening (`AI.Sense`), a round at the first one nearest its stare point and
// stops (`Systems/Seeker.cs`).
//
// The candidate tables (`fac` / `etype` / `lockable`, by entity id) are rebuilt once
// per tick and shared, so the crew and the round in the same tick answer "who is out
// there" off the same picture.

namespace Mech.Server.Systems;

/// <summary>A hull in an aperture, as the grid handed it over: its id, its base
/// point, and how far its centre is from the eye.  Height travels with it so a
/// consumer can derive the deck it would dive on (`Head.deck`).</summary>
public readonly struct Cand
{
    public readonly int id;
    public readonly Vec3 pos;
    public readonly float height;
    public readonly float dist;
    public readonly byte etype;

    public Cand(int id, Vec3 pos, float height, float dist, byte etype)
    {
        this.id = id; this.pos = pos; this.height = height; this.dist = dist;
        this.etype = etype;
    }

    /// <summary>The point the range and the cone were measured against: the hull's
    /// deck.</summary>
    public Vec3 deck => Head.deck(pos, height);

    /// <summary>...and the geometric centre, which is what a crew's threat ranking and
    /// its casts are aimed at.</summary>
    public Vec3 centre => new(pos.x, pos.y + height * Head.CENTRE_FRAC, pos.z);
}

public static class Scan
{
    // reused grid buffers: one head's box at a time, no allocation after they grow
    private static int[] _ids = Array.Empty<int>();
    private static float[] _pts = Array.Empty<float>();

    // the last answered (fov, area -> furthest hull) pair; one head's aperture at a
    // time, and the answer is a property of the aperture rather than of the world
    private static float _resolve_max = -1f;
    private static float _resolve_fov;
    private static float _resolve_area;

    /// <summary>The furthest any hull can be made out at through this aperture: the
    /// radius the candidate box actually needs.
    ///
    /// The box used to be drawn at the head's `reach`, and for a loitering round that
    /// is 3 km - a 49 by 49 cell square of the 128 m grid, most of a sector of the
    /// battlefield - while the area test then threw away everything past 436 m (an
    /// APC) or 517 m (a mech).  The pull was paid for the whole square and the answer
    /// came from a corner of it.  At a few dozen rounds that is a rounding error; at
    /// four hundred in one sky it is the largest single cost of the tick.
    ///
    /// `area <= 0` is a head that does not recognise by area at all (a crew, a top
    /// attack), and those keep the plain reach: their own `sight` is the only range
    /// there is.</summary>
    private static float resolve_max(float fov, float area)
    {
        if (area <= 0f) return float.MaxValue;
        if (_resolve_max >= 0f && fov == _resolve_fov && area == _resolve_area)
            return _resolve_max;
        float m = 0f;
        foreach (var unit in Defs.UNIT_DEFS)
        {
            float r = Defs.resolve_range(unit.Key, fov, area);
            if (r > m) m = r;
        }
        _resolve_max = m;
        _resolve_fov = fov;
        _resolve_area = area;
        return m;
    }

    /// <summary>The hostile hulls this aperture can make out, written into `into`, and
    /// how many there are.  The five numbers are the head's own (`gaze_eye`, `gaze`,
    /// `gaze_fov`, `gaze_reach`, `gaze_resolve` and its faction); `want` is the type
    /// whitelist a ground-fighting crew carries (null = anything) and `lockable` is the
    /// one an IR seeker can lock at all.</summary>
    public static int candidates(World world, Vec3 eye, Vec3 axis, float fov, float reach,
                                 float resolve, int mine, int[]? want, bool lockable,
                                 Cand[] into)
    {
        read_tables(world);
        var grid = world.grid;
        float cos_fov = MathF.Cos(fov);
        var (ci, cj) = grid.cell_of(eye.x, eye.z);
        // the box is the aperture's own range, not the head's reach: what is past it
        // could not have been recognised anyway (see `resolve_max`)
        float box_reach = MathF.Min(reach, resolve_max(fov, resolve));
        int n = grid.box_into(ci, cj, (int)(box_reach * grid.inv) + 1, ref _ids, ref _pts);
        int found = 0;
        for (int k = 0; k < n && found < into.Length; k++)
        {
            int id = _ids[k];
            sbyte fac = world.scan_fac[id];
            if (fac < 0 || fac == mine) continue;
            if (lockable && world.scan_lock[id] == 0) continue;
            int type = world.scan_etype[id];
            if (want != null && Array.IndexOf(want, type) < 0) continue;
            float height = Defs.UNIT_DEFS.TryGetValue(type, out var d) ? d.height : 6f;
            var base_pos = new Vec3(_pts[k * 3], _pts[k * 3 + 1], _pts[k * 3 + 2]);
            // the point an eye is aimed at is the deck, for every eye: a seeker dives
            // on it and a crew's sight is laid on it (`Head.deck`).  Measuring the
            // window and the reach against the same point is what makes one scan serve
            // both, and the deck is where the hull's mass is
            var target_at = Head.deck(base_pos, height);
            var to = new Vec3(target_at.x - eye.x, target_at.y - eye.y, target_at.z - eye.z);
            float dist = to.len;
            if (!(dist > 1e-3f) || dist > reach) continue;
            if (resolve > 0f && dist > Defs.resolve_range(type, fov, resolve)) continue;
            if (to.dot(axis) / dist < cos_fov) continue;
            into[found++] = new Cand(id, base_pos, height, dist, (byte)type);
        }
        return found;
    }

    /// <summary>Which side a hull fights for, or -1 for an id that is not a hull that
    /// may be fought at all (a wreck, a corpse, a puff, a round).  The same answer the
    /// candidate filter uses, so "is this still a hull I may work" and "may I find it"
    /// are one table.</summary>
    public static int faction_of(World world, int tid)
    {
        read_tables(world);
        return tid >= 0 && tid < world.scan_fac.Length ? world.scan_fac[tid] : -1;
    }

    private static void read_tables(World world)
    {
        // the picture is the world's, so two worlds in one process cannot answer for
        // each other, and it is rebuilt once per tick (`World.scan_tick`)
        if (world.scan_tick == world.tick) return;
        world.scan_tick = world.tick;
        var e = world.ecs;
        int n = e.alive.Length;
        if (world.scan_fac.Length < n)
        {
            world.scan_fac = new sbyte[n];
            world.scan_etype = new byte[n];
            world.scan_lock = new byte[n];
        }
        var fac_t = world.scan_fac;
        var etype_t = world.scan_etype;
        Array.Fill(fac_t, (sbyte)-1);
        Array.Clear(world.scan_lock);
        foreach (var g in e.groups(CombatScanColumns.names))
        {
            var c = new CombatScanColumns(g);
            foreach (var r in c)
            {
                fac_t[r.eid] = (sbyte)r.faction;
                etype_t[r.eid] = r.etype;
            }
        }
        foreach (var g in e.groups(LockableColumns.names))
        {
            var c = new LockableColumns(g);
            foreach (var r in c) world.scan_lock[r.eid] = 1;
        }
    }
}

/// <summary>The two words the candidate filter reads off a hull: which side it fights
/// for and what it is (its type gives the deck's height and the recognition range).
/// A `combat` hull is one that may be fought at all - a wreck, a corpse and a puff are
/// out of the table by construction.</summary>
public sealed class CombatScanColumns : Columns<CombatScanRow>
{
    public byte[] faction = null!, etype = null!;

    public static readonly string[] names = { "combat", "faction", "etype" };

    public CombatScanColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        faction = g.u8("faction"); etype = g.u8("etype");
    }

    public override CombatScanRow row(int i) => new CombatScanRow(this, i);
}

/// <summary>One hull a scan may find: its side and its type.  Nothing else about it is
/// in the table - a candidate's geometry comes from the grid, when the aperture asks.
/// </summary>
public readonly struct CombatScanRow : IRow<CombatScanColumns>
{
    private readonly CombatScanColumns _c;
    public readonly int i;

    public CombatScanRow(CombatScanColumns c, int i) { _c = c; this.i = i; }

    public CombatScanColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public byte faction => _c.faction[i];
    public byte etype => _c.etype[i];
}

/// <summary>Every hull a seeker may lock: one component, so the schema is the query.
/// `Scan.candidates` reads the same table for the same reason - a round that can lock
/// it can find it.</summary>
public sealed class LockableColumns : Columns<LockableRow>
{
    public static readonly string[] names = { "lockable" };

    public LockableColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g) { }

    public override LockableRow row(int i) => new LockableRow(this, i);
}

/// <summary>One hull a seeker may take: the tag is the whole of it, so the row is an
/// id and nothing more.</summary>
public readonly struct LockableRow : IRow<LockableColumns>
{
    private readonly LockableColumns _c;
    public readonly int i;

    public LockableRow(LockableColumns c, int i) { _c = c; this.i = i; }

    public LockableColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];
}
