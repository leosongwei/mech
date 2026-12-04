// Wreck and corpse cleanup.
//
// A destroyed unit leaves a hulk behind (`Systems/Mortality.cs`): infantry topple
// and vanish after `Defs.CORPSE_TIME`, vehicles and mechs keep smoking for
// `Defs.WRECK_TIME`.  Both are inert - they are not part of `world.units()`, so
// nothing can target, hit or capture with them.  All this system owns is the
// countdown and the destroy.
//
// Ported from `backend/server/systems/debris.py`.

namespace Mech.Server.Systems;

/// <summary>Every hull that leaves something behind: the seconds its hulk has left.
/// A corpse's is `Defs.CORPSE_TIME`, a wreck's `Defs.WRECK_TIME`, and the row is the
/// whole of what this pass reads.</summary>
public sealed class WreckColumns : Columns<WreckRow>
{
    public float[] t = null!;

    public static readonly string[] names = { "wreck_t" };

    public WreckColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g) { t = g.f("wreck_t"); }

    public override WreckRow row(int i) => new WreckRow(this, i);
}

/// <summary>One hulk on its way out: the seconds it has left.</summary>
public readonly struct WreckRow : IRow<WreckColumns>
{
    private readonly WreckColumns _c;
    public readonly int i;

    public WreckRow(WreckColumns c, int i) { _c = c; this.i = i; }

    public WreckColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    /// <summary>s of life left before the row is reaped.</summary>
    public ref float left => ref _c.t[i];
}

public static class Debris
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        // the countdown runs; the reap is the tick's own (`ECS.commit`), so a row that
        // reaches zero stays walkable for the rest of this pass
        foreach (var g in e.groups(WreckColumns.names))
        {
            var c = new WreckColumns(g);
            foreach (var r in c)
            {
                r.left -= dt;
                if (r.left <= 0f) e.mark_deleted(r.eid);
            }
        }
    }
}
