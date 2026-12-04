// The laser designator: what a beam rider actually flies.
//
// A SACLOS round is not steered by a seeker of its own - it has a head that looks
// at the laser its launcher is shining and turns to stay in it, which is why the
// guidance lives here and not on the round.  This system is the launcher's
// fire-control computer: it holds up to `Defs.BEAM_CHANNELS` channels, keeps a
// *track* on each of them, and publishes this tick's beam direction out of the
// sight head.  `Systems/Flights/Saclos.cs` reads the channel its round is encoded
// on and steers for a point along that line.
//
// Three things make the beam more than the sight line it used to be:
//
//   * a channel is laid on a **target**, so the computer aims it where that hull
//     is going - it leads the shot, the pilot does not;
//   * the beam is limited to a **40 deg cone** about the sight line
//     (`Defs.BEAM_CONE`, fixed whatever the optics are doing), so a hull that
//     leaves that cone is the one thing the lock cannot follow - the picture is
//     wider than the cone at 1x and narrower at 20x, and the cone does not care;
//   * when the sight is cut - a stand of trees, a house, a screen of smoke - the
//     channel keeps flying on what it measured: the point walks at the target's
//     last velocity and pull for `Defs.BEAM_MEMORY` seconds and the round keeps
//     arriving.  That is the difference between a beam that dies with the line of
//     sight and one that was aimed a second ahead;
//   * past the memory the beam goes dark but the **lock is not given up**: the hull
//     is still the machine's, so a hull that reappears inside the cone takes its
//     line back and the round is corrected again.
//
// What this system does *not* own: acquiring a lock (`Systems/Locking.cs`), and
// whether the round can still see the laser (asked from the round's end, in
// `Flights.Guidance.Saclos` - a ridge between the launcher and the missile cuts the beam as
// surely as one behind the target).

namespace Mech.Server.Systems;

public static class Beams
{
    // ---- the channel table -------------------------------------------------

    /// <summary>Lay a channel on `tid`, or answer the one already pointed at it.
    /// A fifth target displaces the oldest channel: the beam counts to four, and
    /// a bear picks up one cob and drops another.</summary>
    public static int lay(World world, int eid, int tid)
    {
        var e = world.ecs;
        // a channel is laid on a hull, and only on a hull: the id a wreck left
        // behind can be a blast for a tick, and a blast has no velocity to track
        if (tid < 0 || !e.has(eid, "beam_tgt")) return -1;
        if (!e.is_alive(tid) || !e.has(tid, "etype")) return -1;
        var tgt = e.iv("beam_tgt");
        int free = -1, oldest = -1;
        float oldest_age = -1f;
        for (int ch = 0; ch < Defs.BEAM_CHANNELS; ch++)
        {
            int have = tgt.get(eid, ch);
            if (have == tid) return ch;
            if (have < 0) { if (free < 0) free = ch; }
            else if (e.fv("beam_age").get(eid, ch) > oldest_age)
            {
                oldest_age = e.fv("beam_age").get(eid, ch);
                oldest = ch;
            }
        }
        int pick = free >= 0 ? free : oldest;
        if (pick < 0) return -1;
        tgt.set(eid, pick, tid);
        e.fv("beam_age").set(eid, pick, 0f);
        // a fresh channel has no beam until this tick's pass has tracked it
        e.uv("beam_ok").set(eid, pick, 0);
        // a channel laid afresh starts its memory off the hull's own body, so a
        // round fired on the same tick as the lock has a line to ride
        _seed_memory(world, eid, pick, tid);
        return pick;
    }

    /// <summary>A fresh channel has no measurement behind it: its memory is the hull
    /// itself, at the height of its body, walking at its own velocity.  `lay` is a
    /// single-entity entry point (a trigger pull, a harness scene), so this is the one
    /// place a channel is written by entity id.</summary>
    private static void _seed_memory(World world, int eid, int ch, int tid)
    {
        var e = world.ecs;
        int b3 = ch * 3, b2 = ch * 2;
        var pos = e.fv("pos").get3(tid);
        float h = Defs.UNIT_DEFS[e.uv("etype")[tid]].height * 0.5f;
        var vel = e.fv("vel").get3(tid);
        var mem = e.fv("beam_mem");
        mem.set(eid, b3, pos.x);
        mem.set(eid, b3 + 1, pos.y + h);
        mem.set(eid, b3 + 2, pos.z);
        var bvel = e.fv("beam_vel");
        bvel.set(eid, b3, vel.x);
        bvel.set(eid, b3 + 1, vel.y);
        bvel.set(eid, b3 + 2, vel.z);
        var pv = e.fv("beam_pv");
        pv.set(eid, b2, vel.x);
        pv.set(eid, b2 + 1, vel.z);
        e.fv("beam_seen").set(eid, ch, 0f);
    }

