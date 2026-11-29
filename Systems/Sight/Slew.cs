// Turning the head: the whole of "how fast", and the only writer of `gaze`.
//
// One law for every platform - a machine's roof sight, a carrier's sensor and a
// guided round's seeker head all turn at the rate their own `gaze_rate` says, and
// none of them is the turret.  Both lanes are turned in one write, so no reader ever
// sees a head that has moved in azimuth and not yet in elevation
// (`Systems/Sight/Columns.cs`).
//
// Two entry points, one function: `hull` and `round` differ only in the query.  They
// have to be called at two points of the tick, because the two halves are consumed at
// two points - a crew's head must be turned before `AI.Sense` looks through the
// aperture it turned (the AI block runs in `mode.pre_systems()`), and a round's must
// be turned after its intent system has written the search or the stare and before
// `Flights.Guidance` reads the lock.

namespace Mech.Server.Systems;

public static class Slew
{
    /// <summary>rad/s a machine's sight head turns: 150 deg/s.  A machine's own
    /// figure, written into `gaze_rate` at spawn; a guided round's is its own.</summary>
    public const float RATE = 150f * MathF.PI / 180f;

    /// <summary>rad; the mechanical stops of a sight head's elevation.  A machine may
    /// look at the sky and at its own feet; a seeker's window is a nose, and the
    /// guidance is what keeps it inside its own envelope.</summary>
    public const float PITCH_MIN = -80f * MathF.PI / 180f;
    public const float PITCH_MAX = 80f * MathF.PI / 180f;

    public static void hull(World world, float dt) => run(world, dt, SightColumns.OnHull);

    public static void round(World world, float dt) => run(world, dt, SightColumns.OnRound);

    private static void run(World world, float dt, string[] names)
    {
        foreach (var g in world.ecs.groups(names))
        {
            var c = new SightColumns(g);
            for (int i = 0; i < c.n; i++)
            {
                float yaw_step = c.rate[i * 2] * dt;
                float pitch_step = c.rate[i * 2 + 1] * dt;
                float yaw = MathUtil.turn_toward(c.gaze[i * 2], c.cmd[i * 2], yaw_step);
                float pitch = MathUtil.turn_toward(c.gaze[i * 2 + 1], c.cmd[i * 2 + 1],
                                                   pitch_step);
                c.set_gaze(i, yaw, MathUtil.clamp(pitch, PITCH_MIN, PITCH_MAX));
            }
        }
    }
}
