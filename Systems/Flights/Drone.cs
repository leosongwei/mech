using Microsoft.Extensions.Logging;

// The loitering munition: one round that searches for its own target, and the
// governed motor that keeps it in the air while it does.
//
// Two stages, because they answer two questions that do not touch.  `Loiter` is the
// guidance: what this round wants to fly at, and where it looks.  `Thrust.Commanded`
// is the motor: how far open it is.  Everything else in the flight block is the
// airframe the other three winged rounds already fly - airflow, angle of attack,
// lift, drag, gravity and the one integration - and none of it changes for this
// kind: what a munition is, is the columns it owns (`orbit`, `orbit_act`) and the tag
// it carries (`drone`).
//
// The law has no phase variable.  Four behaviours are read off the state every tick:
//
//   * no lock      the search.  The optical axis is `DRONE_LOOK_DOWN` below the
//                  horizon and swings `DRONE_SCAN` either side of the *current*
//                  heading on a triangle wave of the round's own age, so the ground
//                  it sweeps keeps up with the ground it has covered
//                  (`docs/plans/drone.md` §3.3) and the phase is one number.
//   * no lock      fly to the point it circles - `orbit_act`, the point it was told
//                  pushed aside by its neighbours (`Systems/Spacing.cs`) - or round it
//                  once inside `DRONE_ORBIT_R`: the distance to that point is the whole
//                  criterion, not a stored mode.
//   * lock, far    pure pursuit of the point the seeker believes in, holding the
//                  height band.
//   * lock, close  true proportional navigation inside `pn_r`, three-quarters of a
//                  kilometre above the ground and falling: no terrain following, the
//                  dive is the whole point of being here.
//
// What every one of those writes is the same pair the airframe reads: `a_dir` and
// `a_want`, a lift the wing is asked for.  Where the round is, how fast it is going
// and how high it is are all consequences of that, three stages later.

namespace Mech.Server.Systems;

public static partial class Flights
{
    private static readonly ILogger log = MechLog.get("mech.munition");

    // The guidance's gains, in the place `Guidance.Top` keeps its own (`K_H`,
    // `K_P`): what belongs to the law lives on the law, and what belongs to the
    // airframe lives in `Defs`.
    private const float K_TURN = 3.0f;    // 1/s, heading error -> demand
    private const float K_AGL = 0.15f;    // 1/s^2, height error -> acceleration
    private const float K_VY = 0.70f;     // 1/s, climb rate -> damping (2*sqrt(K_AGL))
    private const float CLIMB_MAX = 10.0f;   // m/s^2 the height channel may ask for
    private const float U_TRIM = 0.66f;   // throttle that holds the cruise
    private const float K_U = 0.15f;      // throttle per m/s of speed deficit
    // ground track per metre of height still to be lost: the dive opens at a line no
    // shallower than 1 in 1.5 (34 degrees), where the law it switches to can fly it
    private const float DIVE_LEAD = 1.5f;
    private const float K_DIVE = 1.0f;    // 1/s, sink-rate deficit -> demand

    /// <summary>A loitering round's columns: the round's own, plus the point it circles
    /// (told and actual), the hull the seeker has taken, and the demand the law writes.
    /// `OnDrone` is the query, so the other four kinds pay nothing for this
    /// stage.</summary>
    public sealed class DroneColumns : RoundColumns
    {
        public float[] orbit = null!, act = null!;
        public int[] tgt = null!;
        public float[] mem = null!;
        public byte[] stare = null!;
        public float[] adir = null!, awant = null!, tvel = null!;

        private static readonly string[] drone_names =
            Components.Cat(names, "orbit", "orbit_act", "target", "tgt_mem", "tgt_vel",
                           "stare_ok", "a_dir", "a_want");
        public static readonly string[] OnDrone = Components.Cat(drone_names, "drone");

        public DroneColumns(Group g) : base(g) { }

        public override string[] Names => drone_names;