    /// <summary>Give one channel up.</summary>
    public static void free(World world, int eid, int ch)
    {
        var e = world.ecs;
        if (!e.has(eid, "beam_tgt") || ch < 0 || ch >= Defs.BEAM_CHANNELS) return;
        e.iv("beam_tgt").set(eid, ch, -1);
        e.fv("beam_seen").set(eid, ch, 0f);
        e.fv("beam_age").set(eid, ch, 0f);
        e.uv("beam_ok").set(eid, ch, 0);
        e.uv("beam_lit").set(eid, ch, 0);
    }

    /// <summary>Give every channel up - the hull carries no launcher that could use
    /// one any more.</summary>
    public static void free_all(World world, int eid)
    {
        for (int ch = 0; ch < Defs.BEAM_CHANNELS; ch++) free(world, eid, ch);
    }

    // ---- the tick ----------------------------------------------------------

    /// <summary>Walk every channel of every designator and publish this tick's
    /// beams.  It runs after the drivers, because a channel is tracked on the
    /// target's position at the end of the tick - the one its own movement system
    /// has already written - and before the flights, which read what it leaves.</summary>
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        // the bodies a beam can be stopped by, asked once: a laser is a line and a hull
        // is a sphere, so whatever crosses one of these first is where the light ended
        var hulls = e.query("lockable");
        foreach (var g in e.groups(LauncherColumns.names))
        {
            var c = new LauncherColumns(g);
            foreach (var r in c)
            {
                // most designators hold nothing most of the time: one pass over the
                // four ids is the whole cost of a hull that is not steering a round
                if (!r.steering) continue;
                int mine = r.faction;
                // the sight head is the laser's aperture, and the window it can be
                // pointed in is the pilot's own picture
                var (eye, sy, sp) = Weapons.aim_of(world, r.eid);
                var sight = MathUtil.dir_from(sy, sp);
                float cone = Defs.BEAM_CONE;
                for (int ch = 0; ch < Defs.BEAM_CHANNELS; ch++)
                {
                    int tid = r.target(ch);
                    if (tid < 0) continue;
                    ref float laid = ref r.laid(ch);
                    laid += dt;
                    if (!e.is_alive(tid) || e.uv("faction")[tid] == mine || !e.has(tid, "lockable"))
                    {
                        free(world, r.eid, ch);
                        continue;
                    }
                    var body = e.fv("pos").get3(tid);
                    float h = Defs.UNIT_DEFS[e.uv("etype")[tid]].height * 0.5f;
                    var at = new Vec3(body.x, body.y + h, body.z);
                    bool known = _in_window(eye, sight, cone, at)
                                 && Visibility.source(world, r.eid, tid, at) != VisibilitySource.None;
                    bool physical = _in_window(eye, sight, cone, at)
                                    && Sight.clear(world, eye, at, Sight.LOS_STEP);
                    if (known)
                    {
                        r.sample(world, ch, tid, dt);
                    }
                    else
                    {
                        // the sight is cut: the channel walks on at the velocity and
                        // pull it was measured making.  Past `BEAM_MEMORY` the walk
                        // stops - a guess that old is not worth flying - but the
                        // *lock* stays: the hull is this machine's, and a hull that
                        // comes back into the cone gets its line back the tick it is
                        // seen again
                        ref float blind = ref r.blind(ch);
                        blind += dt;
                        if (blind <= Defs.BEAM_MEMORY) r.walk(ch, dt);
                    }
                    var point = r.point(ch);
                    // a target that has walked out of the picture takes its line with
                    // it: the sight head cannot point where the glass does not see
                    if (!_in_window(eye, sight, cone, point))
                    {
                        free(world, r.eid, ch);
                        continue;
                    }
                    // the channel is lit while the computer has something to point at:
                    // the hull itself, or a guess worth flying.  Dark after that, and
                    // still *held* - which is the difference between a lock that
                    // outlasts a screen and one that dies with it
                    r.set_ok(ch, r.blind(ch) <= Defs.BEAM_MEMORY);
                    // the one byte the target's warning receiver reads: *is* this
                    // channel's laser on that hull this tick.  The line is the one the
                    // computer steers - out of the sight head at the aim point it holds
                    // - so a hull the beam leads hard enough, a screen, or a body in
                    // between all put the beam off it, and the receiver stays quiet
                    // while the channel walks on a guess
                    r.set_lit(ch, physical && body_hit(world, eye, _dir(eye, point), tid,
                                                       r.eid, hulls, out _));
                }
            }
        }
    }

    /// <summary>The point a round flying at `speed` should steer for to meet a
    /// track: the point walked forward by that round's *own* time of flight, over
    /// the range to where it lands.  Two rounds on one channel are at two different
    /// points of the same line and arrive at different times, so this is solved per
    /// round and not by the designator - the beam carries the track, and each round
    /// leads itself off it.
    ///
    /// A lead is not optional: riding a line through a hull crossing at 30 m/s from
    /// 800 m out, a round to the far end of the line overtakes the hull on the way
    /// and goes off the map past it (measured, before this solve existed).</summary>
    public static Vec3 intercept(Vec3 at, Vec3 vel, Vec3 acc, Vec3 from, float speed)
    {
        float ax = acc.x, az = acc.z;
        float amag = MathF.Sqrt(ax * ax + az * az);
        if (amag > FireControl.ACCEL_MAX)
        {
            ax *= FireControl.ACCEL_MAX / amag;
            az *= FireControl.ACCEL_MAX / amag;
        }
        float sp = MathF.Max(speed, 1f);
        float tof = MathUtil.dist(from, at) / sp;
        var p = at;
        for (int it = 0; it < 3; it++)
        {
            float ta = MathF.Min(tof, FireControl.ACCEL_S);
            p = new Vec3(at.x + vel.x * tof + 0.5f * ax * tof * ta,
                         at.y + vel.y * tof,
                         at.z + vel.z * tof + 0.5f * az * tof * ta);
            tof = MathUtil.dist(from, p) / sp;
        }
        return p;
    }

    // ---- the pieces --------------------------------------------------------

    /// <summary>Whether a point is inside the sight head's own window about the
    /// line it is looking down.</summary>
    private static bool _in_window(Vec3 eye, Vec3 sight, float cone, Vec3 p)
    {
        float vx = p.x - eye.x, vy = p.y - eye.y, vz = p.z - eye.z;
        float n = MathF.Sqrt(vx * vx + vy * vy + vz * vz);
        if (n < 1e-3f) return false;
        float dot = (vx * sight.x + vy * sight.y + vz * sight.z) / n;
        return MathF.Acos(Math.Clamp(dot, -1f, 1f)) <= cone;
    }

    // ---- the receiving end -------------------------------------------------
    //
    // A laser is light, and light is either on a hull or it is not - so every laser a
    // machine emits is asked the same question of the hull it might be on: does this
    // ray reach that hull's body (`Defs.LASER_SPHERE` around its centre), and does
    // anything stand in between.  One loop answers it for the four channels
    // the computer steers and for the sight, which burns whether or not the machine is
    // guiding anything - which is what makes the warning receiver one rule instead of
    // two (`painting`).

    /// <summary>The sphere a beam has to reach to be on a hull: the body's own centre and
    /// `Defs.LASER_SPHERE` - ten metres, the spread of the spot and the threshold of the
    /// sensor rather than the hull's own width.</summary>
    public static void hull_sphere(World world, int eid, out Vec3 centre, out float r)
    {
        var e = world.ecs;
        var p = e.fv("pos").get3(eid);
        var ud = Defs.UNIT_DEFS[e.uv("etype")[eid]];
        centre = new Vec3(p.x, p.y + ud.height * 0.5f, p.z);
        r = Defs.LASER_SPHERE;
    }

    /// <summary>The unit direction from `a` to `b` (zero when the two are the same).</summary>
    private static Vec3 _dir(Vec3 a, Vec3 b)
    {
        float dx = b.x - a.x, dy = b.y - a.y, dz = b.z - a.z;
        float n = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        return n < 1e-3f ? Vec3.zero : new Vec3(dx / n, dy / n, dz / n);
    }

    /// <summary>Where a ray meets a sphere, as the distance along it.  False when it
    /// misses or the sphere is past `max_t`; a ray that starts inside answers 0.</summary>
    private static bool _ray(Vec3 o, Vec3 d, Vec3 c, float r, float max_t, out float t)
    {
        float ox = o.x - c.x, oy = o.y - c.y, oz = o.z - c.z;
        float b = ox * d.x + oy * d.y + oz * d.z;
        float disc = b * b - (ox * ox + oy * oy + oz * oz - r * r);
        if (disc < 0f) { t = 0f; return false; }
        float s = MathF.Sqrt(disc);
        float near = -b - s;
        t = near >= 0f ? near : (-b + s >= 0f ? 0f : -1f);
        return t >= 0f && t <= max_t;
    }

    /// <summary>m along the ray `o + s * d` at which it first meets the sphere `(c, r)`,
    /// or -1 when it misses or the sphere is past `max_t`; a ray that starts inside
    /// answers 0.  The one geometric question every laser asks, exposed so a caller can
    /// ask it of a body before paying for the whole of `body_hit` - which is what makes
    /// asking every designator about one hull affordable every tick
    /// (`Systems/AI/Suppress.cs`).</summary>
    public static float ray_sphere(Vec3 o, Vec3 d, Vec3 c, float r, float max_t) =>
        _ray(o, d, c, r, max_t, out float t) ? t : -1f;

    /// <summary>Does this ray touch the hull `tid`'s body - and nothing before it.  A
    /// machine in the way is a body too, so it stops the light: the closest hit along
    /// the ray is the one that decides.  `landed` is where the light stopped.
    ///
    /// Public because the receiving end is asked two ways: `painting` asks it of every
    /// hull for each designator, which is what a warning receiver needs; the AI asks it
    /// of one hull for each designator, which is one ray per pair and the reason its
    /// question is affordable every tick (`Systems/AI/Suppress.cs`).  Terrain, trees
    /// and smoke are the caller's half of the test (`Sight.clear`).</summary>
    public static bool body_hit(World world, Vec3 eye, Vec3 dir, int tid, int from,
                                int[] hulls, out Vec3 landed) =>
        body_hit(world, eye, dir, tid, from, hulls, hulls.Length, out landed);

    /// <summary>...and the form a reused buffer needs: only the first `count` ids are
    /// hulls, because a caller that keeps its id list between ticks keeps the stale
    /// tail too (`Systems/AI/Suppress.cs`).</summary>
    public static bool body_hit(World world, Vec3 eye, Vec3 dir, int tid, int from,
                                int[] hulls, int count, out Vec3 landed)
    {
        landed = Vec3.zero;
        if (dir.x == 0f && dir.y == 0f && dir.z == 0f) return false;
        hull_sphere(world, tid, out var centre, out float r);
        if (!_ray(eye, dir, centre, r, Defs.LASER_RANGE, out float t)) return false;
        // the machine firing is skipped: its eye sits inside its own body
        for (int k = 0; k < count; k++)
        {
            int other = hulls[k];
            if (other == tid || other == from) continue;
            hull_sphere(world, other, out var oc, out float orad);
            if (_ray(eye, dir, oc, orad, t, out _)) return false;
        }
        landed = new Vec3(eye.x + dir.x * t, eye.y + dir.y * t, eye.z + dir.z * t);
        return true;
    }

    /// <summary>Every enemy machine with a laser on the hull `tid` right now - the one
    /// question a warning receiver asks.  The lasers are all of them: the four channels
    /// a designator steers at the hulls it holds (`beam_tgt`, its line the aim point in
    /// `beam_mem`, its verdict already in `beam_lit`) and the one down its sight, which
    /// is always burning because the sight *is* the designator.  Both end at the same
    /// test - a ray against a hull's body, through whatever is in between - and a
    /// machine is one mark however many of its lines are on the hull.</summary>
    public static void painting(World world, int tid, List<int> into)
    {
        var e = world.ecs;
        if (tid < 0 || !e.is_alive(tid) || !e.has(tid, "etype")) return;
        var hulls = e.query("lockable");
        var btgt = e.iv("beam_tgt");
        var lit = e.uv("beam_lit");
        byte faction = e.uv("faction")[tid];
        foreach (int did in e.query("beam_tgt"))
        {
            if (e.uv("faction")[did] == faction) continue;
            bool on = false;
            for (int ch = 0; ch < Defs.BEAM_CHANNELS && !on; ch++)
                on = btgt.get(did, ch) == tid && lit.get(did, ch) != 0;
            if (!on)
            {
                var (eye, sy, sp) = Weapons.aim_of(world, did);
                on = body_hit(world, eye, MathUtil.dir_from(sy, sp), tid, did, hulls,
                               out var landed)
                     && Sight.clear(world, eye, landed, Sight.LOS_STEP);
            }
            if (on) into.Add(did);
        }
    }
}

