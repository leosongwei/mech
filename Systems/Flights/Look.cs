// Where a guided round's head points: the search when it has nothing, the stare when
// it has something.
//
// Two systems, because they answer two different questions and only one of them exists
// for each kind of round:
//
//   * `LoiterSearch` - a loitering munition with no lock.  The optical axis swings
//     `DRONE_SCAN` either side of the *current* heading on a triangle wave of the
//     round's own age, `DRONE_LOOK_DOWN` below the horizon: the ground it sweeps keeps
//     up with the ground it has covered, the pattern follows the orbit as the heading
//     turns, and the phase is one number that needs nothing stored (`docs/plans/drone.md`
//     §4.5).  Nothing else in the game writes a search law.
//   * `SeekerStare` - any guided round with a lock: the axis is on the stare point.  A
//     loitering munition and a top attack share this one, and for the top attack it is
//     the *only* intent there is: a round that cannot search needs no search law, and
//     "there is no search law" is a fact of the file list.
//
// `SeekerStare` runs *before* `LoiterSearch`, and the order is the rule: the stare
// takes the axis whenever there is a point to stare at, and a searching round takes it
// back - that is the same "a fresh lock is never traded" rule `Systems/Seeker.cs` keeps
// in its acquire branch, said in the intent's own terms.  A top attack has no search
// law, so its head stays on the walked memory for the whole flight.
//
// Both write the head's *intent* (`gaze_cmd`); `Sight.Slew.round` turns it into a
// bearing at the head's own rate, and `Sight.Scan` is what the head can then find.

namespace Mech.Server.Systems;

public static partial class Flights
{
    /// <summary>A loitering round's search law needs the round's age and its ground
    /// track; nothing else.</summary>
    public sealed class LoiterColumns : RoundColumns
    {
        public float[] gaze = null!, cmd = null!, eye = null!;
        public float[] rate = null!, fov = null!;
        public float[] reach = null!, resolve = null!;
        public int[] target = null!;
        public byte[] state = null!;

        private static readonly string[] loiter_names = Components.Cat(
            Components.Cat(names, "target"), Components.OPTIC_COMPS);

        public static readonly string[] OnLoiter = Components.Cat(loiter_names, "drone");

        public LoiterColumns(Group g) : base(g) { }

        public override string[] Names => loiter_names;

        protected override void bind(Group g)
        {
            base.bind(g);
            gaze = g.f("gaze"); cmd = g.f("gaze_cmd"); eye = g.f("gaze_eye");
            rate = g.f("gaze_rate"); fov = g.f("gaze_fov"); reach = g.f("gaze_reach");
            resolve = g.f("gaze_resolve"); state = g.u8("gaze_state");
            target = g.i("target");
        }
    }

    public static class LoiterSearch
    {
        public static void run(World world, float dt)
        {
            var e = world.ecs;
            foreach (var g in e.groups(LoiterColumns.OnLoiter))
            {
                var c = new LoiterColumns(g);
                for (int i = 0; i < c.n; i++)
                {
                    if (!flying(c.hit_t[i])) continue;
                    // a lock: `SeekerStare` owns the axis and the round dives
                    if (c.target[i] >= 0) continue;
                    // nothing in hand: this law owns the head and the round searches
                    // `Expire` has already counted this tick's second, so the age the
                    // round had when it flew it is `age - dt` - the same number the
                    // guidance law uses for its own phase
                    float age = c.age[i] - dt;
                    var vel = v3(c.vel, i);
                    float heading = vel.horiz > 1e-3f ? MathF.Atan2(vel.z, vel.x) : 0f;
                    c.cmd[i * 2] = heading + _swing(age);
                    c.cmd[i * 2 + 1] = -Defs.DRONE_LOOK_DOWN;
                    c.state[i] = GazeState.loitering_munition_search;
                }
            }
        }

        /// <summary>The search: the axis swings `DRONE_SCAN` either side of the heading
        /// at `DRONE_SCAN_RATE` - one pass across the whole span in a second, one
        /// out-and-back in two.  `_tri`'s period is one argument, so the cycle in
        /// seconds is what is divided out.</summary>
        private static float _swing(float age)
            => Defs.DRONE_SCAN * _tri(age / (4f * Defs.DRONE_SCAN / Defs.DRONE_SCAN_RATE));

        /// <summary>Triangle wave in [-1, 1] of period one: one pass from one side to
        /// the other takes half of it.</summary>
        private static float _tri(float t)
        {
            float u = t - MathF.Floor(t);
            return u < 0.5f ? 4f * u - 1f : 3f - 4f * u;
        }
    }

    /// <summary>Any guided round holding a lock: the axis is on the point the seeker
    /// stares at.  The pitch comes with it, so the cone `Sight.Scan` tests is the same
    /// line the seeker's re-acquisition is centred on.</summary>
    public sealed class StareColumns : RoundColumns
    {
        public float[] gaze = null!, cmd = null!, eye = null!;
        public float[] rate = null!, fov = null!, reach = null!, resolve = null!;
        public float[] mem = null!;
        public byte[] state = null!, stare = null!;

        private static readonly string[] stare_names = Components.Cat(
            Components.Cat(names, "tgt_mem", "stare_ok"), Components.OPTIC_COMPS);

        public static readonly string[] OnStare = stare_names;

        public StareColumns(Group g) : base(g) { }

        public override string[] Names => stare_names;

        protected override void bind(Group g)
        {
            base.bind(g);
            gaze = g.f("gaze"); cmd = g.f("gaze_cmd"); eye = g.f("gaze_eye");
            rate = g.f("gaze_rate"); fov = g.f("gaze_fov"); reach = g.f("gaze_reach");
            resolve = g.f("gaze_resolve"); state = g.u8("gaze_state");
            mem = g.f("tgt_mem"); stare = g.u8("stare_ok");
        }
    }

    public static class SeekerStare
    {
        public static void run(World world, float dt)
        {
            var e = world.ecs;
            foreach (var g in e.groups(StareColumns.OnStare))
            {
                var c = new StareColumns(g);
                for (int i = 0; i < c.n; i++)
                {
                    if (!flying(c.hit_t[i])) continue;
                    // a walked memory is a point to stare at: the cone the seeker's
                    // re-acquisition is centred on is this line, lock or no lock
                    if (c.stare[i] == 0) continue;
                    var eye = v3(c.eye, i);
                    var at = v3(c.mem, i);
                    var (yaw, pitch) = MathUtil.angles_to(at.x - eye.x, at.y - eye.y,
                                                          at.z - eye.z);
                    c.cmd[i * 2] = yaw;
                    c.cmd[i * 2 + 1] = pitch;
                    c.state[i] = GazeState.seeker_stare;
                }
            }
        }
    }
}
