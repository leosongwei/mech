// Where each loitering munition really circles: the point it was told, pushed aside by
// the rounds around it.
//
// A flight launched at one town is one flight: every round is told to circle the same
// coordinate, so they converge on one centre, fly the same 250 m ring, sweep the same
// annulus, and are one burst apart from each other.  The told point is the right answer
// for *one* round and the wrong answer for sixteen - what the side wants is a swarm over
// the town, not a knot over its flagpole.
//
// So the two answers are two columns (`orbit`, `orbit_act`) and this system is the one
// that turns the first into the second.  Every tick, for each side:
//
//   * every round is pulled back toward the point it was told (`PULL` of the error per
//     sweep), so a spread never drifts: the swarm is elastic, not random;
//   * every pair closer than `SPACE` is pushed apart by the overlap it has left (`PUSH`
//     of it per sweep).  `SPACE` is four fifths of a loiter radius, so two neighbouring
//     circles overlap by three fifths of their width: the flight sweeps one belt of ground
//     from several rings at once, which is what a swarm over a town is for;
//   * the answer never strays further than `MAX_OFFSET` from the told point, so a round
//     cannot be shoved off the ground it was sent to watch;
//   * the centre moves at most `SLEW` per tick.  A round cruises at 41.7 m/s; a centre
//     that jumped would leave its round chasing a point it can never reach.
//
// One sweep a tick, and the iterations it does not do inside the tick it does in time: a
// fresh launch is shoved apart over the next second or two instead of inside one tick, and
// a settled flight costs arithmetic and no motion.  The tick is the iteration - the next
// one is 33 ms away, which is sooner than any of this needs to be right - and what a sweep
// writes is not the answer but the next answer's starting point.
//
// A sweep reads what the previous tick's sweep produced, and the first of a tick starts
// from the centres the last tick ended on.  That warm start is what makes it *stable*:
// adding a round moves its neighbours by a fraction of a space, removing one lets the hole
// close slowly, and a flight that is already spread never re-shuffles itself.
//
// Exact symmetry is broken on purpose: rounds told to circle the same coordinate have no
// direction to separate along, so the first push between two coincident centres is the
// golden angle of each round's own id - deterministic, and different for every round.

namespace Mech.Server.Systems;

public static class Spacing
{
    /// <summary>How far apart two loiter centres want to be: four fifths of a loiter
    /// radius, so two neighbouring circles overlap by three fifths of their width.  A
    /// flight is a dense belt of eyes over one piece of ground, not a ring of separate
    /// patrol stations - the rings interlock, and the ground between two centres is swept
    /// from both sides.</summary>
    public const float SPACE = 0.8f * Defs.DRONE_ORBIT_R;

    /// <summary>Pull toward the told point, as a fraction of the error per sweep.  Weak on
    /// purpose: what holds the swarm at `SPACE` is the push, and a pull strong enough to
    /// compete with it would squeeze the flight back into a knot around its centre.</summary>
    public const float PULL = 0.01f;

    /// <summary>Push off a neighbour, as a fraction of the overlap per sweep.  A half is
    /// the value that closes two centres' overlap in one sweep without overshooting.</summary>
    public const float PUSH = 0.5f;

    /// <summary>How far the actual centre may sit from the told one.</summary>
    public const float MAX_OFFSET = 1500f;

    /// <summary>How far a centre may move in one tick, in metres: just under the round's
    /// own 41.7 m/s cruise, so a centre is always reachable by the round flying at it.</summary>
    public const float SLEW = 1.3f;

    /// <summary>How close to the map's edge a centre may sit: two loiter radii, so the
    /// whole circle it flies stays on the ground with a turn's worth of slack.  A round
    /// whose circle is off the map flies into the wall and dies there, and "it was told to
    /// watch a point outside the world" is not a reason to lose a round.</summary>
    public const float EDGE = 2f * Defs.DRONE_ORBIT_R;

    private const float GOLDEN = 2.39996323f;   // radians, the golden angle