/// <summary>A designator's own columns: the four channels it steers, the track each of
/// them holds (a point, a velocity, the pull those samples imply), and the four
/// verdicts the receiving end reads - dark, seen-age, lit.  A hull that can fire a
/// beam rider carries all of it (`Components.BEAM_COMPS`), and a round never does.
/// </summary>
public sealed class LauncherColumns : Columns<LauncherRow>
{
    /// <summary>The archetype these rows live in: a round looks its launcher up by
    /// entity id, and this is what says whether a bound schema is the right one.</summary>
    public Archetype arch = null!;
    public int[] tgt = null!;
    public float[] age = null!, seen = null!, mem = null!, mvel = null!, macc = null!;
    public float[] pv = null!;
    public byte[] ok = null!, lit = null!, faction = null!;

    public static readonly string[] names =
    {
        "beam_tgt", "beam_age", "beam_seen", "beam_ok", "beam_lit",
        "beam_mem", "beam_vel", "beam_acc", "beam_pv", "faction",
    };

    /// <summary>Lanes per row: a channel's flag, and (three or two floats each) its
    /// point, velocity and pull (`Ecs/Components.cs`).</summary>
    public const int LANES = Defs.BEAM_CHANNELS;
    public const int MEM_STRIDE = LANES * 3;
    public const int ACC_STRIDE = LANES * 2;

