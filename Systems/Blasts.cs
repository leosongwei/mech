// Area damage, and the lifetime of the flash that does it.
//
// An explosion is an entity.  Whoever wants one - a round landing, a proximity
// fuse, a wreck of either hull - only creates it (`spawn`); the single
// implementation of "everything inside `er` takes blast" reads it here.
//
// That buys four things the old in-line loop could not:
//
//   * one place that solves area damage, so a mine or a fuel dump is a `spawn`
//     call;
//   * a chain reaction is a tick apart *by construction*.  A hull that dies this
//     tick leaves a burst that goes off on the next one, so it cannot damage the
//     hulk that hull has already become - no "solve every distance first, then
//     apply" discipline needed;
//   * the credit is frozen at creation (`blast_pid`), so a burst whose shooter has
//     since died still pays out to the pilot who fired it;
//   * `blast_t` is a fuse.  A one-tick burst is `0`; anything longer is a burning
//     area that goes on taking pieces off whatever stands in it.
//
// Costs nothing when nothing is exploding, and nothing else owns these buffers.
//
// Ported from `backend/server/systems/blasts.py`.

namespace Mech.Server.Systems;

public static class Blasts
{
    /// <summary>Create a burst at `pos`.  `power` is `(ed, er)`; `skip` is spared.
    ///
    /// `friendly` false means "enemies only" (a weapon burst), true means "no
    /// sides" (a wreck going up).  `life` is how many seconds it keeps burning - 0
    /// is a single tick, which is every explosion in the game today.  `faction` is
    /// the side the pattern spares, which is not always the side that names it: it
    /// is 255 for a burst nobody owns.
    ///
    /// `attrs` (who the kill feed names, with what and from how far) is frozen
    /// here for the same reason the credit is (`blast_pid`) - the burst is judged
    /// a stage after the round that made it was destroyed, so its distance can
    /// only be carried, never re-measured (`Combat.HitAttributions`).</summary>
    public static int spawn(World world, Vec3 pos, (float ed, float er) power,
                            in HitAttributions attrs, bool friendly = false, int skip = -1,
                            int faction = -1, float life = 0f)
    {
        float ed = power.ed;
        if (ed <= 0f) return -1;
        var e = world.ecs;
        // the record is read here, not in the init: `in` parameters cannot be
        // captured, and a burst is built out of values frozen at this call anyway
        var who = attrs;
        byte fac = (byte)(faction < 0 ? 255 : faction);
        float er = power.er;
        byte friendly_b = (byte)(friendly ? 1 : 0);
        ushort name = who.by is null ? (ushort)0 : (ushort)Math.Max(0, who.by.Value.name_id);
        byte etype = who.by is null ? (byte)0 : (byte)Math.Max(0, who.by.Value.etype);
        byte wid = (byte)Math.Max(0, who.wid);
        return e.create(Components.BLAST_COMPS, bid =>
        {
            e.fv("pos").set3(bid, pos);
            // 255 is "no side" and it is deliberately not 0: a burst with no owner
            // spares nobody, and faction 0 is a faction
            e.uv("faction")[bid] = fac;
            var pw = e.fv("blast_power");
            pw.set(bid, 0, ed);
            pw.set(bid, 1, er);
            e.fv("blast_t")[bid] = life;
            e.uv("blast_friendly")[bid] = friendly_b;
            e.iv("blast_skip")[bid] = skip;
            e.iv("blast_pid")[bid] = who.pid;
            if (who.by is not null)
            {
                e.uv16("blast_name")[bid] = name;
                e.uv("blast_etype")[bid] = etype;
            }
            e.uv("blast_wid")[bid] = wid;
            e.fv("blast_dist")[bid] = who.range;
        });
    }

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        // one column object per archetype, gathered before anything burns: the table
        // of hit spheres is a stage snapshot and is only built when there is a burst
        // to solve against it
        var cols = new List<BlastColumns>();
        foreach (var g in e.groups(BlastColumns.names))
        {
            if (g.n == 0) continue;
            cols.Add(new BlastColumns(g));
        }
        if (cols.Count == 0) return;
        var sph = world.sphere_table(dt);
        foreach (var c in cols)
        {
            foreach (var r in c)
            {
                _burst(world, r, sph);
                r.fuse -= dt;
                if (r.fuse <= 0f) e.mark_deleted(r.eid);
            }
        }
    }

    /// <summary>One burst against the whole battlefield: one reading per hull.</summary>
    private static void _burst(World world, BlastRow r, SphereTable sph)
    {
        var e = world.ecs;
        float ed = r.ed, er = r.er;
        if (ed <= 0f) return;
        if (sph.n == 0) return;
        var p = r.pos;
        // who is named on it, with what and from how far: frozen at creation.  An
        // unnamed, unowned burst (a wreck going up) names nobody - it is not a kill
        // anyone made
        var attrs = HitAttributions.from_blast(world, r.eid);
        // the burst as a weapon: area damage only, so `ad` is 0 and nothing here
        // can punch a plate
        var wd = new WeaponDef { ed = ed, er = er, ad = 0f, wid = attrs.wid };
        int skip = r.skip;
        int fac = r.faction;
        bool friendly = r.friendly;

        // which spheres are inside the pattern
        int m = 0;
        var h_id = new int[sph.n];      // the unit the sphere belongs to
        var h_row = new int[sph.n];     // the sphere's row in the table
        var h_d = new float[sph.n];     // its distance from the centre
        for (int s = 0; s < sph.n; s++)
        {
            float dx = sph.centres[s * 3] - p.x;
            float dy = sph.centres[s * 3 + 1] - p.y;
            float dz = sph.centres[s * 3 + 2] - p.z;
            float d = MathF.Sqrt(dx * dx + dy * dy + dz * dz) - sph.radii[s];
            if (!(d <= er)) continue;
            if (skip >= 0 && sph.ids[s] == skip) continue;
            if (!friendly && sph.factions[s] == fac) continue;
            h_id[m] = sph.ids[s];
            h_row[m] = s;
            h_d[m] = d;
            m += 1;
        }
        if (m == 0) return;

        // one splash per unit, off its closest sphere - the same rule (and the same
        // order) the impact burst always used: by unit id, then by distance, then
        // by the sphere's place in the table
        var order = new int[m];
        for (int k = 0; k < m; k++) order[k] = k;
        Array.Sort(order, (x, y) =>
        {
            int c = h_id[x].CompareTo(h_id[y]);
            if (c != 0) return c;
            c = h_d[x].CompareTo(h_d[y]);
            return c != 0 ? c : x.CompareTo(y);
        });

        // the table was built earlier in this tick, and a hull it holds may have
        // been judged dead by a round landing since: `is_marked` is exactly that set
        // (the row is still there - `commit` reaps it at the end of the tick), and a
        // burst must not splash a hull that is already gone.
        int last = -1;
        for (int k = 0; k < m; k++)
        {
            int h = order[k];
            int uid = h_id[h];
            if (uid == last) continue;               // already settled this hull
            last = uid;
            if (e.is_marked(uid)) continue;
            float d = MathF.Max(h_d[h], 0f);
            Combat.splash(world, uid, sph.modules[h_row[h]], wd, d, attrs,
                          $"blast {d:F1} m");
        }
    }
}