    // reused per side: the rounds, the two centres, the tick's starting centres, and the
    // sweep's output
    private static readonly List<int> _ids = new();
    private static readonly List<Vec3> _want = new();
    private static readonly List<Vec3> _act = new();
    private static readonly List<Vec3> _prev = new();
    private static readonly List<Vec3> _next = new();

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        for (int f = 0; f < world.links.Length; f++)
        {
            _gather(world, e, f);
            if (_ids.Count > 1)
            {
                _spread();
                _apply();
            }
            _write(world, e);
        }
    }

    /// <summary>The live rounds of one side that have nowhere to be, and the two centres
    /// each of them has.
    ///
    /// A round with a hull to go and kill is not part of this: its centres are its
    /// target's place (`Systems/Recon.cs`), it neither pushes nor is pushed, and the
    /// formation that is left is the same formation it would have been had that round
    /// never been launched.  The moment the hull is gone the round joins the flight, with
    /// its centres already standing where that hull died.</summary>
    private static void _gather(World world, ECS e, int faction)
    {
        _ids.Clear(); _want.Clear(); _act.Clear(); _prev.Clear(); _next.Clear();
        foreach (int pid in world.projectiles())
        {
            if (!e.is_alive(pid)) continue;
            if (e.uv("proj_kind")[pid] != Defs.PROJ_DRONE) continue;
            if (e.uv("faction")[pid] != faction) continue;
            if (!Flights.flying(e.fv("first_hit_t")[pid])) continue;
            if (e.iv("target")[pid] >= 0) continue;      // it has a hull: not a loiterer
            _ids.Add(pid);
            // plan positions, held inside the map: the height of a loiter centre is the
            // terrain's business, and a centre off the edge is a round lost to the wall
            _want.Add(_inside(world, e.fv("orbit").get3(pid)));
            _act.Add(_inside(world, e.fv("orbit_act").get3(pid)));
        }
        _prev.AddRange(_act);
        _next.AddRange(_act);
    }

    /// <summary>One sweep: every pair takes a quarter of what it overlaps off each other,
    /// then every centre is drawn a hundredth of its way home.  What comes out is this
    /// tick's answer, and the next tick starts from it.</summary>
    private static void _spread()
    {
        for (int i = 0; i < _ids.Count; i++) _next[i] = _act[i];
        for (int i = 0; i < _ids.Count; i++)
        {
            for (int j = i + 1; j < _ids.Count; j++) _separate(i, j);
            _home(i);
        }
        for (int i = 0; i < _ids.Count; i++) _act[i] = _next[i];
    }

    /// <summary>Two centres closer than `SPACE` split what they overlap by: each takes
    /// half of it, away from the other.  Two centres on one coordinate have no direction
    /// to separate along, so the golden angle of the lower round's id picks one - and the
    /// two ids differ, so their choices do too.</summary>
    private static void _separate(int i, int j)
    {
        var a = _next[i];
        var b = _next[j];
        float dx = a.x - b.x, dz = a.z - b.z;
        float d = MathF.Sqrt(dx * dx + dz * dz);
        if (d >= SPACE) return;
        if (d < 1e-3f)
        {
            float th = _ids[i] * GOLDEN;
            dx = MathF.Cos(th); dz = MathF.Sin(th); d = 0f;
        }
        else
        {
            dx /= d; dz /= d;
        }
        float half = (SPACE - d) * 0.5f * PUSH;
        _next[i] = new Vec3(a.x + dx * half, 0f, a.z + dz * half);
        _next[j] = new Vec3(b.x - dx * half, 0f, b.z - dz * half);
    }

    /// <summary>...and each is drawn back toward the point it was told, never further
    /// than `MAX_OFFSET` from it.</summary>
    private static void _home(int i)
    {
        var want = _want[i];
        var a = _next[i];
        a += (want - a) * PULL;
        float ox = a.x - want.x, oz = a.z - want.z;
        float off = MathF.Sqrt(ox * ox + oz * oz);
        if (off > MAX_OFFSET)
            a = new Vec3(want.x + ox / off * MAX_OFFSET, 0f, want.z + oz / off * MAX_OFFSET);
        _next[i] = a;
    }

    /// <summary>What the sweeps found, as far as one tick lets it move.</summary>
    private static void _apply()
    {
        for (int i = 0; i < _ids.Count; i++)
        {
            var d = _act[i] - _prev[i];
            float m = d.horiz;
            _act[i] = m > SLEW ? _prev[i] + d / m * SLEW : _act[i];
        }
    }

    private static void _write(World world, ECS e)
    {
        for (int i = 0; i < _ids.Count; i++)
        {
            var a = _inside(world, _act[i]);
            e.fv("orbit_act").set3(_ids[i], a.x, 0f, a.z);
        }
    }

    /// <summary>One plan position, kept `EDGE` inside the map.</summary>
    private static Vec3 _inside(World world, Vec3 p)
    {
        var t = world.terrain;
        return new Vec3(Math.Clamp(p.x, EDGE, t.w * Terrain.TILE - EDGE), 0f,
                        Math.Clamp(p.z, EDGE, t.d * Terrain.TILE - EDGE));
    }
}