    public LauncherColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        arch = g.arch;
        tgt = g.i("beam_tgt"); age = g.f("beam_age"); seen = g.f("beam_seen");
        ok = g.u8("beam_ok"); lit = g.u8("beam_lit");
        mem = g.f("beam_mem"); mvel = g.f("beam_vel"); macc = g.f("beam_acc");
        pv = g.f("beam_pv");
        faction = g.u8("faction");
    }

    public override LauncherRow row(int i) => new LauncherRow(this, i);
}

/// <summary>One designator: the four channels it steers, the track each holds, and the
/// two bytes the receiving end reads.  A channel is a lane (`ch`), not a row, so the
/// row speaks in channel indexes - which is the unit its owner thinks in.</summary>
public readonly struct LauncherRow : IRow<LauncherColumns>
{
    private readonly LauncherColumns _c;
    public readonly int i;

    public LauncherRow(LauncherColumns c, int i) { _c = c; this.i = i; }

    public LauncherColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public byte faction => _c.faction[i];

    /// <summary>Whether any channel holds a hull at all: false is the common case and
    /// costs one pass over four ids.</summary>
    public bool steering
    {
        get
        {
            for (int ch = 0; ch < LauncherColumns.LANES; ch++)
                if (_c.tgt[i * LauncherColumns.LANES + ch] >= 0) return true;
            return false;
        }
    }

    /// <summary>The hull this channel is on, or -1 for a free channel.</summary>
    public int target(int ch) => _c.tgt[i * LauncherColumns.LANES + ch];

    /// <summary>s since the channel was laid: the FIFO order a fifth target displaces
    /// by.</summary>
    public ref float laid(int ch) => ref _c.age[i * LauncherColumns.LANES + ch];

    /// <summary>s since the sight last saw the hull: past `BEAM_MEMORY` a guess is not
    /// worth flying, and the channel goes dark while still holding the lock.</summary>
    public ref float blind(int ch) => ref _c.seen[i * LauncherColumns.LANES + ch];

    /// <summary>Whether the channel has a live beam this tick: the one verdict the
    /// designator tells the round beyond the track.</summary>
    public bool channel_ok(int ch) => _c.ok[i * LauncherColumns.LANES + ch] != 0;

    /// <summary>The same verdict, written by the pass that tracks the channel.</summary>
    public void set_ok(int ch, bool on) =>
        _c.ok[i * LauncherColumns.LANES + ch] = on ? (byte)1 : (byte)0;

    /// <summary>Whether the beam reaches the hull this tick: the byte the target's own
    /// warning receiver reads.</summary>
    public void set_lit(int ch, bool on) =>
        _c.lit[i * LauncherColumns.LANES + ch] = on ? (byte)1 : (byte)0;

    /// <summary>The aim point this channel holds, at the height of the hull's body.</summary>
    public Vec3 point(int ch)
    {
        int m3 = i * LauncherColumns.MEM_STRIDE + ch * 3;
        return new Vec3(_c.mem[m3], _c.mem[m3 + 1], _c.mem[m3 + 2]);
    }

    /// <summary>The velocity that point walks at.</summary>
    public Vec3 tvel(int ch)
    {
        int m3 = i * LauncherColumns.MEM_STRIDE + ch * 3;
        return new Vec3(_c.mvel[m3], _c.mvel[m3 + 1], _c.mvel[m3 + 2]);
    }

    /// <summary>The pull those velocity samples imply, level and yawed.</summary>
    public Vec3 tacc(int ch)
    {
        int m2 = i * LauncherColumns.ACC_STRIDE + ch * 2;
        return new Vec3(_c.macc[m2], 0f, _c.macc[m2 + 1]);
    }

    /// <summary>Refresh a channel's memory off the live hull: where its body is, how
    /// fast it is going, and the pull those velocity samples imply (the same
    /// measurement, on the same time constant, that a crew makes on its target).</summary>
    public void sample(World world, int ch, int tid, float dt)
    {
        var e = world.ecs;
        int m3 = i * LauncherColumns.MEM_STRIDE + ch * 3;
        int m2 = i * LauncherColumns.ACC_STRIDE + ch * 2;
        var pos = e.fv("pos").get3(tid);
        float h = Defs.UNIT_DEFS[e.uv("etype")[tid]].height * 0.5f;
        var vel = e.fv("vel").get3(tid);
        // the memory is a *point* plus a velocity, exactly like a missile seeker's,
        // so an extrapolated channel and a live one are the same thing to the aim
        _c.mem[m3] = pos.x;
        _c.mem[m3 + 1] = pos.y + h;
        _c.mem[m3 + 2] = pos.z;
        _c.mvel[m3] = vel.x;
        _c.mvel[m3 + 1] = vel.y;
        _c.mvel[m3 + 2] = vel.z;
        float px = _c.pv[m2], pz = _c.pv[m2 + 1];
        if (dt > 0f)
        {
            float ax = (vel.x - px) / dt, az = (vel.z - pz) / dt;
            if (ax * ax + az * az < 625f)      // 25 m/s^2 is a teleport, not a pull
            {
                float k = 1f - MathF.Exp(-dt / Defs.BEAM_ACCEL_TAU);
                float ox = _c.macc[m2], oz = _c.macc[m2 + 1];
                _c.macc[m2] = ox + (ax - ox) * k;
                _c.macc[m2 + 1] = oz + (az - oz) * k;
            }
        }
        _c.pv[m2] = vel.x;
        _c.pv[m2 + 1] = vel.z;
        blind(ch) = 0f;
    }

    /// <summary>Walk a blinded channel forward one tick: the point at the velocity, the
    /// velocity at the pull it was measured making - and only for as long as that pull
    /// is worth trusting (`FireControl.ACCEL_S`, the same second every gun in the game
    /// leads on).  A measurement of a hull nobody can see stops being a measurement;
    /// carried for ever it curves a memory that should be a straight line, which is
    /// metres of error over a two-second screen.</summary>
    public void walk(int ch, float dt)
    {
        int m3 = i * LauncherColumns.MEM_STRIDE + ch * 3;
        int m2 = i * LauncherColumns.ACC_STRIDE + ch * 2;
        float trust = blind(ch) <= FireControl.ACCEL_S ? 1f : 0f;
        float ax = _c.macc[m2] * trust, az = _c.macc[m2 + 1] * trust;
        _c.mem[m3] += _c.mvel[m3] * dt;
        _c.mem[m3 + 1] += _c.mvel[m3 + 1] * dt;
        _c.mem[m3 + 2] += _c.mvel[m3 + 2] * dt;
        _c.mvel[m3] += ax * dt;
        _c.mvel[m3 + 2] += az * dt;
    }
}
