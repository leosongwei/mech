using Microsoft.Extensions.Logging;

// The loitering munition's law: where it wants to be flown, and where it looks.
//
// One stage.  `Loiter` writes `demand` - a world-frame acceleration it wants the
// airframe to be making - and `Systems/Flights/Body.cs` is everything that happens
// between that ask and the round's next metre: an autopilot reads it into three
// deflections, the air reads those into forces and moments, the moments turn the
// attitude, and the attitude decides which way the wing points the next time the law
// asks.  Where the round is, how fast it is going and how high it is are all
// consequences of that, three stages and one autopilot later.
//
// The law has no phase variable.  Three behaviours are read off the state every tick:
//
//   * no lock      the search.  The optical axis is `DRONE_LOOK_DOWN` below the
//                  horizon and swings `DRONE_SCAN` either side of the *current*
//                  heading on a triangle wave of the round's own age, so the ground
//                  it sweeps keeps up with the ground it has covered, and the phase
//                  is one number.
//   * no lock      the circle it holds - `orbit_act`, the point it was told pushed
//                  aside by its neighbours (`Systems/Spacing.cs`) - flown as a tangent
//                  minus the radius error: one law from the far approach to the ring,
//                  never switching on the radius.
//   * lock, far    pure pursuit of the point the seeker believes in, holding the
//                  height band.
//   * lock, close  true proportional navigation inside `pn_r`, three-quarters of a
//                  kilometre above the ground and falling: no terrain following, the
//                  dive is the whole point of being here.
//
// What comes out of all four is one acceleration, and the law does not know - and does
// not need to know - that the airframe answers it by rolling, pulling and dragging its
// way round instead of by pointing its lift wherever it likes.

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
        public float[] tvel = null!, demand = null!;

        private static readonly string[] drone_names =
            Components.Cat(names, "orbit", "orbit_act", "target", "tgt_mem", "tgt_vel",
                           "stare_ok", "demand");
        public static readonly string[] OnDrone = Components.Cat(drone_names, "drone");

        public DroneColumns(Group g) : base(g) { }

        public override string[] Names => drone_names;

        protected override void bind(Group g)
        {
            base.bind(g);
            orbit = g.f("orbit"); act = g.f("orbit_act");
            tgt = g.i("target"); tvel = g.f("tgt_vel");
            mem = g.f("tgt_mem"); stare = g.u8("stare_ok");
            demand = g.f("demand");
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
                        var def = Defs.MUNITION_AIRFRAME;
                        float q = 0.5f * Flight.RHO * speed * speed;
                        // the pull the wing has at this speed, as an acceleration: the
                        // angle the autopilot will hold, in the only units the law needs
                        float lift_max = q * def.wing_area * def.lift_ceiling
                                         / MathF.Max(wd.mass, 1e-6f);
                        float window = wd.pn_r;
                        if (spot is not null)
                        {
                            float turn_r = speed * speed / MathF.Max(lift_max, 1e-3f);
                            float bearing = _bearing_error(p0, vhat, spot.Value);
                            float agl = MathF.Max(p0.y - spot.Value.y, 0f);
                            // the ground the dive needs is `DIVE_LEAD` per metre of height -
                            // plus the ground the hull takes while the round descends it, and
                            // that is the closing rate over this round's own ground speed.  A
                            // hull driving at the round halves the time left, so the dive has
                            // to open twice as far out: opened at the stationary hull's
                            // distance, the round cannot come down in the time it has (free
                            // fall is 6.4 s for 200 m; the line leaves 5.7) and it passes
                            // twenty metres over the deck with the dive lit the whole way
                            var (own, closing) = _closing(p0, vel, spot.Value, c.tvel_at(r.index));
                            float lead = agl * DIVE_LEAD * MathF.Max(closing / MathF.Max(own, 1f), 1f);
                            window = MathF.Max(window, turn_r * bearing + lead);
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
                                                  - _descent(p0, vel, spot.Value,
                                                             c.tvel_at(r.index)),
                                              0f);
                        }
                        else
                        {
                            want = _cruise(world, p0, vel, spot, c.act_at(r.index), wd);
                        }

                        // What the wing is asked for is the demand itself, unread: whether
                        // the airframe can answer it, and how much of its wing it has to
                        // roll to try, is the autopilot's business (`Systems/Flights/Body.cs`).
                        // The law's own guarantee is that the pull it asks for is one the
                        // wing holds at this speed - which is what `lift_max` is for above,
                        // where the dive window is sized.
                        set3(c.demand, r.index, want);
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
            /// asks for all the wing has.
            ///
            /// **The time to go is the *line's*, not this round's.**  The ground distance
            /// closes at the round's own ground speed *less* the hull's component along the
            /// line, which is the same closing rate proportional navigation sizes itself by.
            /// Read as the round's own speed, a hull driving at it halves the time left and
            /// therefore doubles the sink rate the profile needs: the round dives at half
            /// the angle, arrives two hundred metres up and passes over.  That was the whole
            /// of "the dive misses a hull that is coming at us" - 35 m short, all of it
            /// vertical.</summary>
            private static float _descent(Vec3 p0, Vec3 vel, Vec3 aim, Vec3 aim_vel)
            {
                var (own, closing) = _closing(p0, vel, aim, aim_vel);
                float plan = _plan(p0, aim);
                if (plan < 1e-3f) return 0f;
                float togo = plan / MathF.Max(closing, 1f);
                float sink = MathF.Max(p0.y - aim.y, 0f) / MathF.Max(togo, 1e-3f);
                return Math.Clamp(K_DIVE * (sink + vel.y), -CLIMB_MAX, CLIMB_MAX);
            }

            /// <summary>The plan-view rate this round covers ground toward `aim`, and the
            /// rate the *gap* shrinks - the same closing rate proportional navigation sizes
            /// itself by.  A hull driving at the round makes the second larger than the
            /// first; one running away makes it smaller, and a floor keeps the dive from
            /// waiting forever on a hull that is outrunning it.</summary>
            private static (float own, float closing) _closing(Vec3 p0, Vec3 vel, Vec3 aim,
                                                               Vec3 aim_vel)
            {
                var flat = new Vec3(aim.x - p0.x, 0f, aim.z - p0.z);
                float plan = flat.len;
                if (plan < 1e-3f) return (0f, 1f);
                var line = flat / plan;
                float own = vel.x * line.x + vel.z * line.z;
                float closing = (vel.x - aim_vel.x) * line.x + (vel.z - aim_vel.z) * line.z;
                return (own, closing);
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
                // tube at 30 degrees is already pointed where it is going.  Measured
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

            /// <summary>Not diving: track the hull on the map (or hold the ring it circles)
            /// and hold the height band.
            ///
            /// The turn is the top attack's own heading channel - the lift direction
            /// that closes the error, sized by `K_TURN · v · beta` - and the height is
            /// `K_AGL` times the error against the ground 300 m ahead, which is what
            /// filters the 16 m facets and gives the climb time to happen.  The two are
            /// added as vectors: one acceleration in world axes, which the autopilot
            /// reads into a bank and a pull.</summary>
            private static Vec3 _cruise(World world, Vec3 p0, Vec3 vel, Vec3? spot,
                                        Vec3 orbit, WeaponDef wd)
            {
                float speed = vel.len;
                var vhat = speed > 1e-3f ? vel / speed : new Vec3(1f, 0f, 0f);
                var a = Vec3.zero;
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
                else
                {
                    // The point it circles: the tangent, bent by how far it is from the
                    // ring - outward inside it, inward outside, and at the point itself
                    // aimed at outright.  One law, because a law that switched between
                    // "fly to the point" and "run round it" switched on the radius, and a
                    // wing that has to roll cannot answer a demand that jumps.  Aiming at
                    // the centre on the ring would be right only for a round already on
                    // the exact radius: one that drifted inside would be steered further
                    // in, through the middle and out the other side, which is what the
                    // radial term is for.
                    var to_c = new Vec3(p0.x - orbit.x, 0f, p0.z - orbit.z);
                    float d = to_c.len;
                    if (d > 1e-3f)
                    {
                        var rhat = to_c / d;                        // centre -> round
                        var turn = new Vec3(-rhat.z, 0f, rhat.x);   // a quarter turn on
                        float off = (d - Defs.DRONE_ORBIT_R) / Defs.DRONE_ORBIT_R;
                        a = _turn(vhat, speed, turn - rhat * off);
                    }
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
}
