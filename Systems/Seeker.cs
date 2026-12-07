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
// This pass answers one question for every guided round: **the hull I named, do I still
// know where it is?**  It keeps the lock while an enemy hull with that id is alive and
// either this round's own sight line or the side's picture reaches it (`Datalink.known`)
// - a round fired from behind a screen at a hull a friendly vehicle is watching keeps
// that hull and flies at the truth instead of at a walked guess (`--check datalink:
// link-volley`).  When it cannot, the id goes, the memory walks, and what happens next
// is the round's own kind: `Acquire` re-picks a hull for a top attack, `Recon` sends a
// loitering munition's sightings to the side and leaves the picking to `Targeting`.
//
// The traffic out is here too: every refresh of a live hull is reported to the side's
// table (`Datalink.report`).  A round's sighting is as good as a vehicle's - it sees the
// hull itself - so "the hull a round is diving on" is intelligence the whole side has.
//
// A fresh lock is never traded.  The lock branch runs first and returns, so a round 20 m
// from the hull it is about to hit cannot be seduced by a hull that drives through its
// aperture.
//
// This is a stage of its own rather than a call inside a guidance law: it runs before
// the laws in the same tick (`Core/World.cs`), so what a guidance law reads is a lock
// that was settled, and the log lines one per lock change are emitted once instead of
// once per law.

using Microsoft.Extensions.Logging;

namespace Mech.Server.Systems;

public class SeekerColumns : Flights.RoundColumns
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
    public bool has_mem(int i) => mem[i * 3] != 0f || mem[i * 3 + 1] != 0f || mem[i * 3 + 2] != 0f;
}

public static class Seeker
{
    // the smoke module's logger: a missile losing its lock has always been logged here,
    // and the range's smoke test reads the line straight out of the log
    private static readonly ILogger log = MechLog.get("mech.smoke");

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

        // ---- the hull we were given, for as long as the side knows anything --------
        //
        // Three answers, in this order.  Its own eye: the hull itself, at its place and
        // velocity as they are now.  The side's memory of it: the last place and velocity
        // anything on the side saw, which is what every round in the air is flying at the
        // moment its own line is cut - and, when it is someone else's eye that keeps it
        // fresh, is the truth.  Nothing: the round's own walked memory, below.
        //
        // A round holds the hull it was given until that hull dies.  Losing sight of a hull
        // is not a reason to release it (the side still knows where it was), and there is
        // nothing for a loitering munition to re-pick: the picking is not its own
        // (`Systems/Targeting.cs`).
        int tid = c.target[i];
        if (tid >= 0 && Scan.faction_of(world, tid) != mine && e.is_alive(tid))
        {
            var live = Head.deck(world, tid);
            string why = Sight.why(world, eye, live);
            if (why.Length == 0)
            {
                // the round sees it: the sighting is as good as a vehicle's, so it goes on
                // the side's table
                hold(world, c, i, tid, live, e.fv("vel").get3(tid), report: true);
                return;
            }
            if (Datalink.remember(world, mine, tid) is { } row)
            {
                hold(world, c, i, tid, Head.deck(row.pos, Head.height_of(world, tid)),
                     row.vel, report: false);
                return;
            }
            // Nothing on the side has seen it for `Datalink.MEMORY`, so the last picture
            // of this hull anywhere is this round's own.  The hull is *still this round's*:
            // a cut line of sight is not a reason to hand it back (`Systems/Targeting.cs`
            // does the picking, and a round that gave up here would be picked for all over
            // again on the very next tick - at 1.5 km, behind a ridge, the eye flickers in
            // and out of its aperture every tick, so the assignment, the stare point and
            // with them the demand the guidance flies turn into a square wave).
            //
            // What it flies instead is the walk below, at the last velocity the side had
            // for it - the same thing the other kinds do behind smoke, and the reason a
            // lock is a point and a velocity rather than an entity.  The log line is what
            // the range's smoke test reads.
            if (log.IsEnabled(LogLevel.Debug))
                log.LogDebug("seeker of missile {pid} lost the lock on hull {tid}: {why} "
                             + "on the line of sight ({dist:F0} m out, {age:F1} s in the air)",
                             c.ids[i], tid, why, MathUtil.dist(eye, live), c.age[i]);
            world.emit("seeker", ("x", eye.x), ("y", eye.y), ("z", eye.z),
                       ("faction", mine), ("tid", tid), ("proj", c.ids[i]), ("why", why),
                       ("dist", MathF.Round(MathUtil.dist(eye, live), 1)));
            if (!c.has_mem(i)) set3(c.mem, i, live);    // nothing was ever written: last known
            set3(c.mem, i, c.mem_at(i) + c.memv_at(i) * dt);
            c.stare[i] = 1;
            return;
        }

        // ---- no lock: stare at where the hull should be ---------------------
        c.target[i] = -1;
        bool any = c.has_mem(i);
        if (any)
        {
            // the memory keeps flying the hull, and it is what the next lock is ranked
            // against: the point on the ground this round already believes in
            set3(c.mem, i, c.mem_at(i) + c.memv_at(i) * dt);
        }
        c.stare[i] = any ? (byte)1 : (byte)0;
    }

    /// <summary>The hull is this round's: the stare point is its deck and the velocity is
    /// the one it is travelling at.  `report` is whether the point is the round's own
    /// sighting - only then does it go on the side's table, because a point the side
    /// already gave the round is not news.</summary>
    public static void hold(World world, SeekerColumns c, int i, int tid, Vec3 deck,
                            Vec3 vel, bool report)
    {
        c.target[i] = tid;
        set3(c.mem, i, deck);
        set3(c.memv, i, vel);
        c.stare[i] = 1;
        if (report) Datalink.report(world, c.faction[i], tid);
    }

    public static void set3(float[] a, int i, Vec3 v)
    {
        a[i * 3] = v.x; a[i * 3 + 1] = v.y; a[i * 3 + 2] = v.z;
    }
}
