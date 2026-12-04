// The one reader of `first_hit_record`, and the only thing that ends a round.
//
// Two decisions live here and nowhere else: what a contact does (a hull takes a
// direct hit *and* the burst, a wall takes the burst, a fused missile takes its
// splash at the gap the fuse measured) and that the round is then gone.  Every
// collision system upstream only says where the round stopped, so the order they
// run in cannot change what a round does to the world.
//
// The area half is not solved here either - it becomes a `blast`, which
// `Systems/Blasts.cs` judges a stage later (and, for a round that killed
// something, is what makes a chain reaction a tick apart by construction).

namespace Mech.Server.Systems;

public static class Impact
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(ImpactColumns.names))
        {
            var c = new ImpactColumns(g);
            foreach (var r in c)
            {
                if (r.hit_t > 1f) continue;                      // nothing this tick
                int pid = r.eid;
                var wd = Defs.WEAPONS[r.wid];
                byte kind = r.kind;
                var p = r.hit_pos;
                switch (kind)
                {
                    case Defs.HIT_UNIT:
                    {
                        int unit = r.hit_unit;
                        int mod = r.hit_mod;
                        _detonate(world, p, wd, pid, unit, mod);
                        break;
                    }
                    case Defs.HIT_FUSE:
                    {
                        // the round went off where it fused, so the burst, the flash
                        // and the credit all come out of that point.  A missile found
                        // there is settled here, at the gap the fuse measured: by the
                        // time `Blasts` judges the burst a 600 m/s round is twenty
                        // metres out of a four metre radius, so handing it to the burst
                        // would be asking the wrong question - and it is spared there,
                        // having already been paid.  A man stands where the round went
                        // off: the burst's own blast is the whole of what an airburst
                        // does to him, exactly as it does to everyone else in the
                        // pattern.
                        int tid = r.hit_unit;
                        float gap = r.gap;
                        bool human = e.has(tid, "person");
                        int spared = -1;
                        if (!human)
                        {
                            spared = tid;
                            if (e.is_alive(tid))
                            {
                                Combat.splash(world, tid, Defs.MOD_CHASSIS, wd, gap,
                                              HitAttributions.from_round(world, pid, p),
                                              $"prox {gap:F1} m");
                            }
                        }
                        _detonate(world, p, wd, pid, skip: spared);
                        break;
                    }
                    case Defs.HIT_VANISH:
                        // a bullet or a rocket that ran out of flight: gone, and it
                        // leaves nothing behind
                        break;
                    default:
                        // ground, a building, a trunk, a battery going flat, the end
                        // of a wire: the round bursts where it stopped
                        if (kind != Defs.HIT_NONE) _detonate(world, p, wd, pid);
                        break;
                }
                e.mark_deleted(pid);
            }
        }
    }

    /// <summary>A round goes off at `p`: the hull it landed on, then a burst entity.
    ///
    /// `skip` spares a unit the burst: a missile the fuse found in the pattern has
    /// already been settled at the moment it fused, and by the time the burst is
    /// judged it has flown on twenty metres.</summary>
    public static void _detonate(World world, Vec3 p, WeaponDef wd, int proj_id,
                                 int direct_unit = -1, int direct_mod = 0, int skip = -1)
    {
        var e = world.ecs;
        // the credit was frozen at the muzzle (`proj_pid` / `proj_name`), because
        // the hull that fired this round can be a wreck by the time it lands - and
        // its id can already belong to the wreck it left.  A kill it lands is still
        // the pilot's, and the kill feed still knows whose name to put on it.  The
        // same record carries the shot's own range, measured from the muzzle the
        // round froze at the shot to `p`, where it went off.
        int faction = e.uv("faction")[proj_id];
        var attrs = HitAttributions.from_round(world, proj_id, p);
        float r = wd.er;
        world.emit("boom", ("x", p.x), ("y", p.y), ("z", p.z), ("r", r),
                   ("big", r >= 5f ? 1 : 0), ("wid", wd.wid), ("proj", proj_id));
        if (direct_unit >= 0)
        {
            Combat.hit(world, direct_unit, direct_mod, wd, attrs, 0f,
                       $"{wd.key} direct");
        }
        if (r <= 0f || wd.ed <= 0f) return;
        int spared = direct_unit >= 0 ? direct_unit : skip;
        Blasts.spawn(world, p, (wd.ed, r), attrs, friendly: false, skip: spared,
                     faction: faction);
    }
}

/// <summary>The round and the one contact that ended it: the record every collision
/// system upstream wrote, and the two words that say which round it was.  This is the
/// only reader of `first_hit_*` there is.
/// </summary>
public sealed class ImpactColumns : Columns<ImpactRow>
{
    public float[] hit_t = null!, hit_pos = null!, hit_gap = null!;
    public byte[] wid = null!, hit_kind = null!, hit_mod = null!;
    public int[] hit_unit = null!;

    public static readonly string[] names =
    {
        "proj_kind", "first_hit_t", "first_hit_pos", "first_hit_kind",
        "first_hit_mod", "first_hit_unit", "first_hit_gap", "proj_wid",
    };

    public ImpactColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        hit_t = g.f("first_hit_t"); hit_pos = g.f("first_hit_pos");
        hit_gap = g.f("first_hit_gap");
        wid = g.u8("proj_wid"); hit_kind = g.u8("first_hit_kind");
        hit_mod = g.u8("first_hit_mod");
        hit_unit = g.i("first_hit_unit");
    }

    public override ImpactRow row(int i) => new ImpactRow(this, i);
}

/// <summary>One round and the single contact that ended it: the record every collision
/// system upstream wrote, and the two words that say which round it was.  This is the
/// only reader of `first_hit_*` there is.</summary>
public readonly struct ImpactRow : IRow<ImpactColumns>
{
    private readonly ImpactColumns _c;
    public readonly int i;

    public ImpactRow(ImpactColumns c, int i) { _c = c; this.i = i; }

    public ImpactColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    /// <summary>s into the tick of the contact: anything past 1 is "nothing this
    /// tick" (`FIRST_HIT_ARMED`), which is what makes an empty record cheap.</summary>
    public float hit_t => _c.hit_t[i];
    /// <summary>What the round ran into (`Defs.HIT_*`).</summary>
    public byte kind => _c.hit_kind[i];
    /// <summary>Where it stopped: the burst's own point.</summary>
    public Vec3 hit_pos => new(_c.hit_pos[i * 3], _c.hit_pos[i * 3 + 1], _c.hit_pos[i * 3 + 2]);
    /// <summary>The hull it hit or fused on, or -1.</summary>
    public int hit_unit => _c.hit_unit[i];
    /// <summary>The module of that hull, or 0.</summary>
    public byte hit_mod => _c.hit_mod[i];
    /// <summary>m between the fuse and the hull it found (a proximity burst).</summary>
    public float gap => _c.hit_gap[i];
    /// <summary>What the round flies as (`Defs.WEAPONS` key).</summary>
    public byte wid => _c.wid[i];
}
