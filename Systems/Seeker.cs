// A guided round's own eye: what it stares at, and what it takes when the stare goes
// stale.
//
// A guided round does not need its target to survive the flight.  The seeker carries
// two numbers (components `tgt_mem` / `tgt_vel`): the point it stares at - the deck of
// the hull it is going to dive on - and the velocity that hull had the last time it was
// seen.  While the lock holds, both are refreshed every tick off the live hull; the
// moment something cuts the sight line (a puff, a ridge, a tree, or the hull dying) the
// stare point keeps walking at that last velocity, and *guidance never notices*: the
// arc law is handed a point and a velocity, and a stale point is a point like any other.
//
// That is the whole of the difference between a missile and a rock, and it is also what
// makes re-acquisition one question: is there an enemy hull I can see inside my own
// aperture?  The aperture is the round's sight head (`Systems/Sight/`), the same one a
// crew carries: `gaze_fov` is 4 degrees for a loitering munition and 3 for a top attack,
// and the head is held on the stare point by `Flights.SeekerStare`.  The candidates come
// from the shared scan, so the round and the crew in the same tick answer "who is out
// there" off one picture.
//
// Two things are this system's own:
//
//   * **the order** - candidates are ranked by their distance to the *stare point*, not
//     by angle off the axis.  A salvo is a salvo: four rounds fired at four hulls each
//     stare at their own walked point, and ordering by angle would herd every one of
//     them onto whichever hull happens to sit closest to the line - one machine taking
//     the whole salvo while the other three drive away.  A round that never had a lock
//     has no stare point and ranks by distance to its own eye instead, which is the
//     nearest hull in the aperture;
//   * **the traffic out** - every refresh of a live hull is reported to the faction
//     datalink (`Datalink.report`).  A round's sighting is as good as a vehicle's: it
//     sees the hull itself, and what it saw joins the side's shared picture.  The
//     traffic in does not exist - a round never reads the link to find something, so its
//     acquisition is its own optics only.
//
// A fresh lock is never traded.  The acquire branch only runs when the hull in hand is
// not being refreshed, so a round 20 m from the hull it is about to hit cannot be
// seduced by a hull that drives through its aperture.
//
// This is a stage of its own rather than a call inside a guidance law: it runs before
// the laws in the same tick (`Core/World.cs`), so what a guidance law reads is a lock
// that was settled, and the log lines one per lock change are emitted once instead of
// once per law.

using Microsoft.Extensions.Logging;

namespace Mech.Server.Systems;

public sealed class SeekerColumns : Flights.RoundColumns
{
    public int[] target = null!;
    public float[] mem = null!, memv = null!;
    public byte[] stare = null!;
    public byte[] faction = null!;

    private static readonly string[] seeker_names = Components.Cat(
        Components.Cat(names, "target", "tgt_mem", "tgt_vel", "stare_ok"), "faction");

    /// <summary>Every round that looks for itself: a loitering munition and a top
    /// attack.  A rocket and a beam rider own no seeker columns and are out of this
    /// pass by construction.</summary>
    public static readonly string[] OnSeeker = seeker_names;

    public SeekerColumns(Group g) : base(g) { }

    public override string[] Names => seeker_names;

    protected override void bind(Group g)
    {
        base.bind(g);
        target = g.i("target");
        mem = g.f("tgt_mem"); memv = g.f("tgt_vel");
        stare = g.u8("stare_ok");
        faction = g.u8("faction");
    }

    public Vec3 mem_at(int i) => new(mem[i * 3], mem[i * 3 + 1], mem[i * 3 + 2]);
    public Vec3 memv_at(int i) => new(memv[i * 3], memv[i * 3 + 1], memv[i * 3 + 2]);
}

public static class Seeker
{
    // the smoke module's logger: a missile losing its lock has always been logged here,
    // and the range's smoke test reads the line straight out of the log
    private static readonly ILogger log = MechLog.get("mech.smoke");

