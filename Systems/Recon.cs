// What a loitering munition does with its eye while it has no hull: it reports, and when
// the hull it had disappears, where that hull vanished becomes its new loiter centre.
//
// Two rules, and both are about the same fact - a round that picks its own target makes
// a flock.  Twenty rounds over a town all see the first hull that drives into their
// apertures, twenty seekers take it, and one machine absorbs the whole flight while the
// other nineteen fly through the burst (`docs/product/systems/seekers.md` §1.6).  So the
// picking moved to the side: `Systems/Targeting.cs` assigns hulls from the table, one
// round per contact per second, at most four each, nearest round first.
//
// What is left here is the recon: every hull this round's aperture holds and its own line
// of sight reaches goes into the side's picture (`Datalink.report`), so a hull a munition
// saw is a hull the side can assign - and the round that reports a hull is not
// necessarily the round sent after it.  The aperture is the round's sight head, the same
// one a crew carries, swinging its search pattern in `Flights.LoiterSearch`.
//
// A round that *has* a hull does one thing here: its two centres are written onto that
// hull, every tick.  Not because the guidance needs them - a round on its way to a hull
// flies at the hull - but because they are what is left in its hands the moment the hull
// is gone.  A salvo fired at one hull and waiting its turn must take up the ground that
// hull died on, and a centre that was last written at the muzzle is the ground it was
// standing on when the shot went off.
//
// The loiter centre follows the last thing this round knew.  A round whose hull dies -
// or walks out of everything the side can see - keeps the point it was staring at, and
// *that* is where it goes back to circling: the spot the target vanished from is the
// spot worth watching.  The memory is dropped in the same breath, because a munition with
// no hull searches; a head still staring at a walked point is a head not sweeping
// (`Flights.LoiterSearch` owns the axis the moment `stare_ok` is clear).
//
// It carries no branch on kind: the query names `drone`.

using Microsoft.Extensions.Logging;

namespace Mech.Server.Systems;

public static class Recon
{
    private static readonly ILogger log = MechLog.get("mech.munition");

    /// <summary>The rounds that search for themselves: a loitering munition, plus the two
    /// centres it circles and has circled.  `OnRecon` is that set.</summary>
    public sealed class ReconColumns : SeekerColumns
    {
        public float[] orbit = null!, orbit_act = null!;

        /// <summary>What a self-searching round owns: the seeker's columns and the two
        /// loiter centres.</summary>
        public static readonly string[] OnRecon =
            Components.Cat(OnSeeker, "orbit", "orbit_act", "drone");

        public ReconColumns(Group g) : base(g) { }

        public override string[] Names => OnRecon;

        protected override void bind(Group g)
        {
            base.bind(g);
            orbit = g.f("orbit"); orbit_act = g.f("orbit_act");
        }
    }

    /// <summary>The shared scan's output, reused: one round at a time.</summary>
    private static Cand[] _cand = new Cand[32];

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(ReconColumns.OnRecon))
        {
            var c = new ReconColumns(g);
            var s = new SightColumns(g);
            for (int i = 0; i < c.n; i++)
            {
                if (!Flights.flying(c.hit_t[i])) continue;
                if (c.target[i] >= 0) { _follow(world, c, i); continue; }
                if (c.has_mem(i)) _recentre(world, c, i);
                _report(world, c, s, i);
            }
        }
    }

    /// <summary>The hull this round is going to: both centres stand on it.  They are not
    /// moved by `Systems/Spacing.cs` while it holds a hull, so what they say when the hull
    /// dies is exactly where it died.</summary>
    private static void _follow(World world, ReconColumns c, int i)
    {
        int tid = c.target[i];
        if (!world.ecs.is_alive(tid)) return;
        var deck = Head.deck(world, tid);
        c.orbit[i * 3] = c.orbit_act[i * 3] = deck.x;
        c.orbit[i * 3 + 1] = c.orbit_act[i * 3 + 1] = 0f;
        c.orbit[i * 3 + 2] = c.orbit_act[i * 3 + 2] = deck.z;
    }

    /// <summary>The hull is gone: circle the spot it was last believed to be on, and
    /// forget it, so the head goes back to sweeping.</summary>
    private static void _recentre(World world, ReconColumns c, int i)
    {
        var mem = c.mem_at(i);
        if (log.IsEnabled(LogLevel.Debug))
            log.LogDebug("munition {pid} has no hull any more: circling the place it was"
                         + " last seen, ({x:0},{z:0})", c.ids[i], mem.x, mem.z);
        c.orbit[i * 3] = mem.x;
        c.orbit[i * 3 + 1] = 0f;
        c.orbit[i * 3 + 2] = mem.z;
        for (int k = 0; k < 3; k++) { c.mem[i * 3 + k] = 0f; c.memv[i * 3 + k] = 0f; }
        c.stare[i] = 0;
    }

    /// <summary>Every hull in the aperture, in this round's own line of sight, joins the
    /// side's picture.  A scan, not a lock: nothing here writes `target`.</summary>
    private static void _report(World world, SeekerColumns c, SightColumns s, int i)
    {
        var eye = s.eye_at(i);
        var axis = s.axis_at(i);
        int n = Scan.candidates(world, eye, axis, s.fov[i], s.reach[i], s.resolve[i],
                                c.faction[i], null, true, _cand);
        for (int k = 0; k < n; k++)
        {
            var cand = _cand[k];
            if (!Sight.clear(world, eye, cand.deck)) continue;   // cover is never a contact
            Datalink.report(world, c.faction[i], cand.id);
        }
    }
}