/// <summary>The burst rows: what it is worth, how far it reaches, whose side it spares
/// and how long it keeps burning.  Only `spawn` writes them; this pass reads them once
/// per burst and counts the fuse down.
/// </summary>
public sealed class BlastColumns : Columns<BlastRow>
{
    public float[] pos = null!, power = null!, t = null!;
    public byte[] faction = null!, friendly = null!;
    public int[] skip = null!;

    public static readonly string[] names =
    {
        "blast", "pos", "blast_power", "blast_t", "faction", "blast_friendly",
        "blast_skip",
    };

    public BlastColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        pos = g.f("pos"); power = g.f("blast_power"); t = g.f("blast_t");
        faction = g.u8("faction"); friendly = g.u8("blast_friendly");
        skip = g.i("blast_skip");
    }

    public override BlastRow row(int i) => new BlastRow(this, i);
}

/// <summary>One burst: where it went off, what it is worth, whose side it spares and
/// how long it keeps burning.  Every accessor is the buffer element itself.</summary>
public readonly struct BlastRow : IRow<BlastColumns>
{
    private readonly BlastColumns _c;
    public readonly int i;

    public BlastRow(BlastColumns c, int i) { _c = c; this.i = i; }

    public BlastColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public Vec3 pos => new(_c.pos[i * 3], _c.pos[i * 3 + 1], _c.pos[i * 3 + 2]);

    /// <summary>Area damage at the centre, and the radius it reaches.</summary>
    public float ed => _c.power[i * 2];
    public float er => _c.power[i * 2 + 1];

    /// <summary>s left of its life: 0 is a burst that burns for one tick.</summary>
    public ref float fuse => ref _c.t[i];

    /// <summary>The side the pattern spares; 255 is a burst nobody owns.</summary>
    public byte faction => _c.faction[i];
    public bool friendly => _c.friendly[i] != 0;
    /// <summary>The one hull the pattern spares, or -1.</summary>
    public int skip => _c.skip[i];
}