    /// <summary>The shared scan's output, reused: one round at a time.</summary>
    private static Cand[] _cand = new Cand[32];

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(SeekerColumns.OnSeeker))
        {
            var c = new SeekerColumns(g);
            // the same group's head, bound through the head schema: one description of
            // a sight, two readers of it
            var s = new SightColumns(g);
            for (int i = 0; i < c.n; i++)
            {
                if (!Flights.flying(c.hit_t[i])) { c.stare[i] = 0; continue; }
                _row(world, c, s, i, dt);
            }
        }
    }

    private static void _row(World world, SeekerColumns c, SightColumns s, int i, float dt)
    {
        var e = world.ecs;
        // the round's own window (`Flights.Integrate` keeps `gaze_eye` on the nose)
        var eye = s.eye_at(i);
        int mine = c.faction[i];

        // ---- the lock we had, if it is still a lock -------------------------
        //
        // "Lock" means the round knows where *the hull its launcher named* is, and the
        // side's picture counts exactly as its own optics do: a round fired from behind
        // a screen at a hull a friendly vehicle is watching keeps that hull, and flies
        // at the truth instead of at a walked guess.  What the datalink may not do is
        // hand the round a *different* one - that is the acquire branch below, and it
        // asks for the round's own sight line (`docs/product/systems/seekers.md` §1.4).
        //
        // Without this, every round drops its id the moment its own line is cut and
        // then takes whichever hull it happens to see first, which is what a volley at
        // two hulls standing together looks like from the ground: every round on one of
        // them (`--check datalink: link-volley`).
        int tid = c.target[i];
        if (tid >= 0 && Scan.faction_of(world, tid) != mine && e.is_alive(tid))
        {
            var deck = Head.deck(world, tid);
            string why = Sight.why(world, eye, deck);
            if (why.Length == 0 || Datalink.known(world, mine, tid))
            {
                _hold(world, c, i, tid, deck, e.fv("vel").get3(tid));
                return;
            }
            // the seeker is blind: log it (the smoke test on the range is read
            // straight out of the server log, at DEBUG) and fall through to the memory
            if (log.IsEnabled(LogLevel.Debug))
                log.LogDebug("seeker of missile {pid} lost the lock on hull {tid}: {why} "
                             + "on the line of sight ({dist:F0} m out, {age:F1} s in the air)",
                             c.ids[i], tid, why, MathUtil.dist(eye, deck), c.age[i]);
            world.emit("seeker", ("x", eye.x), ("y", eye.y), ("z", eye.z),
                       ("faction", mine), ("tid", tid), ("proj", c.ids[i]), ("why", why),
                       ("dist", MathF.Round(MathUtil.dist(eye, deck), 1)));
        }

        // ---- no lock: stare at where the hull should be ---------------------
        c.target[i] = -1;
        var mem0 = c.mem_at(i);
        bool any = mem0.x != 0f || mem0.y != 0f || mem0.z != 0f;
        var anchor = any ? mem0 : eye;
        if (any)
        {
            // the memory keeps flying the hull, and it is what the next lock is ranked
            // against: the point on the ground this round already believes in
            var walked = mem0 + c.memv_at(i) * dt;
            _set3(c.mem, i, walked);
            anchor = walked;
        }

        // ---- and take whatever enemy it can see in the aperture -------------
        int found = _acquire(world, c, s, i, anchor, eye, mine);
        if (found < 0) { c.stare[i] = any ? (byte)1 : (byte)0; return; }
        var st = Head.deck(world, found);
        _hold(world, c, i, found, st, e.fv("vel").get3(found));
        if (log.IsEnabled(LogLevel.Debug))
            log.LogDebug("munition {pid} found hull {tid} ({dist:F0} m out, "
                         + "{age:F1} s in the air)", c.ids[i], found, MathUtil.dist(eye, st),
                         c.age[i]);
        world.emit("seeker", ("x", eye.x), ("y", eye.y), ("z", eye.z), ("faction", mine),
                   ("tid", found), ("proj", c.ids[i]), ("why", "scan"),
                   ("dist", MathF.Round(MathUtil.dist(eye, st), 1)));
    }

    /// <summary>The hull is this round's: the stare point is its deck, the velocity is
    /// the one it is really travelling at, and the sighting goes into the side's shared
    /// picture.</summary>
    private static void _hold(World world, SeekerColumns c, int i, int tid, Vec3 deck,
                              Vec3 vel)
    {
        c.target[i] = tid;
        _set3(c.mem, i, deck);
        _set3(c.memv, i, vel);
        c.stare[i] = 1;
        Datalink.report(world, c.faction[i], tid);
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

    private static void _set3(float[] a, int i, Vec3 v)
    {
        a[i * 3] = v.x; a[i * 3 + 1] = v.y; a[i * 3 + 2] = v.z;
    }
}
