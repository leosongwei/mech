// The top attack's re-acquisition: the hull it takes when the one it was fired at is
// gone.
//
// One question, asked by a round that is already in the air and no longer knows where
// its hull is: **is there an enemy hull my own optics can see, inside my aperture, near
// the point I am staring at?**  The aperture is the round's sight head
// (`Systems/Sight/`), the same one a crew carries: `gaze_fov` is 3 degrees for a top
// attack, and the head is held on the stare point by `Flights.SeekerStare`.  The
// candidates come from the shared scan, so the round and the crew in the same tick
// answer "who is out there" off one picture.
//
// Two things are this system's own:
//
//   * **the order** - candidates are ranked by their distance to the *stare point*, not
//     by angle off the axis.  A salvo is a salvo: two rounds fired at two hulls each
//     stare at their own walked point, and ordering by angle would herd both onto
//     whichever hull happens to sit closest to the line - one machine taking the whole
//     volley while the other drives away (`--check datalink: link-volley`);
//   * **the query** - it names `top_attack`, because re-acquiring *is* what that kind
//     does.  A loitering munition never picks a hull for itself: `Systems/Recon.cs`
//     reports what its aperture holds and `Systems/Targeting.cs` decides which round
//     goes after it, so twenty rounds over one town cannot all converge on the first
//     hull any of them glimpsed.
//
// A fresh lock is never traded: this pass skips every round whose `target` is still
// set, which `Systems/Seeker.cs` has just re-confirmed or cleared.

using Microsoft.Extensions.Logging;

namespace Mech.Server.Systems;

public static class Acquire
{
    private static readonly ILogger log = MechLog.get("mech.munition");

    /// <summary>The shared scan's output, reused: one round at a time.</summary>
    private static Cand[] _cand = new Cand[32];

    /// <summary>A round that looks for itself and has no hull: the top attack.</summary>
    public static readonly string[] OnAcquire =
        Components.Cat(SeekerColumns.OnSeeker, "top_attack");

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(OnAcquire))
        {
            var c = new SeekerColumns(g);
            var s = new SightColumns(g);
            for (int i = 0; i < c.n; i++)
            {
                if (!Flights.flying(c.hit_t[i]) || c.target[i] >= 0) continue;
                _row(world, c, s, i);
            }
        }
    }

    private static void _row(World world, SeekerColumns c, SightColumns s, int i)
    {
        var eye = s.eye_at(i);
        int mine = c.faction[i];
        // what it is ranked against: the walked point on the ground it already believes
        // in, or - for a round that never had a lock - its own eye, i.e. the nearest
        // hull in the aperture
        var anchor = c.has_mem(i) ? c.mem_at(i) : eye;
        int found = _acquire(world, c, s, i, anchor, eye, mine);
        if (found < 0) return;
        var st = Head.deck(world, found);
        Seeker.hold(world, c, i, found, st, world.ecs.fv("vel").get3(found), report: true);
        if (log.IsEnabled(LogLevel.Debug))
            log.LogDebug("munition {pid} found hull {tid} ({dist:F0} m out, "
                         + "{age:F1} s in the air)", c.ids[i], found, MathUtil.dist(eye, st),
                         c.age[i]);
        world.emit("seeker", ("x", eye.x), ("y", eye.y), ("z", eye.z), ("faction", mine),
                   ("tid", found), ("proj", c.ids[i]), ("why", "scan"),
                   ("dist", MathF.Round(MathUtil.dist(eye, st), 1)));
    }

    /// <summary>The enemy hull this round takes: in the aperture, in sight, and nearest
    /// to the point the seeker was staring at.  -1 when there is none, and the round
    /// keeps flying at its memory.</summary>
    private static int _acquire(World world, SeekerColumns c, SightColumns s, int i,
                                Vec3 anchor, Vec3 eye, int mine)
    {
        var axis = s.axis_at(i);
        int n = Scan.candidates(world, eye, axis, s.fov[i], s.reach[i], s.resolve[i], mine,
                                null, true, _cand);
        int best = -1;
        float best_off = float.MaxValue;
        for (int k = 0; k < n; k++)
        {
            var cand = _cand[k];
            float off = MathUtil.dist(cand.deck, anchor);
            if (off >= best_off) continue;
            if (!Sight.clear(world, eye, cand.deck)) continue;   // cover is never a target
            best_off = off;
            best = cand.id;
        }
        return best;
    }
}