        protected override void bind(Group g)
        {
            base.bind(g);
            orbit = g.f("orbit"); act = g.f("orbit_act");
            tgt = g.i("target"); tvel = g.f("tgt_vel");
            mem = g.f("tgt_mem"); stare = g.u8("stare_ok");
            adir = g.f("a_dir"); awant = g.f("a_want");
        }

        /// <summary>The point this round was told to circle.</summary>
        public Vec3 orbit_at(int i) => new(orbit[i * 3], orbit[i * 3 + 1], orbit[i * 3 + 2]);

        /// <summary>The point it really circles: `orbit` after the side's other rounds
        /// have pushed it aside.  The guidance law reads this row, never `orbit`.</summary>
        public Vec3 act_at(int i) => new(act[i * 3], act[i * 3 + 1], act[i * 3 + 2]);

        /// <summary>The velocity the stare point walks at, row `i`.</summary>
        public Vec3 tvel_at(int i) => new(tvel[i * 3], tvel[i * 3 + 1], tvel[i * 3 + 2]);

        /// <summary>The point it stares at, or null for a round that has none.</summary>
        public Vec3? stare_at(int i) => stare[i] != 0
            ? new Vec3(mem[i * 3], mem[i * 3 + 1], mem[i * 3 + 2]) : null;
    }

    public static partial class Guidance
    {
        public static class Loiter
        {
            public static void run(World world, float dt)
            {
                var e = world.ecs;
                foreach (var g in e.groups(DroneColumns.OnDrone))
                {
                    var c = new DroneColumns(g);
                    foreach (var r in c)
                    {
                        if (!flying(r.hit_t)) continue;
                        var wd = Defs.WEAPONS[r.wid];
                        var p0 = r.pos;
                        var vel = r.vel;
                        float speed = vel.len;
                        var vhat = speed > 1e-3f ? vel / speed : new Vec3(1f, 0f, 0f);
                        // `Expire` has already counted this tick's second
                        float age = r.age - dt;

                        // ---- what it is looking at, and for --------------------
                        // settled a stage earlier (`Systems/Seeker.cs`).  A round with
                        // a lock dives on what the seeker stares at; a round without one
                        // has nothing to dive on and searches - the memory it may still
                        // be walking is not flown, because searching is what this kind
                        // does when it has lost its hull (`docs/plans/drone.md` §4.7)
                        Vec3? spot = c.tgt[r.index] >= 0 ? c.stare_at(r.index) : null;

                        // ---- what it wants ------------------------------------
                        // The dive does not start at a fixed distance.  `pn_r` knows
                        // nothing about how high the round is or where it is pointed, and
                        // two geometries have to be paid before the dive is worth
                        // entering: the ground track still to be turned through, at the
                        // radius the wing can hold at this speed, and the height still to
                        // be lost.  Begun inside the turn, the round arrives over its hull
                        // at two hundred metres with the dive lit - and the dive has no
                        // height channel, so nothing brings it down.
                        var want = Vec3.zero;
                        float q = 0.5f * Flight.RHO * speed * speed;
                        float lift_max = lift_accel(wd, q, wd.cl_max);
                        float window = wd.pn_r;
                        if (spot is not null)
                        {
                            float turn_r = speed * speed / MathF.Max(lift_max, 1e-3f);
                            float bearing = _bearing_error(p0, vhat, spot.Value);
                            float agl = MathF.Max(p0.y - spot.Value.y, 0f);
                            window = MathF.Max(window, turn_r * bearing + agl * DIVE_LEAD);
                        }
                        bool dive = spot is not null && _plan(p0, spot.Value) <= window;
                        if (dive)
                        {
                            // the terminal dive: the same law the top attack flies
                            // inside its own `pn_r`, and no height channel at all.  The
                            // weight goes in with it, so that what is left of gravity
                            // *after the projection below* is only the part that would
                            // curve the flight path - taken out here, or the round
                            // over-dives and arrives in the dirt short of the hull
                            want = _pn_accel(p0, vel, spot!.Value, c.tvel_at(r.index),
                                             wd.pn_n)
                                   + new Vec3(0f, Flight.GRAVITY
                                                  - _descent(p0, vhat, speed, spot.Value),
                                              0f);
                        }
                        else
                        {
                            want = _cruise(world, p0, vel, spot, c.act_at(r.index), wd);
                        }

                        // The wing answers a lift square to the flight path, capped by
                        // what the airframe can make at this speed.  What the cap is
                        // *spent* on depends on what the round is doing.  Cruising, the
                        // height channel is paid first and the turn gets the rest: a
                        // bank that eats the lift it needs to stay up spirals into the
                        // ground.  Diving, the whole demand is one turn onto the
                        // intercept - there is no height left to protect - so the cap
                        // scales the demand about its own size and the lateral pull it
                        // needs survives.  Giving the descent priority in the dive too
                        // was the whole of "it cannot hit a hull that is moving".
                        want = want - vhat * want.dot(vhat);
                        if (want.len > lift_max && !dive)
                        {
                            float budget = MathF.Sqrt(MathF.Max(0f, lift_max * lift_max
                                                                - want.y * want.y));
                            var flat = new Vec3(want.x, 0f, want.z);
                            float f = flat.len;
                            if (f > 1e-6f) flat = flat / f * MathF.Min(f, budget);
                            want = new Vec3(flat.x, want.y, flat.z);
                        }
                        float mag = MathF.Min(want.len, lift_max);
                        set3(c.adir, r.index, mag > 1e-6f ? want / want.len : Vec3.zero);
                        c.awant[r.index] = mag;
                        // Every guidance law has a shape it does not like, and this one
                        // is a round that pulls up when it has no business climbing: a
                        // demand that is both large and upward gets a line in the log,
                        // because from the ground it looks the same as a bug and there
                        // is no other place to see which branch asked for it
                        if (log.IsEnabled(LogLevel.Debug) && want.y > 0.5f * want.len
                            && mag > 12f)
                            log.LogDebug("munition {pid} pulling up: {climb:0.0} m/s2 "
                                         + "of {mag:0.0} at {agl:0} m AGL, {speed:0.0} m/s, "
                                         + "{branch}, {age:0.0} s in the air",
                                         r.eid, want.y, mag,
                                         p0.y - world.terrain.height_at(p0.x, p0.z), speed,
                                         dive ? "dive" : spot is null ? "search"
                                                                      : "cruise", age);
                    }
                }
            }

