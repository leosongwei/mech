// `--check drone`: the loitering munition, row by row.
//
// Each row is a question the design page answers by geometry (`docs/plans/drone.md`):
// the airframe's numbers at its cruise, the warhead against the two hulls it hunts,
// what the optics can find and how long they take to find it, the height it holds
// over the terrain, the circle it settles into, and the dive it finishes with.
//
// Every row builds its own range world with the range's shooters taken out - the
// dummies do not need to see the round and the defence post would shoot at it - and
// then flies the munition by hand: one `spawn_round`, `world.update` until the row
// has its answer.  What is printed is the state of *that* round, so a row can say
// "the lock came at 380 m, 6.2 s in" without anything else in the world taking part.
//
//   ./dotnet.sh run -- --check drone

using Mech.Server;
using Mech.Server.Systems;

namespace Mech.Server.Harness;

public static class DroneCheck
{
    private const float DT = 1f / 30f;
    private static readonly int WID = Defs.WID_LOITER;
    private static readonly WeaponDef WD = Defs.WEAPONS[WID];

    public static int run()
    {
        Console.WriteLine("\n== the airframe at its cruise ==");
        _cruise();
        Console.WriteLine("\n== the warhead, against the two hulls it hunts ==");
        _warhead();
        Console.WriteLine("\n== the search: distance and time to the first lock ==");
        _scan();
        Console.WriteLine("\n== the height band over 2 km ==");
        _transit();
        Console.WriteLine("\n== the circle, five minutes of it ==");
        _loiter();
        Console.WriteLine("\n== the roll: what leaning costs and what it buys ==");
        _bank();
        Console.WriteLine("\n== the swarm: eight told to circle one point ==");
        _swarm();
        Console.WriteLine("\n== the dive ==");
        _dive();
        Console.WriteLine("\n== the crossing hull: what the cruise costs ==");
        _crossing();
        Console.WriteLine("\n== a hull that is moving: does the dive still arrive? ==");
        _moving();
        _acquire();
        Console.WriteLine("\n== the target goes away mid-flight ==");
        _lost();
        Console.WriteLine("\n== a hill in the way ==");
        _hill();
        Console.WriteLine("\n== out of the tube: does it get up there? ==");
        _launch();
        _miss();
        Console.WriteLine("\n== a hull coming at us ==");
        _head_on();
        Console.WriteLine("\n== sixteen let go at one hull, then at whatever is left ==");
        _salvo();
        Console.WriteLine("\n== the trigger: with a ring and without one ==");
        _trigger();
        Console.WriteLine("\n== what a radar sees it by ==");
        _radar();
        return 0;
    }

