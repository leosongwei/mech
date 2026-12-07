using Microsoft.Extensions.Logging;

// The loitering munition: one round that searches for its own target, the governed
// motor that keeps it in the air while it does, and the only aileron on the field.
//
// Three stages, because they answer three questions that do not touch.  `Loiter` is
// the guidance: where this round wants its lift to point, and where it looks.
// `Thrust.Commanded` is the motor: how far open it is.  `Roll` (its own file,
// `Systems/Flights/Roll.cs`) is the aileron: what the wing is actually doing about
// what it was asked.  Everything else in the flight block is the airframe the other
// three winged rounds already fly - airflow, angle of attack, lift, drag, gravity and
// the one integration - and none of it changes for this kind: what a munition is, is
// the columns it owns (`orbit`, `orbit_act`, `att`) and the tag it carries (`drone`).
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
// What every one of those writes is the same pair the airframe reads: `a_dir` and
// `a_want`, a lift the wing is asked for - already read in the plane the wing can
// pull in, because a wing's lift is square to the airflow and this one has to roll
// before it can point it anywhere (`_wing`).  Where the round is, how fast it is going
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

                        // What the wing is asked for.  A wing's lift is square to the
                        // airflow, so a demand is read in the plane the wing can pull in:
                        // its own normal, which the ailerons roll to, and the coefficient
                        // the tail's elevator pulls with.  The two are commanded apart -
                        // the front surfaces roll, the rear surface pitches - so one
                        // `a_want` still says how hard to pull however the bank is coming
                        // round; what the roll stage changes is only the direction
                        // (`Systems/Flights/Roll.cs`).
                        var (wing, mag) = _wing(want, vhat, lift_max, dive);
                        set3(c.adir, r.index, wing);
                        c.awant[r.index] = mag;
                    }
                }
            }

            /// <summary>The wing's share of the demand: a direction square to the flight
            /// path, and a magnitude the airframe can make at this speed.
            ///
            /// A wing's lift is square to the airflow, so what it can answer is the
            /// demand's own projection onto that plane - the rest of the demand is along
            /// the path, where the motor and the drag are the forces that matter.  That
            /// projection is read in the two directions the plane holds: `<c>n_up</c>`,
            /// the most vertical direction in it, and `<c>side</c>`, square to the path
            /// and to it.  The angle between them is the bank, and the bank is the one
            /// number this stage has to get right, because every metre a second of turn
            /// is bought with lift that is no longer pointing up.
            ///
            /// So the height channel is paid first and the turn is capped, twice over:
            ///
            ///   * by the pull the wing has left once the height is paid -
            ///     `sqrt(lift_max^2 - up^2)`.  A round slow enough that the wing only
            ///     just holds it up has no lateral pull at all, and flies straight with
            ///     its wing square to the path until the motor gives it its speed back.
            ///     Asking such a round to turn instead rolls the whole wing flat, which
            ///     buys no turn either (the wing is short of the weight, not of lift)
            ///     and loses the height it had;
            ///   * by the steepest bank the motor can hold, `DRONE_BANK_MAX`.  Past it
            ///     the induced drag of the turn outruns the thrust and the round bleeds
            ///     the speed that made the turn possible - the same collapse from the
            ///     other end, which is why the cap is stated in bank rather than in
            ///     m/s^2: a demand that is the same number at every speed is a steeper
            ///     bank at a slow one.
            ///
            /// Between those two, the law is as gentle as the airframe: the demand may
            /// be as large as it likes - a heading error of half a turn asks for thirty
            /// times what the wing can pull - and what comes back is one sustainable bank
            /// and no more.
            ///
            /// The terminal dive is read by the same rule with a wider cap
            /// (`DRONE_BANK_DIVE`), because its vertical part is the lift the dive line
            /// needs rather than the weight, and the line itself is PN's lateral command.
            /// Uncapped there, that was the one place the wing went flat: `c` falls to
            /// nothing as the profile is met, the lateral demand is left on its own, the
            /// bank runs to ninety degrees and the round stops flying the line it was
            /// aiming down - a dive that became a fall.
            ///
            /// The two halves of this come apart in the airframe: the direction is the
            /// ailerons' business (`Systems/Flights/Roll.cs`), the magnitude is the tail's
            /// elevator and is spent the tick it is asked for.</summary>
            private static (Vec3 wing, float mag) _wing(Vec3 want, Vec3 vhat,
                                                        float lift_max, bool dive)
            {
                // the two directions the wing can pull in, and the demand between them
                var up_in = new Vec3(0f, 1f, 0f) - vhat * vhat.y;
                float up_frac = up_in.len;              // the path's horizontal share
                var n_up = up_frac > 1e-3f ? up_in / up_frac : new Vec3(1f, 0f, 0f);
                var side = vhat.cross(n_up);            // unit, and square to both
                var w = want - vhat * want.dot(vhat);
                // A round comes down by unloading its wing, never by pushing it over: the
                // vertical demand is read as "at least nothing", so a profile that wants
                // to sink takes the lift away and lets gravity fly the descent, and the
                // wing is never asked to point below the horizon
                float c = MathF.Max(w.dot(n_up), 0f);
                // the bank: what the wing has left after the height is paid, and the
                // steepest the motor can hold - the smaller of the two
                float spare = MathF.Sqrt(MathF.Max(lift_max * lift_max - c * c, 0f));
                float cap = MathF.Min(spare, c * MathF.Tan(dive ? Defs.DRONE_BANK_DIVE
                                                                : Defs.DRONE_BANK_MAX));
                float lat = MathUtil.clamp(w.dot(side), -cap, cap);
                float t = MathF.Sqrt(c * c + lat * lat);
                if (t < 1e-6f) return (Vec3.zero, 0f);
                return ((n_up * c + side * lat) / t, MathF.Min(t, lift_max));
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
            /// added as vectors and then read in the wing's own plane by `_wing`: what
            /// comes back is a direction the ailerons roll to and a pull the tail's
            /// elevator spends.</summary>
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