            /// <summary>The plan-view heading this round is flying at.</summary>
            private static float _heading(Vec3 vhat)
                => vhat.horiz > 1e-3f ? MathF.Atan2(vhat.z, vhat.x) : 0f;

            /// <summary>Plan-view distance: the height channel owns the vertical, so
            /// "how far to go" is measured on the map.</summary>
            private static float _plan(Vec3 a, Vec3 b)
                => MathF.Sqrt((a.x - b.x) * (a.x - b.x) + (a.z - b.z) * (a.z - b.z));

            /// <summary>How far round a circle the round still has to go: the angle
            /// between its ground track and the bearing to `aim`, 0 to pi.</summary>
            private static float _bearing_error(Vec3 p0, Vec3 vhat, Vec3 aim)
            {
                var flat = new Vec3(aim.x - p0.x, 0f, aim.z - p0.z);
                float d = flat.len;
                if (d < 1e-3f) return 0f;
                var want = flat / d;
                return MathF.Acos(MathUtil.clamp(vhat.x * want.x + vhat.z * want.z, -1f, 1f));
            }

            /// <summary>The descent the dive owes: the sink rate that arrives at the hull,
            /// less the sink rate the round has, times `K_DIVE`.  Positive asks the wing to
            /// put the round down.
            ///
            /// Proportional navigation owns the map in the dive and has nothing to say
            /// about the profile: a round already on a collision course flies straight, so
            /// a level round whose hull is below keeps its two hundred metres and passes
            /// over it, turn after turn, with the dive lit the whole way - the rate of
            /// change of the line is that law's whole command, and on the line there is
            /// nothing to close.  The rate the profile needs is `height / time-to-go`, and
            /// this is a first-order match on it, which is what keeps it from running away:
            /// a round that is sinking too fast asks for less, and one that has arrived
            /// asks for all the wing has.</summary>
            private static float _descent(Vec3 p0, Vec3 vhat, float speed, Vec3 aim)
            {
                float plan = _plan(p0, aim);
                if (plan < 1e-3f) return 0f;
                float horiz = MathF.Max(speed * MathF.Max(vhat.horiz, 1e-3f), 1f);
                float sink = MathF.Max(p0.y - aim.y, 0f) / MathF.Max(plan / horiz, 1e-3f);
                return Math.Clamp(K_DIVE * (sink + vhat.y * speed), -CLIMB_MAX, CLIMB_MAX);
            }