    /// <summary>The search, three hull types at three lateral offsets, six times each.
    ///
    /// One pass over one hull is a lottery: the cone is 8 deg wide and the axis a
    /// given bearing is in it for `8 / 40` s, twice every four seconds, while the
    /// ring is over that hull for a second and a half to three.  What the row reports
    /// is therefore the rate, and the distance and time of the passes that did find
    /// it.  A hull that is never found is a hull the optics cannot recognise, which is
    /// what the 1 %-of-field-of-view rule is for.
    ///
    /// The hulls stand on the ground track the round actually flies, taken from a probe
    /// flight of the same launch: the munition's law bends its path toward the point it
    /// circles, so the line it was fired along is not the line it flies, and what these
    /// rows measure is the optics rather than the shape of a turn.
    /// </summary>
    private static void _scan()
    {
        const int PHASES = 6;
        Console.WriteLine($"{PHASES} passes per row, 900 m down the path the round flies");
        Console.WriteLine("target       offset m   found   lock at m   lock at s");
        // The point is 2.6 km down the lane and inside the map (`Systems/Spacing.cs`
        // keeps a centre two radii off the edge, so a point outside it would be clamped
        // to the wall and the rows would measure the clamp instead of the search).
        float hx = 700f, hz = 2600f;
        var orbit = new Vec3(hx + 2600f, 0f, hz);
        var track = _track(hx, hz, orbit, 90f);
        var station = _along(track, 900f);
        Console.WriteLine($"  the path is {_drift(station.p, hx + 900f, hz),4:0} m off the line it was "
                          + "fired along, 900 m out");
        foreach (var (name, etype) in new[]
                 {
                     ("mech", Defs.ETYPE_MECH), ("apc", Defs.ETYPE_APC),
                     ("rifleman", Defs.ETYPE_INF_RIFLE),
                 })
        {
            foreach (float off in new[] { 0f, 200f, -200f })
            {
                int found = 0;
                var dists = new List<float>();
                var times = new List<float>();
                for (int k = 0; k < PHASES; k++)
                {
                    var world = _range();
                    // The target stands 900 m along the path, and each pass puts it 20 m
                    // further out: the sweep is a function of the round's age, so moving
                    // the window the target is inside of moves the phase the optics meet
                    // it at.  Twenty metres is half a second of flight and the sweep
                    // crosses a bearing every two, so six passes sample the whole cycle.
                    var (sp, dir) = _along(track, 900f + k * 20f);
                    var across = new Vec3(-dir.z, 0f, dir.x).unit;
                    var at = new Vec3(sp.x + across.x * off, 0f, sp.z + across.z * off);
                    Check.Unit(world, etype, Defs.FACTION_BLUE, at.x, at.z, crew: false);
                    // the munition flies its own path at its cruise, and its circle is the
                    // reach further on: nothing but the search decides when it sees anything
                    var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
                    int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE,
                                                  p, new Vec3(Defs.DRONE_CRUISE, 0f, 0f),
                                                  WD.life, -1, orbit: orbit);
                    var (dist, secs) = _until_target(world, round, 90f);
                    if (secs < 0f) continue;
                    found++;
                    dists.Add(dist);
                    times.Add(secs);
                }
                Console.WriteLine($"{name,-12} {off,8:0}   {found,2}/{PHASES}   "
                                  + $"{_median(dists),9:0}   {_median(times),9:0.0}");
            }
        }
    }

    /// <summary>The ground track a launch actually flies, sampled by the tick.  The
    /// probe is fired from the same place at the same speed with the same point to
    /// circle and no target, so its path is the one every pass of the same launch
    /// takes until the optics find something.</summary>
    private static List<Vec3> _track(float hx, float hz, Vec3 orbit, float seconds)
    {
        var world = _range();
        var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
        int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                      new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life, -1,
                                      orbit: orbit);
        var pts = new List<Vec3>();
        for (int t = 0; (float)t * DT < seconds && world.ecs.is_alive(round); t++)
        {
            world.update(DT);
            pts.Add(_state(world.ecs, round).pos);
        }
        return pts;
    }

    /// <summary>The point on a track `metres` of path in, and the direction it is flown
    /// in there.</summary>
    private static (Vec3 p, Vec3 dir) _along(List<Vec3> track, float metres)
    {
        float s = 0f;
        for (int i = 1; i < track.Count; i++)
        {
            float step = MathUtil.dist(track[i - 1], track[i]);
            if (s + step >= metres) return (track[i], (track[i] - track[i - 1]).unit);
            s += step;
        }
        return (track[^1], new Vec3(1f, 0f, 0f));
    }

    /// <summary>How far a point on the map is from the line between two others, in the
    /// map plane.</summary>
    private static float _drift(Vec3 p, float x, float z) => MathUtil.dist2d(p.x, p.z, x, z);

    /// <summary>The transit row: 2 km of straight flight over whatever the map has,
    /// with the height it keeps.</summary>
    private static void _transit()
    {
        var world = _range();
        float hx = 600f, hz = 2600f;
        var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
        int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                      new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life, -1,
                                      orbit: new Vec3(hx + Defs.DRONE_REACH, 0f, hz));
        var agl = _fly(world, round, 60f, out float speed_min, out float speed_max);
        _report_band("transit", agl, speed_min, speed_max);
    }

    /// <summary>The circle: fired unlocked at a point 400 m off, so it spirals in, turns
    /// onto the ring and stays there for the rest of the battery.
    ///
    /// The approach is a tangent bent by the radius error, so the round closes the last
    /// few tens of metres slowly and never has to cross the ring to be on it.  What the
    /// row therefore reports is when the radius first came inside 25 m of the ring, the
    /// lap, and the band the settled part held.</summary>
    private static void _loiter()
    {
        var world = _range();
        float hx = 2000f, hz = 2000f;
        var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
        var orbit = new Vec3(hx + 400f, 0f, hz);
        int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                      new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life, -1,
                                      orbit: orbit);
        float settled = -1f;
        var radii = new List<float>();
        float turned = 0f, prev_yaw = 0f;
        bool steering = false;
        var agl = new List<float>();
        var speeds = new List<float>();
        for (int t = 0; (float)t * DT < 300f; t++)
        {
            var (pos, vel) = _state(world.ecs, round);
            if (t > 0 && vel.len > 1f)
            {
                float yaw = MathF.Atan2(vel.z, vel.x);
                if (steering) turned += MathF.Abs(Wrap(yaw - prev_yaw));
                prev_yaw = yaw;
                steering = true;
            }
            world.update(DT);
            if (!world.ecs.is_alive(round)) break;
            var (p1, v1) = _state(world.ecs, round);
            if (world.ecs.iv("target")[round] >= 0) break;   // a lock ends the circle
            float radius = MathUtil.dist2d(p1.x, p1.z, orbit.x, orbit.z);
            if (settled < 0f && MathF.Abs(radius - Defs.DRONE_ORBIT_R) <= 25f)
                settled = (t + 1) * DT;
            if (settled >= 0f) radii.Add(radius);
            agl.Add(p1.y - world.terrain.height_at(p1.x, p1.z));
            speeds.Add(v1.len);
        }
        float laps = turned / (2f * MathF.PI);
        Console.WriteLine($"settled on the ring at {settled,5:0.0} s "
                          + $"(radius {Min(radii, 0),3:0}-{Max(radii, 0),3:0} m of "
                          + $"{Defs.DRONE_ORBIT_R:0}), turned {laps:0.00} laps");
        // the band row reads the part after the ring is reached
        int from = Math.Min(agl.Count - 1, Math.Max(0, (int)(40f / DT)));
        int n = agl.Count - from;
        _report_band("loiter", agl.GetRange(from, n),
                     Min(speeds, from), Max(speeds, from));
        _approach();
    }


    /// <summary>The roll: the one thing an attitude buys, measured three ways.
    ///
    /// Straight and level, the wing stays level - a round leaning on its own is spending
    /// lift on nothing and would be drawn rolling for no reason.  On the ring, the lean
    /// is the one a coordinated turn needs: `atan(v²/r / g)` is 34 deg for 250 m at
    /// 39 m/s.  And a reversal - the point it circles put behind it, which is a half
    /// turn - is a roll the round has to fly, so the row reports the peak lean, the
    /// seconds until the wing is 30 deg over, and the band it held while it came round:
    /// a wing that is busy rolling is a wing that is not holding height, and that
    /// trade is the whole point of the ailerons being slower than the demand.
    ///
    /// The peak is `DRONE_BANK_MAX`: the law asks for nothing steeper, however far
    /// round the point it has to come, so a peak over 40 deg is a law that has lost
    /// the cap and a peak under 35 is a ring it can no longer fly.
    /// </summary>
    private static void _bank()
    {
        const float DEG = 180f / MathF.PI;
        {
            var world = _range();
            int round = _spawn(world, 600f, 2600f, new Vec3(600f + Defs.DRONE_REACH, 0f,
                                                              2600f));
            var bank = new List<float>();
            for (int t = 0; (float)t * DT < 20f && world.ecs.is_alive(round); t++)
            {
                world.update(DT);
                bank.Add(MathF.Abs(_bank_of(world.ecs, round)) * DEG);
            }
            Console.WriteLine($"level     leaning {_median(bank),3:0} deg "
                              + $"(median over 20 s of straight flight)");
        }
        {
            // the circle: 400 m off, so it arrives, turns onto the ring and settles
            var world = _range();
            var orbit = new Vec3(2400f, 0f, 2000f);
            int round = _spawn(world, 2000f, 2000f, orbit);
            var bank = new List<float>();
            for (int t = 0; (float)t * DT < 120f && world.ecs.is_alive(round); t++)
            {
                world.update(DT);
                if ((float)t * DT < 60f) continue;
                bank.Add(_bank_of(world.ecs, round) * DEG);
            }
            float speed = _state(world.ecs, round).vel.len;
            float need = MathF.Atan(speed * speed / Defs.DRONE_ORBIT_R / Flight.GRAVITY) * DEG;
            Console.WriteLine($"ring      leaning {_median(bank),3:0} deg on the way round "
                              + $"({need:0} deg for {Defs.DRONE_ORBIT_R:0} m at {speed:0.0} m/s), "
                              + $"{Min(bank, 0),3:0} to {Max(bank, 0),3:0} deg");
        }
        {
            // a reversal: the circle is put 300 m behind the round two seconds in
            var world = _range();
            const float HX = 1000f, HZ = 2600f;
            int round = _spawn(world, HX, HZ, new Vec3(HX + Defs.DRONE_REACH, 0f, HZ));
            float peak = 0f, at45 = -1f, secs = 0f;
            var agl = new List<float>();
            for (int t = 0; (float)t * DT < 60f && world.ecs.is_alive(round); t++)
            {
                if (t == 0) { world.update(DT); continue; }
                if (t == 60)     // two seconds out, told to go back the way it came
                {
                    int row = world.ecs.row_of(round);
                    var att = world.ecs.arch_of(round)!.f("orbit_act");
                    att[row * 3] = HX - 300f; att[row * 3 + 2] = HZ + 300f;
                    var told = world.ecs.arch_of(round)!.f("orbit");
                    told[row * 3] = HX - 300f; told[row * 3 + 2] = HZ + 300f;
                    secs = 0f;
                }
                world.update(DT);
                float bank = _bank_of(world.ecs, round) * DEG;
                peak = MathF.Max(peak, MathF.Abs(bank));
                if (t > 60) secs += DT;
                if (at45 < 0f && t > 60 && MathF.Abs(bank) >= 30f) at45 = secs;
                var (p, _) = _state(world.ecs, round);
                agl.Add(p.y - world.terrain.height_at(p.x, p.z));
            }
            Console.WriteLine($"reversal  peak {peak,3:0} deg, 30 deg over after "
                              + $"{(at45 < 0f ? "never" : $"{at45:0.00} s")}, band "
                              + $"{Min(agl, 0),3:0}-{Max(agl, 0),3:0} m");
        }
    }

    /// <summary>The bank this round is wearing, from its attitude quaternion.</summary>
    private static float _bank_of(ECS e, int round)
    {
        var a = e.arch_of(round)!;
        int row = e.row_of(round);
        var q = Quat.at(a.f("attitude"), row);
        var (_, vel) = _state(e, round);
        return Flights.bank_of(q, vel.unit);
    }

    /// <summary>The approach from far out: a round fired unlocked at a point 2.6 km down
    /// the lane has to reach it and stay on the ring, and the law that gets it there is
    /// the same one that holds it - the tangent, bent by the radius error, read off the
    /// state every tick.  What this row reports is the distance to the centre it holds,
    /// sampled every ten seconds: it has to fall to a loiter radius and stay, not settle
    /// into some circle of its own short of the point.
    /// </summary>
    private static void _approach()
    {
        var world = _range();
        float hx = 700f, hz = 2600f;
        var orbit = new Vec3(hx + 2600f, 0f, hz);
        var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
        int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                      new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life, -1,
                                      orbit: orbit);
        var line = new List<string>();
        var radii = new List<float>();
        float on = -1f;
        for (int t = 0; (float)t * DT < 120f && world.ecs.is_alive(round); t++)
        {
            world.update(DT);
            var c = world.ecs.fv("orbit_act").get3(round);
            var q = _state(world.ecs, round).pos;
            float d = MathUtil.dist2d(q.x, q.z, c.x, c.z);
            if (on < 0f && d <= Defs.DRONE_ORBIT_R + 25f) on = (t + 1) * DT;
            if (on >= 0f) radii.Add(d);
            if (t % 300 == 0) line.Add($"{(float)t * DT:0}s {d:0}");
        }
        Console.WriteLine($"approach  told to circle a point 2.6 km out: on the ring by "
                          + $"{(on < 0f ? "never" : $"{on:0} s")}, "
                          + $"radius {Min(radii, 0),3:0}-{Max(radii, 0),3:0} m");
        Console.WriteLine("          " + string.Join("  ", line));
    }

    /// <summary>Where the side puts the rounds that have nothing to do: `Systems/Spacing.cs`
    /// on its own, with no flight in the loop.
    ///
    /// The question is the algorithm's, not the airframe's: given the centres the rounds
    /// are told to hold and the centres they hold now, does the answer spread them, and
    /// does adding a round disturb the ones already there?  So the row spawns the rounds,
    /// never calls `world.update`, and calls the system directly - the centres move, the
    /// rounds do not, and what is measured is the centres.
    ///
    /// Three answers: eight rounds told one point must end up `SPACE` apart and still
    /// around that point; a ninth must make a hole rather than a new formation; and two
    /// flights told points 300 m apart must push each other out, because the spacing is
    /// the flight's and not one launcher's.
    /// </summary>
    private static void _swarm()
    {
        var world = _range();
        var tell = new Vec3(2000f, 0f, 2000f);
        var ids = new List<int>();
        for (int k = 0; k < 8; k++) ids.Add(_spawn(world, tell.x, tell.z, tell));
        _settle(world);
        var before = _centres(world, ids);
        float mean = 0f;
        foreach (var c in before.Values) mean += MathUtil.dist2d(c.x, c.z, tell.x, tell.z);
        mean /= Math.Max(1, before.Count);
        // a ninth round arrives over the same town, 300 m off the middle of the flight
        ids.Add(_spawn(world, tell.x + 300f, tell.z, tell));
        _settle(world);
        var after = _centres(world, ids);
        Console.WriteLine($"8 rounds told one point: nearest centres {_gap(before),4:0} m apart "
                          + $"(want {Spacing.SPACE:0} m), {mean,4:0} m from the told point");
        Console.WriteLine($"a 9th joins: the eight already there moved {_moved(before, after),4:0} m, "
                          + $"nearest centres now {_gap(after):0} m");

        // two flights told points 300 m apart: one spacing for the side, not one per launcher
        var world2 = _range();
        var near = new Vec3(2000f, 0f, 2000f);
        var apart = new Vec3(near.x + 300f, 0f, near.z);
        var two = new List<int>();
        for (int k = 0; k < 4; k++) two.Add(_spawn(world2, near.x, near.z, near));
        for (int k = 0; k < 4; k++) two.Add(_spawn(world2, apart.x, apart.z, apart));
        _settle(world2);
        Console.WriteLine($"two flights 300 m apart: nearest centres "
                          + $"{_gap(_centres(world2, two)):0} m");
    }

    /// <summary>Let the centres come to rest: the system, called at the tick's own rate
    /// until the slew limit has had time to spend them all.</summary>
    private static void _settle(World world)
    {
        for (int t = 0; t < 900; t++) Spacing.run(world, DT);
    }

    private static int _spawn(World world, float x, float z, Vec3 tell)
    {
        var p = new Vec3(x, world.terrain.height_at(x, z) + Defs.DRONE_AGL, z);
        return Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                 new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life, -1,
                                 orbit: tell);
    }

    private static Dictionary<int, Vec3> _centres(World world, List<int> ids)
    {
        var e = world.ecs;
        var outv = new Dictionary<int, Vec3>();
        foreach (int pid in ids)
            if (e.is_alive(pid)) outv[pid] = e.fv("orbit_act").get3(pid);
        return outv;
    }

    /// <summary>How far the rounds that were there before have moved since.</summary>
    private static float _moved(Dictionary<int, Vec3> before, Dictionary<int, Vec3> after)
    {
        float moved = 0f;
        foreach (var (pid, p) in before)
            if (after.TryGetValue(pid, out var q)) moved = MathF.Max(moved, MathUtil.dist(p, q));
        return moved;
    }

    /// <summary>The closest two centres in the flight, in metres.</summary>
    private static float _gap(Dictionary<int, Vec3> centres)
    {
        float gap = float.MaxValue;
        var list = new List<Vec3>(centres.Values);
        for (int i = 0; i < list.Count; i++)
            for (int j = i + 1; j < list.Count; j++)
                gap = MathF.Min(gap, MathUtil.dist2d(list[i].x, list[i].z,
                                                     list[j].x, list[j].z));
        return gap == float.MaxValue ? 0f : gap;
    }

    /// <summary>The dive: a hull under the nose, a lock already carried, and what the
    /// round arrives with.</summary>
    private static void _dive()
    {
        var world = _range();
        float hx = 2400f, hz = 900f;
        float gx = world.terrain.height_at(hx, hz);
        var p = new Vec3(hx, gx + Defs.DRONE_AGL, hz);
        int target = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, hx + 500f, hz,
                                      crew: false);
        var deck = Head.deck(world, target);
        int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                      new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life,
                                      target, mem: deck, memVel: Vec3.zero,
                                      orbit: new Vec3(deck.x, 0f, deck.z));
        float secs = -1f, speed = 0f, angle = 0f;
        for (int t = 0; (float)t * DT < 60f; t++)
        {
            var (p0, v0) = _state(world.ecs, round);
            world.update(DT);
            if (!world.ecs.is_alive(round))
            {
                secs = t * DT;
                speed = v0.len;
                // the descent angle: the velocity's own
                angle = MathF.Atan2(-v0.y, MathF.Sqrt(v0.x * v0.x + v0.z * v0.z))
                        * 180f / MathF.PI;
                break;
            }
            if (world.ecs.iv("target")[round] < 0) break;     // lost the lock
        }
        Console.WriteLine($"dive from {Defs.DRONE_AGL:0} m: {secs,5:0.0} s at "
                          + $"{speed:0.0} m/s down a {angle:0} deg line, "
                          + $"target hp {(world.ecs.is_alive(target) ? world.ecs.fv("hp")[target] : 0f):0}");
    }

    /// <summary>A hull crossing the flight path at its own speed: the case pure
    /// pursuit pays for.  Turning onto a hull's current bearing flies a curve where a
    /// straight line exists, and the curve is paid for at the throttle and in the
    /// seconds to arrival; nulling the rotation of the line to it (proportional
    /// navigation, in the map plane) is how the cruise leg flies instead.  What this
    /// row prints is what that buys - the path flown against the straight line, and
    /// the time to the hit.</summary>
    private static void _crossing()
    {
        var world = _range();
        var e = world.ecs;
        float hx = 800f, hz = 2000f;
        var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
        // the hull runs across the munition's line of flight, timed to cross it where
        // the munition will be when it gets there (1200 m along, 800 m to the side, at
        // an APC's own speed)
        const float CROSS = 27.8f;
        int tid = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, hx + 1200f,
                                   hz - 800f, crew: false);
        var deck = Head.deck(world, tid);
        int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                      new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life, tid,
                                      mem: deck, memVel: Vec3.zero,
                                      orbit: new Vec3(hx + 1200f, 0f, hz));
        float secs = -1f, speed = 0f, trav = 0f;
        for (int t = 0; (float)t * DT < 300f; t++)
        {
            var (p0, v0) = _state(world.ecs, round);
            float flown = e.fv("proj_trav").get(round, 0);
            world.update(DT);
            // the row reads the state it had at the top of the tick - the hull is
            // dead or the round is gone before anything is written back, so the drive
            // below never writes through an id that has ended
            if (!world.ecs.is_alive(round) || !e.is_alive(tid))
            {
                secs = t * DT;
                speed = v0.len;
                trav = flown;
                break;
            }
            // the hull keeps driving across: the harness moves it, and no crew gave
            // it a command to override
            var q = e.fv("pos").get3(tid);
            e.fv("pos").set3(tid, q.x, q.y, q.z + CROSS * DT);
            e.fv("vel").set3(tid, 0f, 0f, CROSS);
        }
        float straight = MathUtil.dist(p, deck);
        Console.WriteLine($"crossing at {CROSS:0.0} m/s: "
                          + (secs < 0f ? "never caught within the battery"
                                       : $"{secs:0.0} s to the hit, arrived at {speed:0.0} m/s")
                          + (trav > 0f
                              ? $", {trav:0} m flown ({100f * (trav / straight - 1f):0.0}% "
                                + "over the straight line)"
                              : "")
                          + $", target hp {(e.is_alive(tid) ? e.fv("hp")[tid] : 0f):0}");
    }

    /// <summary>A hull driving across the line of flight at the range the ring
    /// hands it over at: the dive, not the chase.
    ///
    /// This is the engagement a player actually gets - the optics take a hull four
    /// hundred metres out, on the band, and the round has four or five seconds to
    /// put a 200 m descent through a point that is moving sideways at thirty metres a
    /// second.  What is printed is the miss distance as well as the hit count,
    /// because "did it hit" alone cannot tell an over-correction from an
    /// under-correction.
    /// </summary>
    private static void _moving()
    {
        Console.WriteLine("range m   target m/s   result   closest m   time s   speed m/s");
        foreach (float range in new[] { 350f, 550f, 800f })
        {
            foreach (float v in new[] { 0f, 15f, 27.8f, 50f })
            {
                int hits = 0;
                var close = new List<float>();
                var times = new List<float>();
                var speeds = new List<float>();
                for (int k = 0; k < 3; k++)
                {
                    var world = _range();
                    var e = world.ecs;
                    float hx = 900f, hz = 900f;
                    var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
                    // it crosses the line of flight `range` metres ahead, its last
                    // hundred metres of road depending on the phase
                    int tid = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE,
                                               hx + range, hz - k * 120f, crew: false);
                    // it drives itself: a carrier without a crew keeps the command the
                    // harness wrote, so its `vel` - and therefore the `tgt_vel` the
                    // seeker reads - is the real thing, not a teleport
                    e.fv("vel_cmd").set3(tid, 0f, 0f, v);
                    var deck = Head.deck(world, tid);
                    int round = Check.Round(world, -1, Defs.FACTION_RED, WID,
                                                  Defs.PROJ_DRONE, p,
                                                  new Vec3(Defs.DRONE_CRUISE, 0f, 0f),
                                                  WD.life, tid, mem: deck,
                                                  memVel: new Vec3(0f, 0f, v),
                                                  orbit: new Vec3(hx + range, 0f, hz));
                    float best = float.MaxValue, secs = -1f, arrive = 0f;
                    for (int t = 0; (float)t * DT < 60f; t++)
                    {
                        var st = _state(world.ecs, round);
                        var tp = e.fv("pos").get3(tid);
                        float d = MathUtil.dist(st.pos, new Vec3(tp.x, tp.y + 2f, tp.z));
                        if (d < best) best = d;
                        float hp0 = e.is_alive(tid) ? e.fv("hp")[tid] : 0f;
                        world.update(DT);
                        if (!world.ecs.is_alive(round) || !e.is_alive(tid))
                        {
                            secs = t * DT;
                            arrive = st.vel.len;
                            if (e.is_alive(tid) && e.fv("hp")[tid] < hp0) hits++;
                            break;
                        }
                    }
                    close.Add(best);
                    if (secs >= 0f) { times.Add(secs); speeds.Add(arrive); }
                }
                Console.WriteLine($"{range,7:0}   {v,10:0.0}   {hits}/3    "
                                  + $"{_median(close),7:0}   {_median(times),6:0.0}   "
                                  + $"{_median(speeds),8:0.0}");
            }
        }
    }

    /// <summary>And the same engagement with nobody having picked the target: the
    /// munition circles, the optics take the driving hull, and the dive is what the
    /// search hands over.  The two halves of that - the cone and the lead - are the
    /// two places this can go wrong, so they are measured apart.</summary>
    private static void _acquire()
    {
        foreach (float v in new[] { 0f, 27.8f })
        {
            var world = _range();
            var e = world.ecs;
            float hx = 900f, hz = 900f;
            var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
            // the hull drives across the band, 400 m off the point the munition was
            // told to circle - the ring looks ahead of the round, so anything sitting
            // *under* its own circle is never in it
            int tid = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, hx + 600f,
                                       hz + 400f, crew: false);
            e.fv("vel_cmd").set3(tid, 0f, 0f, v);
            int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                          new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life,
                                          -1, orbit: new Vec3(hx + 600f, 0f, hz));
            float best = float.MaxValue, took = -1f, secs = -1f;
            bool hurt = false;
            for (int t = 0; (float)t * DT < 120f; t++)
            {
                var st = _state(world.ecs, round);
                var tp = e.fv("pos").get3(tid);
                float d = MathUtil.dist(st.pos, new Vec3(tp.x, tp.y + 2f, tp.z));
                if (d < best) best = d;
                float hp0 = e.is_alive(tid) ? e.fv("hp")[tid] : 0f;
                int had = world.ecs.is_alive(round) ? e.iv("target")[round] : -1;
                world.update(DT);
                if (took < 0f && world.ecs.is_alive(round) && e.iv("target")[round] >= 0
                    && had < 0) took = t * DT;
                if (!world.ecs.is_alive(round) || !e.is_alive(tid))
                {
                    secs = t * DT;
                    hurt = e.is_alive(tid) && e.fv("hp")[tid] < hp0;
                    break;
                }
            }
            Console.WriteLine($"search+drive {v,4:0.0} m/s: lock at {took,5:0.0} s, "
                              + $"closest {best,4:0} m, "
                              + (hurt ? $"hit at {secs:0.0} s" : $"no hit ({secs:0} s)"));
        }
    }

    /// <summary>The hull dies, or is lost to a ridge, while the round is on its way:
    /// what the round does next.
    ///
    /// Losing the target must not cost it the sky.  The height channel is a spring and
    /// the dive has just stopped feeding it, so this is the one moment the round can
    /// be asked for more lift than it has speed to pay for - and a round that trades
    /// its last 40 m/s for altitude it cannot hold climbs, stalls and falls.  What is
    /// printed is the shape of the recovery: the height it reached, the speed it kept
    /// and whether it ever pointed up.
    /// </summary>
    private static void _lost()
    {
        foreach (float killAt in new[] { 6f, 12f })
        {
            var world = _range();
            var e = world.ecs;
            float hx = 900f, hz = 900f;
            var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
            int tid = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, hx + 900f, hz,
                                       crew: false);
            e.fv("vel_cmd").set3(tid, 0f, 0f, 27.8f);
            var deck = Head.deck(world, tid);
            int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                          new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life,
                                          tid, mem: deck, memVel: new Vec3(0f, 0f, 27.8f),
                                          orbit: new Vec3(hx + 900f, 0f, hz));
            float hi = 0f, lo = 1e9f, slow = 1e9f, up = 0f;
            for (int t = 0; (float)t * DT < 60f; t++)
            {
                float now = t * DT;
                if (MathF.Abs(now - killAt) < 0.5f * DT && e.is_alive(tid))
                    e.delete_now(tid);          // the hull is gone, the round is not
                var st = _state(world.ecs, round);
                float agl = st.pos.y - world.terrain.height_at(st.pos.x, st.pos.z);
                if (st.pos.y > 0f)
                {
                    hi = MathF.Max(hi, agl);
                    lo = MathF.Min(lo, agl);
                    slow = MathF.Min(slow, st.vel.len);
                    up = MathF.Max(up, MathF.Asin(MathUtil.clamp(st.vel.unit.y, -1f, 1f))
                                        * 180f / MathF.PI);
                }
                world.update(DT);
                if (!world.ecs.is_alive(round)) break;
            }
            Console.WriteLine($"target dies at {killAt,4:0} s: AGL {lo:0}-{hi:0} m, "
                              + $"slowest {slow:0.0} m/s, steepest climb {up:0} deg");
        }
    }

    /// <summary>A ridge rising faster than the round can climb, taken at the cruise.
    ///
    /// The height channel is a proportional spring against the ground 300 m ahead, so
    /// the steeper the rise the larger its demand - and a demand larger than the wing
    /// can pay is a pull-up to the vertical, a stall at the top and a fall, which is
    /// what a player sees as "it stood on its tail and dropped".  What this row prints
    /// is the shape of the transit: the least height it kept, the least speed, and the
    /// steepest it ever pointed up.
    /// </summary>
    private static void _hill()
    {
        var world = _range();
        var e = world.ecs;
        // the steepest rise on the range's map, and where to start 400 m before it
        float bestRise = 0f, bx = 0f, bz = 0f;
        for (float x = 400f; x < world.terrain.w * Terrain.TILE - 1200f; x += 40f)
            for (float z = 400f; z < world.terrain.d * Terrain.TILE - 400f; z += 40f)
            {
                float rise = world.terrain.height_at(x + 300f, z) - world.terrain.height_at(x, z);
                if (rise > bestRise) { bestRise = rise; bx = x; bz = z; }
            }
        float hx = bx - 400f, hz = bz;
        var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
        int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                      new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life, -1,
                                      orbit: new Vec3(hx + Defs.DRONE_REACH, 0f, hz));
        float lo = 1e9f, slow = 1e9f, up = 0f, hi = 0f;
        for (int t = 0; (float)t * DT < 40f; t++)
        {
            world.update(DT);
            if (!world.ecs.is_alive(round)) break;
            var st = _state(world.ecs, round);
            float agl = st.pos.y - world.terrain.height_at(st.pos.x, st.pos.z);
            lo = MathF.Min(lo, agl); hi = MathF.Max(hi, agl);
            slow = MathF.Min(slow, st.vel.len);
            up = MathF.Max(up, MathF.Asin(MathUtil.clamp(st.vel.unit.y, -1f, 1f))
                                    * 180f / MathF.PI);
        }
        Console.WriteLine($"ridge rises {bestRise:0} m over 300 m: AGL {lo:0}-{hi:0} m, "
                          + $"slowest {slow:0.0} m/s, steepest climb {up:0} deg");
    }

    /// <summary>A hull driving *down* the line of flight, at the round.
    ///
    /// The other crossing: the plan-view distance closes at the sum of the two
    /// speeds, so the round arrives over the hull while it is still two hundred
    /// metres up.  That is the geometry proportional navigation is worst at - the
    /// line it is nulling sweeps through the vertical, and the demand it asks for on
    /// the way past is a pull-up.  What is printed is the recovery: the most height it
    /// gained over its band, the least speed it kept, and the steepest it pointed up.
    /// </summary>
    private static void _head_on()
    {
        Console.WriteLine("closing m/s   result   closest m   peak AGL   slowest m/s   climb deg");
        foreach (float v in new[] { 10f, 27.8f, 40f })
        {
            int hits = 0;
            var close = new List<float>();
            float peak = 0f, slow = 1e9f, up = 0f;
            for (int k = 0; k < 3; k++)
            {
                var world = _range();
                var e = world.ecs;
                float hx = 900f, hz = 900f;
                var p = new Vec3(hx, world.terrain.height_at(hx, hz) + Defs.DRONE_AGL, hz);
                // it comes at us, a little off the line on the later phases
                int tid = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE,
                                           hx + 1400f, hz + k * 80f, crew: false);
                e.fv("vel_cmd").set3(tid, -v, 0f, 0f);
                var deck = Head.deck(world, tid);
                int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                              new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life,
                                              tid, mem: deck, memVel: new Vec3(-v, 0f, 0f),
                                              orbit: new Vec3(hx + 1400f, 0f, hz));
                float best = float.MaxValue;
                for (int t = 0; (float)t * DT < 90f; t++)
                {
                    var st = _state(world.ecs, round);
                    var tp = e.fv("pos").get3(tid);
                    float d = MathUtil.dist(st.pos, new Vec3(tp.x, tp.y + 2f, tp.z));
                    if (d < best) best = d;
                    if (st.vel.len > 1f)
                    {
                        float agl = st.pos.y - world.terrain.height_at(st.pos.x, st.pos.z);
                        peak = MathF.Max(peak, agl);
                        slow = MathF.Min(slow, st.vel.len);
                        // the *climb* is a rising velocity: positive `vel.y`
                        up = MathF.Max(up, MathF.Asin(MathUtil.clamp(st.vel.unit.y, -1f, 1f))
                                            * 180f / MathF.PI);
                    }
                    float hp0 = e.is_alive(tid) ? e.fv("hp")[tid] : 0f;
                    world.update(DT);
                    if (!world.ecs.is_alive(round) || !e.is_alive(tid))
                    {
                        if (e.is_alive(tid) && e.fv("hp")[tid] < hp0) hits++;
                        break;
                    }
                }
                close.Add(best);
            }
            Console.WriteLine($"{v,10:0.0}   {hits}/3     {_median(close),7:0}   {peak,8:0}   "
                              + $"{slow,11:0.0}   {up,9:0}");
        }
    }

    /// <summary>One pass, or more?  A round that misses: what it does with the rest of
    /// its battery.
    ///
    /// The law has no "one pass" state - the same three states are read off the state
    /// every tick - so a miss ends nothing by itself: outside the dive window the bearing
    /// turn puts the round back onto the hull, and the dive opens again when it arrives.
    /// Whether that is worth anything is a question about *height*, and this row answers
    /// it.  The hull is thrown 120 m sideways as the round closes to 40 m - a miss the
    /// guidance cannot undo, which is what a hull swerving out of the last second looks
    /// like - and the row prints each pass's closest approach, the lowest height it was
    /// at, and where it ended.
    ///
    /// The answer is the turn radius: 46 m/s at the 40 deg cap is 258 m, so a miss at
    /// twenty metres above the ground is a miss into the ground, not a second pass.  A
    /// miss with height does come round, which is the same law that flies the ring for
    /// five minutes.
    /// </summary>
    private static void _miss()
    {
        const float NUDGE = 120f, AT = 40f;
        var world = _range();
        var e = world.ecs;
        float hx = 900f, hz = 900f, far = 1400f;
        int tid = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, hx + far, hz, crew: false);
        int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE,
                                      new Vec3(hx, world.terrain.height_at(hx, hz)
                                                   + Defs.DRONE_AGL, hz),
                                      new Vec3(Defs.DRONE_CRUISE, 0f, 0f), WD.life, tid,
                                      mem: Head.deck(world, tid), memVel: Vec3.zero,
                                      orbit: new Vec3(hx + far, 0f, hz));
        bool nudged = false;
        float low = 1e9f, best = 1e9f, bestAt = 0f, agl = 0f;
        int pass = 1, dives = 0;
        for (int t = 0; (float)t * DT < 200f; t++)
        {
            if (!world.ecs.is_alive(round))
            {
                Console.WriteLine($"a miss: lost on pass {pass} at {(float)t * DT:0} s, "
                                  + $"{agl:0} m above the ground and {low:0} m was its lowest; "
                                  + $"the turn it was in needs "
                                  + $"{Defs.DRONE_CRUISE * Defs.DRONE_CRUISE / (Flight.GRAVITY * MathF.Tan(Defs.DRONE_BANK_MAX)):0} m");
                return;
            }
            var st = _state(world.ecs, round);
            var tp = e.fv("pos").get3(tid);
            float d = MathUtil.dist(st.pos, new Vec3(tp.x, tp.y + 2f, tp.z));
            agl = st.pos.y - world.terrain.height_at(st.pos.x, st.pos.z);
            low = MathF.Min(low, agl);
            if (d < best) { best = d; bestAt = (float)t * DT; }
            else if (d > best + 60f)
            {
                Console.WriteLine($"  pass {pass}: closest {best,5:0} m at {bestAt,5:0} s, "
                                  + $"lowest {low,3:0} m");
                pass++;
                best = 1e9f;
                low = 1e9f;
            }
            if (!nudged && d < AT)
            {
                nudged = true;
                var p = e.fv("pos");
                p.set(tid, 2, tp.z + NUDGE);
                e.fv("vel_cmd").set3(tid, 0f, 0f, 0f);
                dives++;
            }
            world.update(DT);
        }
        Console.WriteLine($"a miss: still flying after 200 s, {pass} passes, last {agl:0} m up");
    }

    /// <summary>Out of the tube: the round as `Weapons.fire` hands it over - twenty
    /// metres a second up the rack's own quadrant - and the shape of its climb, locked at a
    /// hull three kilometres away and unlocked at a circle four.
    ///
    /// Nothing else in this file starts at the launch, and the launch is the one place
    /// the round has no speed to spare: it leaves at 20 m/s, below the 28.6 m/s the
    /// wing needs for level flight, so the first seconds are the motor's alone.  Both
    /// the reading against time and the reading against the ground covered are printed,
    /// because "did it climb" and "did it climb soon enough" are different questions.
    /// </summary>
    private static void _launch()
    {
        foreach (bool locked in new[] { true, false })
        {
            float reach = locked ? 3000f : Defs.DRONE_REACH;
            var world = _range();
            var e = world.ecs;
            float hx = 900f, hz = 900f;
            int tid = -1;
            if (locked)
                tid = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, hx + reach, hz,
                                       crew: false);
            float gy = world.terrain.height_at(hx, hz);
            var dir = MathUtil.dir_from(0f, Defs.RACK_LOITER.elev);   // the tube's own quadrant
            var p = new Vec3(hx, gy + 1.6f, hz);
            int round = Check.Round(world, -1, Defs.FACTION_RED, WID, Defs.PROJ_DRONE, p,
                                          new Vec3(dir.x * 20f, dir.y * 20f, dir.z * 20f),
                                          WD.life, tid,
                                          mem: locked ? Head.deck(world, tid) : null,
                                          memVel: Vec3.zero,
                                          orbit: new Vec3(hx + reach, 0f, hz));
            var byT = new List<string>();
            var byX = new List<string>();
            float nextX = 100f, band = -1f, peak = 0f, slow = 1e9f, low = 1e9f;
            for (int t = 0; (float)t * DT < 40f; t++)
            {
                world.update(DT);
                if (!world.ecs.is_alive(round)) { byT.Add("dead"); break; }
                var st = _state(world.ecs, round);
                float agl = st.pos.y - world.terrain.height_at(st.pos.x, st.pos.z);
                float gone = MathUtil.dist2d(st.pos.x, st.pos.z, hx, hz);
                peak = MathF.Max(peak, agl);
                // after the first two seconds the motor owns the speed: what the row
                // reports is whether the wing ever took back what the launch needed
                if (t > 60) { slow = MathF.Min(slow, st.vel.len); low = MathF.Min(low, agl); }
                if (band < 0f && agl >= Defs.DRONE_AGL_MIN) band = (t + 1) * DT;
                if (t % 15 == 0) byT.Add($"{(float)t * DT:0}s {agl:0}");
                if (gone >= nextX)
                {
                    byX.Add($"{gone:0} {agl:0}");
                    nextX += 200f;
                }
            }
            Console.WriteLine($"\n{(locked ? "locked 3 km" : $"unlocked {reach / 1000f:0.#} km")}: in the band at "
                              + $"{(band < 0f ? "never" : $"{band:0.0} s")}, peak {peak:0} m, "
                              + $"slowest {slow:0.0} m/s, lowest {low:0} m");
            Console.WriteLine("  by time   " + string.Join("  ", byT));
            Console.WriteLine("  by ground " + string.Join("  ", byX));
        }
    }

    /// <summary>Sixteen rounds out of one rack, and what each of them does with its time.
    ///
    /// The range test the pilot ran, twice.
    ///
    /// `locked`: the first round with the ring on a hull and the rest of the rack emptied
    /// at the same hull a few seconds later - the first kills it, the rest are still
    /// climbing, and what the side owes them is the ground the hull died on as a place to
    /// circle and the hulls beside it as work.
    ///
    /// `unlocked`: sixteen let go at the sky, so every round's own circle is 3 km down the
    /// lane - here, past the map's edge, which is where a rack fired at nothing in a small
    /// range lands.  The edge is the point: a centre that far out used to fly the round
    /// into the wall, and the clamp in `Systems/Spacing.cs` is what keeps it on the
    /// ground.
    ///
    /// Four numbers a line: hulls dead, rounds still in the air, rounds lost against the
    /// wall, how far the survivors circle from where their targets died, and how close the
    /// nearest surviving centre is to the map's edge.
    /// </summary>
    private static void _salvo()
    {
        // locked: one rank 1.5 km east, the sight on it for the whole rack
        _one_salvo("locked", true, 700f, 1100f, 2200f, 600f);
        // unlocked: the cross into the sky due east of a hull rank, 3 km of empty air
        _one_salvo("unlocked", false, 1000f, 500f, 2500f, 500f);
    }

    private static void _one_salvo(string name, bool locked, float hx, float hz,
                                   float ox, float oz)
    {
        var world = _range();
        var e = world.ecs;
        int shooter = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, hx, hz,
                                       weapons: new[] { WID, WID }, crew: false);
        // six hulls ranked 200 m apart, in the shooter's cone
        var hulls = new List<int>();
        for (int k = 0; k < 6; k++)
            hulls.Add(Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, ox, oz + k * 200f,
                                       weapons: new[] { Defs.WID_NONE, Defs.WID_NONE },
                                       crew: false));
        Check.aim_east(world, shooter);
        var rack = e.arch_of(shooter)!;
        int row = e.row_of(shooter);
        var rounds = new List<int>();
        var was = new Dictionary<int, Vec3>();       // round -> where it was last alive
        var was_hull = new Dictionary<int, Vec3>();  // hull -> where it was last alive
        var counted = new HashSet<int>();
        int edge = 0;
        float secs = 0f;
        // one round at t=0, the rest of the sixteen every half second from t=3 s: the first
        // is already on its way down when the rack empties
        for (int shot = 0; shot < 16; shot++)
        {
            float at = shot == 0 ? 0f : 3f + (shot - 1) * 0.5f;
            while (secs < at) { secs += DT; world.update(DT); }
            int arm = shot % 2;
            rack.u8("weapon")[row * 2 + arm] = (byte)WID;
            rack.i("mag")[row * 2 + arm] = WD.mag;
            rack.f("cool")[row * 2 + arm] = 0f;
            // the ring sits on a hull while there is one: once the first is dead it moves
            // on to the next along, which is what "emptying the rack at the fight" means
            int aim = locked ? _nearest_alive(world, hulls, shooter) : -1;
            if (locked && aim < 0) break;
            _aim(world, shooter, aim);
            var had = new HashSet<int>(world.projectiles());
            Weapons.fire(world, shooter, arm, WID, WD, aim);
            e.commit();          // the scene reads the round back on this tick
            foreach (int pid in world.projectiles())
                if (!had.Contains(pid))
                {
                    rounds.Add(pid);
                    break;
                }
        }
        // ...and let them all fly it out
        for (int t = 0; (float)t * DT < 150f; t++)
        {
            if (locked) _aim(world, shooter, _nearest_alive(world, hulls, shooter));
            // only a live *round* is tracked
            foreach (int pid in rounds)
                if (_still_round(e, pid)) was[pid] = e.fv("pos").get3(pid);
            foreach (int hull in hulls)
                if (e.is_alive(hull) && e.has(hull, "etype")) was_hull[hull] = e.fv("pos").get3(hull);
            world.update(DT);
            // a round that died with nothing to kill, against the wall, is a round the map
            // took rather than the enemy
            foreach (int pid in rounds)
                if (!_still_round(e, pid) && !counted.Contains(pid)
                    && was.TryGetValue(pid, out var q) && _at_edge(world, q))
                {
                    counted.Add(pid);
                    edge++;
                }
        }
        int dead = 0;
        foreach (int hull in hulls)
            if (!e.is_alive(hull) || !e.has(hull, "etype")) dead++;
        int flying = 0, hunting = 0;
        float near_edge = float.MaxValue;
        var ends = new List<float>();
        float size_x = world.terrain.w * Terrain.TILE, size_z = world.terrain.d * Terrain.TILE;
        foreach (int pid in rounds)
        {
            if (!e.is_alive(pid)) continue;
            flying++;
            if (e.iv("target")[pid] >= 0) hunting++;
            var a = e.fv("orbit_act").get3(pid);
            float best = float.MaxValue;
            foreach (var p in was_hull.Values)
                best = MathF.Min(best, MathUtil.dist2d(a.x, a.z, p.x, p.z));
            ends.Add(best);
            near_edge = MathF.Min(near_edge, MathF.Min(MathF.Min(a.x, a.z),
                                                       MathF.Min(size_x - a.x, size_z - a.z)));
        }
        ends.Sort();
        Console.WriteLine($"{name,-9} 16 rounds: {dead}/6 hulls dead, {flying} in the air"
                          + $" ({hunting} on a hull), {edge} lost at the edge");
        Console.WriteLine($"          centres "
                          + (ends.Count > 0
                             ? $"{ends[0]:0}-{ends[^1]:0} m from where their hulls died"
                               + $" (median {ends[ends.Count / 2]:0} m), closest to the edge "
                               + $"{near_edge:0} m"
                             : "none left"));
    }

    private static bool _still_round(ECS e, int pid) =>
        e.is_alive(pid) && e.has(pid, "proj_kind");

    /// <summary>Was this plan position against the wall: inside the map, but closer to one
    /// of its edges than a loiter circle is wide.</summary>
    /// <summary>Did the map take this round: was the last place it was alive at the
    /// boundary?  Measured against the edge itself and not a generous band inside it - a
    /// round that goes into the ground a hundred metres short of a hull that happens to
    /// stand near the border died of its dive, not of the map.</summary>
    private static bool _at_edge(World world, Vec3 p)
    {
        const float M = 5f;
        return p.x <= M || p.z <= M
            || p.x >= world.terrain.w * Terrain.TILE - M
            || p.z >= world.terrain.d * Terrain.TILE - M;
    }

    private static int _nearest_alive(World world, List<int> hulls, int from)
    {
        var e = world.ecs;
        var p = e.fv("pos").get3(from);
        int best = -1;
        float best_d = float.MaxValue;
        foreach (int hull in hulls)
        {
            // a dead hull's id can already belong to the wreck it left: a unit is a unit
            if (!e.is_alive(hull) || !e.has(hull, "etype")) continue;
            var q = e.fv("pos").get3(hull);
            float d = MathUtil.dist2d(p.x, p.z, q.x, q.z);
            if (d >= best_d) continue;
            best_d = d;
            best = hull;
        }
        return best;
    }

    /// <summary>Point a sight at a hull (a puppet has no aperture of its own, so the
    /// harness writes the same three angles the player's client sends).</summary>
    private static void _aim(World world, int eid, int target)
    {
        if (target < 0) return;
        var e = world.ecs;
        var p = e.fv("pos").get3(target);
        var eye = Weapons.aim_of(world, eid).Item1;
        float dy = p.y + Defs.UNIT_DEFS[e.uv("etype")[target]].height * 0.5f - eye.y;
        float dx = p.x - eye.x, dz = p.z - eye.z;
        e.fv("sight_yaw")[eid] = MathF.Atan2(dz, dx);
        e.fv("sight_pitch")[eid] = MathF.Atan2(dy, MathF.Sqrt(dx * dx + dz * dz));
    }

    /// <summary>The two ways a pilot lets one go: with the ring on a hull, and with
    /// nothing locked at all.  `@lock = 2` is the middle of the three states - the
    /// sight still answers a lock, and the trigger does not wait for one - so both
    /// pulls have to put a round in the air, and what the round carries has to differ
    /// exactly as the two missions do.</summary>
    private static void _trigger()
    {
        foreach (bool withLock in new[] { true, false })
        {
            var world = new World(7, "range");
            var e = world.ecs;
            var pl = Check.Pilot(world, "MUNITION");
            pl.loadout = new[] { Defs.WID_AC30, WID };
            int row = e.row_of(pl.mech);
            var hull = e.arch_of(pl.mech)!;
            hull.u8("weapon")[row * 2 + 1] = (byte)WID;
            hull.i("mag")[row * 2 + 1] = WD.mag;

            var mech = e.fv("pos").get3(pl.mech);
            int tid = Check.Unit(world, Defs.ETYPE_APC, 1 - pl.faction,
                                       mech.x + 900f, mech.z, crew: false);
            var tgt = e.fv("pos");
            int round = -1;
            for (int t = 0; t < 60 * 6 && round < 0; t++)
            {
                var t0 = tgt.get3(tid);
                var eye = MathUtil.sight_eye(e.fv("pos").get3(pl.mech),
                                             e.fv("yaw")[pl.mech]);
                float dx = t0.x - eye.x, dz = t0.z - eye.z, dy = t0.y + 2f - eye.y;
                // the ring is the pilot's (`Systems/Locking.cs`), and he holds it on
                // the hull for a second and a half before he pulls.  Without one he
                // aims clear of the hull - a ring on it would be a lock whatever the
                // pilot did with `lock_target`, because the cross claims what it is on
                pl.in_yaw = MathF.Atan2(dz, dx) + (withLock ? 0f : 0.8f);
                pl.in_pitch = MathF.Atan2(dy, MathF.Sqrt(dx * dx + dz * dz)) * 0.5f;
                pl.lock_target = withLock ? tid : -1;
                pl.fire = (false, t > 45);
                world.update(DT);
                if (world.projectiles().Length > 0) round = world.projectiles()[^1];
            }
            if (round < 0)
            {
                Console.WriteLine($"{(withLock ? "locked" : "unlocked"),-9} no round");
                continue;
            }
            var o = e.fv("orbit").get3(round);
            var rp = e.fv("pos").get3(round);
            int rtgt = e.iv("target")[round];
            float toHull = MathUtil.dist2d(o.x, o.z, tgt.get3(tid).x, tgt.get3(tid).z);
            float toReach = MathUtil.dist2d(o.x, o.z, rp.x, rp.z);
            Console.WriteLine($"{(withLock ? "locked" : "unlocked"),-9} round out, "
                              + $"target {rtgt,3} ({(rtgt == tid ? "the hull" : "none")}), "
                              + $"circle {toReach,5:0} m out, {toHull,5:0} m from the hull");
        }

        // the point a pilot names with his cross: a round fired with no lock circles
        // the ground he was aiming at, and a point his client could not have measured -
        // one past the reach its walk stops at - falls back to the bearing's 3 km.  The
        // first row is the mechanic; the second is the guard on it.
        foreach (bool inReach in new[] { true, false })
        {
            var world = new World(7, "range");
            var e = world.ecs;
            var pl = Check.Pilot(world, "AIMER");
            pl.loadout = new[] { Defs.WID_AC30, WID };
            int row = e.row_of(pl.mech);
            var hull = e.arch_of(pl.mech)!;
            hull.u8("weapon")[row * 2 + 1] = (byte)WID;
            hull.i("mag")[row * 2 + 1] = WD.mag;

            var mech = e.fv("pos").get3(pl.mech);
            float size = world.terrain.w * Terrain.TILE;
            // what `Net/Server.cs` would have read off the wire: 600 m out, or the far
            // corner of the field, which is further than a 3 km walk of the cross
            var named = inReach
                ? (x: mech.x + 600f, z: mech.z)
                : (x: mech.x < size * 0.5f ? size - 32f : 32f,
                   z: mech.z < size * 0.5f ? size - 32f : 32f);
            pl.aim_ground = named;
            int round = -1;
            for (int t = 0; t < 120 && round < 0; t++)
            {
                // the cross clear of every hull by 0.8 rad, so there is no lock for
                // the shot to take and the round's circle is the named point's
                pl.in_yaw = MathF.Atan2(named.z - mech.z, named.x - mech.x) + 0.8f;
                pl.in_pitch = -0.02f;
                pl.lock_target = -1;
                pl.fire = (false, t > 30);
                world.update(DT);
                if (world.projectiles().Length > 0) round = world.projectiles()[^1];
            }
            string what = inReach ? "cross 600 m out" : "cross past reach";
            if (round < 0)
            {
                Console.WriteLine($"{what,-17} no round");
                continue;
            }
            var o = e.fv("orbit").get3(round);
            Console.WriteLine($"{what,-17} circle {MathUtil.dist2d(mech.x, mech.z, o.x, o.z),5:0} m "
                              + $"from the hull, {MathUtil.dist2d(named.x, named.z, o.x, o.z),5:0} m "
                              + "from the point named");
        }

        // the release: a ring held on a hull, and then the cross taken off it.  A
        // weapon that needs a lock keeps its hull (the shot still has to be aimed);
        // this one lets go, which is what makes "fire at nothing" a thing a pilot can
        // say while a hull is under his thumb
        {
            var world = new World(7, "range");
            var e = world.ecs;
            var pl = Check.Pilot(world, "RELEASE");
            pl.loadout = new[] { Defs.WID_AC30, WID };
            int row = e.row_of(pl.mech);
            var hullA = e.arch_of(pl.mech)!;
            hullA.u8("weapon")[row * 2 + 1] = (byte)WID;
            hullA.i("mag")[row * 2 + 1] = WD.mag;
            var mech = e.fv("pos").get3(pl.mech);
            int tid = Check.Unit(world, Defs.ETYPE_APC, 1 - pl.faction, mech.x + 700f,
                                       mech.z, crew: false);
            var tgt = e.fv("pos");
            float held = 0f, released = 0f, reheld = 0f;
            for (int t = 0; t < 150; t++)
            {
                var t0 = tgt.get3(tid);
                var eye = MathUtil.sight_eye(e.fv("pos").get3(pl.mech),
                                             e.fv("yaw")[pl.mech]);
                float dx = t0.x - eye.x, dz = t0.z - eye.z, dy = t0.y + 2f - eye.y;
                // 0-1.5 s on the hull, 1.5-3 s 0.8 rad clear of it, 3-5 s back on it
                float now = t * DT;
                float off = now > 1.5f && now < 3f ? 0.8f : 0f;
                pl.in_yaw = MathF.Atan2(dz, dx) + off;
                pl.in_pitch = MathF.Atan2(dy, MathF.Sqrt(dx * dx + dz * dz));
                pl.fire = (false, false);
                world.update(DT);
                if (now > 1.4f && now < 1.5f) held = pl.lock_target;
                if (now > 2.9f && now < 3f) released = pl.lock_target;
                if (now > 4.9f) reheld = pl.lock_target;
            }
            Console.WriteLine($"release  ring held {((int)held == tid ? "yes" : "NO")}, "
                              + $"cross off it: {((int)released < 0 ? "released" : "STILL HELD")}, "
                              + $"cross back on it: {((int)reheld == tid ? "held again" : "not held")}");
        }
    }

    /// <summary>The round as a radar contact: the same cross-section the beam rider
    /// has, and the doppler term applied exactly as it is to every other round.  A
    /// loitering hull is *crossing*, so its closing speed is near zero and the
    /// equation answers "not seen" - the warning arrives when it turns at the hull,
    /// which is the design, not an exemption.
    ///
    ///     d^2 &lt;= K * v_closing,     K = sqrt(strength * rcs) / RADAR_V_REF
    /// </summary>
    private static void _radar()
    {
        float strength = Defs.UNIT_DEFS[Defs.ETYPE_MECH].radar_strength;
        Console.WriteLine($"rcs: saclos {Defs.WEAPONS[Defs.WID_SACLOS].rcs:0.000}, "
                          + $"top {Defs.WEAPONS[Defs.WID_TOPATTACK].rcs:0.000}, "
                          + $"drone {WD.rcs:0.000}"
                          + $"   (a mech's radar: strength {strength:0.###e+0})");
        foreach (float vc in new[] { 41.7f, 68.0f, 600.0f })
        {
            float d = MathF.Sqrt(Defs.radar_k(strength, WD.rcs) * vc);
            Console.WriteLine($"   closing at {vc,5:0.0} m/s: seen from {d,5:0} m");
        }
        // the same equation with the beam rider's own numbers, for the comparison
        float ds = MathF.Sqrt(Defs.radar_k(strength, Defs.WEAPONS[Defs.WID_SACLOS].rcs) * 600f);
        Console.WriteLine($"   a beam rider closing at 600 m/s: seen from {ds,5:0} m "
                          + $"(same K, same equation)");
    }

    /// <summary>The airframe's numbers where the design page derives them: level
    /// flight at the cruise needs this angle of attack, this CD and this much throttle.
    ///
    /// The whole table - three speeds, the modes, the control authority - is
    /// `--check aero`; this row is the one number the rest of this check's rows are read
    /// against, so it stays here beside them.</summary>
    private static void _cruise()
    {
        var def = Defs.MUNITION_AIRFRAME;
        float v = Defs.DRONE_CRUISE;
        float q = 0.5f * Flight.RHO * v * v;
        float cl = WD.mass * Flight.GRAVITY / (q * def.wing_area);
        float cd = Aero.drag_coefficient(def, cl, 0f);
        float need = q * def.wing_area * cd / WD.mass;
        float ceiling = q * def.wing_area * def.lift_ceiling / WD.mass;
        Console.WriteLine($"cruise {v:0.0} m/s: alpha {cl / def.lift_slope * 57.3f:0.0}°, "
                          + $"CL {cl:0.000}, CD {cd:0.000}, thrust {need:0.00} m/s2 of "
                          + $"{WD.thrust:0.00} (throttle {need / WD.thrust:0.00}), "
                          + $"lift ceiling {ceiling:0.0} m/s2");
    }

    /// <summary>The warhead against the two hulls it hunts, and the rack's cadence.
    ///
    /// Both hulls carry the same 10 / 20 plate, so the warhead's job is to land in the
    /// gap between their health: an APC's 100 hp goes in one round - including from
    /// the far edge of a three-metre burst - while a mech's 120 hp survives one.  What
    /// is printed is the health left after a direct hit and after near misses, which
    /// is the only way to read "one round, and not two".
    /// </summary>
    private static void _warhead()
    {
        Console.WriteLine("hull      hp   direct   1 m   2 m  2.9 m");
        foreach (var (name, etype) in new[] { ("apc", Defs.ETYPE_APC), ("mech", Defs.ETYPE_MECH) })
        {
            var left = new List<string>();
            foreach (float dist in new[] { 0f, 1f, 2f, 2.9f })
            {
                var world = _range();
                var e = world.ecs;
                int tid = Check.Unit(world, etype, Defs.FACTION_BLUE, 900f, 900f, crew: false);
                Combat.hit(world, tid, -1, WD, new HitAttributions(-1, null, WID, -1f), dist);
                left.Add($"{MathF.Max(0f, e.fv("hp")[tid]),4:0}");
            }
            float hp = Defs.UNIT_DEFS[etype].hp;
            Console.WriteLine($"{name,-8} {hp,4:0}  " + string.Join("  ", left));
        }
        float cycle = 60f / MathF.Max(WD.rpm, 1f);
        Console.WriteLine($"rack: {WD.mag} rounds at {cycle:0.00} s a round, "
                          + $"empty in {WD.mag * cycle:0.0} s");
    }

    // ------------------------------------------------------------------ plumbing

    /// <summary>The range, with its two shooters taken out: nothing here may touch the
    /// round being measured.</summary>
    private static World _range()
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        // and the range's own dummies go too: a munition searches for whatever is
        // there, and a row that left them standing would measure the range's layout
        // instead of its own
        foreach (int eid in world.units()) world.ecs.delete_now(eid);
        return world;
    }

    /// <summary>Fly until the munition's own optics take something, and report the
    /// distance it was at and the seconds it took.</summary>
    private static (float dist, float secs) _until_target(World world, int round,
                                                          float limit)
    {
        for (int t = 0; (float)t * DT < limit; t++)
        {
            world.update(DT);
            if (!world.ecs.is_alive(round)) return (0f, -1f);
            int tid = world.ecs.iv("target")[round];
            if (tid < 0) continue;
            var (p, _) = _state(world.ecs, round);
            return (MathUtil.dist(p, Head.deck(world, tid)), (t + 1) * DT);
        }
        return (0f, -1f);
    }

    /// <summary>Fly for `seconds` and return the height above ground it held, with the
    /// speed range alongside.</summary>
    private static List<float> _fly(World world, int round, float seconds,
                                    out float speed_min, out float speed_max)
    {
        var agl = new List<float>();
        speed_min = float.MaxValue; speed_max = 0f;
        for (int t = 0; (float)t * DT < seconds; t++)
        {
            world.update(DT);
            if (!world.ecs.is_alive(round)) break;
            var (p, v) = _state(world.ecs, round);
            agl.Add(p.y - world.terrain.height_at(p.x, p.z));
            speed_min = MathF.Min(speed_min, v.len);
            speed_max = MathF.Max(speed_max, v.len);
        }
        return agl;
    }

    /// <summary>The height band, as a reader: the median, the extremes and how much
    /// of the flight was outside 150-250 m.</summary>
    private static void _report_band(string label, List<float> agl,
                                     float speed_min, float speed_max)
    {
        if (agl.Count == 0)
        {
            Console.WriteLine($"{label,-8} nothing recorded");
            return;
        }
        var sorted = new List<float>(agl);
        sorted.Sort();
        float med = sorted[sorted.Count / 2];
        int outside = 0;
        foreach (float h in agl)
            if (h < Defs.DRONE_AGL_MIN || h > Defs.DRONE_AGL_MAX) outside++;
        Console.WriteLine($"{label,-8} AGL min {sorted[0],5:0} m, median {med,5:0} m, "
                          + $"max {sorted[^1],5:0} m, outside the band "
                          + $"{100f * outside / agl.Count,4:0.0} %, "
                          + $"speed {speed_min:0.0}-{speed_max:0.0} m/s "
                          + $"({agl.Count * DT:0} s flown)");
    }

    private static (Vec3 pos, Vec3 vel) _state(ECS e, int round)
    {
        if (!e.is_alive(round)) return (Vec3.zero, Vec3.zero);
        var a = e.arch_of(round)!;
        int row = e.row_of(round);
        return (new Vec3(a.f("pos")[row * 3], a.f("pos")[row * 3 + 1], a.f("pos")[row * 3 + 2]),
                new Vec3(a.f("vel")[row * 3], a.f("vel")[row * 3 + 1],
                         a.f("vel")[row * 3 + 2]));
    }

    private static float Min(List<float> xs, int from)
        => xs.Count <= from ? 0f : xs.GetRange(from, xs.Count - from).Min();

    private static float Max(List<float> xs, int from)
        => xs.Count <= from ? 0f : xs.GetRange(from, xs.Count - from).Max();

    /// <summary>The middle reading of a list, 0 for an empty one.</summary>
    private static float _median(List<float> xs)
    {
        if (xs.Count == 0) return 0f;
        var copy = new List<float>(xs);
        copy.Sort();
        return copy[copy.Count / 2];
    }

    private static float Wrap(float a)
    {
        while (a > MathF.PI) a -= 2f * MathF.PI;
        while (a < -MathF.PI) a += 2f * MathF.PI;
        return a;
    }
}