            /// <summary>The heading channel: the horizontal lift that closes this
            /// round's track error toward a plan-view direction, sized by
            /// `K_TURN · v · beta` - the same shape `Guidance.Top` turns its pure
            /// pursuit with.  `to_aim` is a point or a direction; only its plan-view
            /// part is read.</summary>
            private static Vec3 _turn(Vec3 vhat, float speed, Vec3 to_aim)
            {
                var flat = new Vec3(to_aim.x, 0f, to_aim.z);
                float d = flat.len;
                if (d < 1e-3f) return Vec3.zero;
                var want = flat / d;
                // The error is measured on the *ground track*, not on the flight path:
                // this is a horizontal manoeuvre, and a round that has just left the
                // tube at 42 degrees is already pointed where it is going.  Measured
                // three-dimensionally, that climb angle reads as forty degrees of
                // heading error, the turn spends the whole wing on a correction nobody
                // asked for, and the projection onto the flight path takes it out of the
                // height channel - which is why an unlocked launch used to climb at half
                // the rate of a locked one.
                var track = new Vec3(vhat.x, 0f, vhat.z);
                if (track.len < 1e-3f) return Vec3.zero;
                track = track.unit;
                float beta = MathF.Asin(MathF.Min(1f, track.cross(want).len));
                return _lift_dir(vhat, want) * (K_TURN * speed * beta);
            }

            /// <summary>Not diving: track the hull on the map (or round the circle it is
            /// already on) and hold the height band.
            ///
            /// The turn is the top attack's own heading channel - the lift direction
            /// that closes the error, sized by `K_TURN · v · beta` - and the height is
            /// `K_AGL` times the error against the ground 300 m ahead, which is what
            /// filters the 16 m facets and gives the climb time to happen
            /// (`docs/plans/drone.md` §3.5).  The two are added as vectors and the
            /// result is one demand: a banking round that is also climbing is exactly
            /// the vector sum of the two, and `lift_max` is what limits it.</summary>
            private static Vec3 _cruise(World world, Vec3 p0, Vec3 vel, Vec3? spot,
                                        Vec3 orbit, WeaponDef wd)
            {
                float speed = vel.len;
                var vhat = speed > 1e-3f ? vel / speed : new Vec3(1f, 0f, 0f);
                var a = Vec3.zero;
                bool circle = spot is null && _plan(p0, orbit) <= Defs.DRONE_ORBIT_R;
                if (spot is not null)
                {
                    // A hull it has taken, still far out: turn the ground track onto its
                    // bearing.  Proportional navigation cannot fly this leg, because its
                    // command is sized by the *closing rate*, and a round crossing its
                    // hull - which is what a loiter is whenever it is told to go anywhere -
                    // has almost none of one: the law then asks for a tenth of the turn the
                    // wing has, and the round circles at five hundred metres with the hull
                    // in plain sight until the battery ends.  The bearing turn has no such
                    // blind spot and costs a curve where a straight line would have done,
                    // which is the trade this leg makes: arriving is the whole job.
                    var flat = new Vec3(spot.Value.x - p0.x, 0f, spot.Value.z - p0.z);
                    a = _turn(vhat, speed, flat);
                }
                else if (circle)
                {
                    // A circle is followed as a tangent plus a radial correction: the
                    // track turns to run round the point, and the error on the radius
                    // bends it back onto the ring.  Aiming at the centre instead would
                    // be right only for a round already on the exact radius - one that
                    // drifted inside would be steered further in, through the middle
                    // and out the other side.
                    var to_c = new Vec3(p0.x - orbit.x, 0f, p0.z - orbit.z);
                    float d = to_c.len;
                    if (d > 1e-3f)
                    {
                        var rhat = to_c / d;                        // centre -> round
                        var turn = new Vec3(-rhat.z, 0f, rhat.x);   // a quarter turn on
                        // outside the ring: pull in; inside: pull out; on it: no radial
                        // term at all, and the track is the circle's own tangent
                        float off = MathUtil.clamp((d - Defs.DRONE_ORBIT_R)
                                                   / Defs.DRONE_ORBIT_R, -1f, 1f);
                        a = _turn(vhat, speed, turn - rhat * off);
                    }
                }
                else
                {
                    // at the point it was told to circle, level: a stationary point is
                    // a straight line, and pursuit of one costs nothing
                    a = _turn(vhat, speed, orbit - p0);
                }
                // the height channel: the ground it is about to fly over, plus the band
                var hdir = new Vec3(vhat.x, 0f, vhat.z);
                float hn = hdir.len;
                hdir = hn > 1e-3f ? hdir / hn : new Vec3(1f, 0f, 0f);
                float ground = world.terrain.height_at(p0.x + hdir.x * Defs.DRONE_LOOK_AHEAD,
                                                       p0.z + hdir.z * Defs.DRONE_LOOK_AHEAD);
                float err = ground + Defs.DRONE_AGL - p0.y;
                // Level flight is the weight, and the height channel is a spring with
                // no damping of its own: a round launched from the ground would swing
                // through the band and back for as long as its battery lasted.  `K_VY`
                // takes the climb rate out, at twice the square root of `K_AGL` - the
                // gain that leaves the band in one approach instead of three.
                //
                // The spring is capped, and the cap is what makes the launch work: a
                // round that has just left the tube is two metres off the ground with
                // two hundred to go, so the proportional term asks for thirty metres a
                // second squared and the wing answers with everything it has - which
                // rotates the flight path past the climb the motor can hold and the
                // round arrives over its band late and low.  At `CLIMB_MAX` the demand
                // is still more than the 8 m/s^2 that climbs at the airframe's best
                // rate (`docs/plans/drone.md` §3.5), and the band is reached in the
                // sixteen seconds the design page budgets for it.
                float climb = Math.Clamp(K_AGL * err, -CLIMB_MAX, CLIMB_MAX);

                return new Vec3(a.x, a.y + Flight.GRAVITY + climb - K_VY * vhat.y * speed, a.z);
            }
        }
    }

    public static partial class Thrust
    {
        /// <summary>The motor that never goes out: the governor the loitering
        /// munition flies behind, and the reason its `ignite` and `burn` are both
        /// zero - `Thrust` above asks "is the window open", and this round has no
        /// window to open.
        ///
        /// One line of control and one multiplication.  The throttle answers the
        /// *speed error*, not the climb: pulled up into a climb, gravity takes the
        /// speed first, the error opens the throttle, and the excess thrust over the
        /// level-flight requirement is what climbs.  `U_TRIM` is the 0.66 that holds
        /// 41.7 m/s and `K_U` the gain that puts the motor against the stop inside
        /// five metres a second (`docs/plans/drone.md` §3.5).</summary>
        public static class Commanded
        {
            public static void run(World world, float dt)
            {
                foreach (var g in world.ecs.groups(ThrustColumns.OnDrone))
                {
                    var c = new ThrustColumns(g);
                    for (int i = 0; i < c.n; i++)
                    {
                        if (!flying(c.hit_t[i])) continue;
                        var wd = Defs.WEAPONS[c.wid[i]];
                        float speed = v3(c.vel, i).len;
                        if (speed >= wd.maxvel) continue;   // the structure's ceiling
                        float u = U_TRIM + K_U * (Defs.DRONE_CRUISE - speed);
                        if (u <= 0f) continue;
                        if (u > 1f) u = 1f;
                        add3(c.acc, i, v3(c.nose, i) * (wd.thrust * u));
                    }
                }
            }
        }
    }
}
