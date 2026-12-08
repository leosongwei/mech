// The loitering munition's flight: a rigid body, its autopilot, and four steps of both
// per tick.
//
// The other three winged kinds are point masses (`Systems/Flights/Airframe.cs`): the
// guidance says which way it wants the lift to point and the airframe points it there
// within the tick, so the wing's normal is whatever was asked for and the seven stages
// are one arithmetic chain over one accumulator.  This round is an aeroplane.  Its wing
// points where its attitude points, its attitude is a state that only the moments can
// turn, and the moments are made by air flowing over three surfaces an autopilot is
// holding.  Every force on it is therefore a *consequence* of the last step's attitude,
// and the two angles that matter - how far the nose is above the flow, how far it is
// off to one side - are not stored anywhere: they are read off the attitude and the
// velocity every step (`AirData.measure`).
//
// One step, in order, each stage reading what the one above it wrote:
//
//   measure         attitude + velocity -> the flow in body axes (no column: a local)
//   pilot           the demand and the flow -> `control`, the three deflections
//   aerodynamics    the flow, the deflections, the rate -> `torque`, `acceleration`
//   thrust          the governor -> +X (the nose) into `acceleration`
//   gravity         -Y into `acceleration`
//   rigid_body      torque -> `body_rate`
//   attitude        body_rate -> `attitude`
//   integrate       `acceleration` -> `vel` -> `pos`, and the leg it covered
//
// The five force stages all read the attitude the step began with, and the two motion
// stages are what move it: one sum of forces per step, spent once, which is the same
// discipline the point-mass airframe keeps with `acc`.
//
// Four steps a tick, because the closed-loop rate constant at 90 m/s is 0.023 s and one
// step of 1/30 s would integrate it at dt/tau = 1.4 (`Defs.MUNITION_SUBSTEPS`).  The
// steps are inside the row loop rather than outside it: nothing in this pass reads
// another round, so a round's four steps cost the same whatever else is in the air.
//
// What this round no longer shares with the others is its columns, and that is how it
// stays out of them (see `Components.MUNITION_COMPS`): no `a_dir`, no `a_want`, no
// `acc`, so `AoA`, `Lift`, `Drag`, `Thrust` and `Integrate` match no archetype of it.
// It keeps `Airflow`'s two columns out of its set too and derives what it needs, which
// is why nothing here reads `vhat` or `q`.

namespace Mech.Server.Systems;

public static partial class Flights
{
    /// <summary>A munition's columns: the round's own, the point it circles, and the whole
    /// body frame.
    ///
    /// Dates the two accumulators (`torque`, `acceleration`) as one step's sum should:
    /// `aerodynamics` writes them, `rigid_body` and `integrate` are their only readers,
    /// and every step overwrites rather than adds, so a step cannot inherit the one
    /// before it.</summary>
    public sealed class BodyColumns : RoundColumns
    {
        public float[] attitude = null!, body_rate = null!, control = null!;
        public float[] torque = null!, acceleration = null!, demand = null!;

        private static readonly string[] body_names = Components.Cat(
            names, "orbit", "orbit_act", "attitude", "body_rate", "control", "torque",
            "acceleration", "demand");

        public static readonly string[] OnMunition = Components.Cat(body_names, "drone");

        public BodyColumns(Group g) : base(g) { }

        public override string[] Names => body_names;

        protected override void bind(Group g)
        {
            base.bind(g);
            attitude = g.f("attitude"); body_rate = g.f("body_rate");
            control = g.f("control"); torque = g.f("torque");
            acceleration = g.f("acceleration"); demand = g.f("demand");
        }

        public Quat attitude_at(int i) => Quat.at(attitude, i);
        public void set_attitude(int i, Quat q) => q.store(attitude, i);
        public Vec3 body_rate_at(int i) => v3(body_rate, i);
        public void set_body_rate(int i, Vec3 w) => set3(body_rate, i, w);
        public Vec3 control_at(int i) => v3(control, i);
        public void set_control(int i, Vec3 u) => set3(control, i, u);
        public Vec3 torque_at(int i) => v3(torque, i);
        public void set_torque(int i, Vec3 m) => set3(torque, i, m);
        public Vec3 acceleration_at(int i) => v3(acceleration, i);
        public void set_acceleration(int i, Vec3 a) => set3(acceleration, i, a);
        public void add_acceleration(int i, Vec3 a) => add3(acceleration, i, a);
        public Vec3 demand_at(int i) => v3(demand, i);
        public void set_demand(int i, Vec3 a) => set3(demand, i, a);
    }

    /// <summary>The bank an attitude is wearing, in radians about the flight path and
    /// positive with the right wing down: zero is the wing level, +-pi is a wing on its
    /// back.  This is the one number a snapshot has to carry for the client to draw a
    /// rolling round, and the one the harness reads to measure the roll.
    ///
    /// It is not the round's own pitch or yaw: those are the attitude's, and the client
    /// draws them from the flight path (`frontend/src/scene/projectile.js`).  What the
    /// flight path cannot tell a client is which way up the wing is.</summary>
    internal static float bank_of(Quat q, Vec3 vhat)
    {
        var up = q.rotate(Quat.UP);
        up = up - vhat * up.dot(vhat);
        var level = new Vec3(0f, 1f, 0f) - vhat * vhat.y;
        return MathF.Atan2(up.dot(vhat.cross(level)), up.dot(level));
    }

    public static class Body
    {
        public static void run(World world, float dt)
        {
            float step = dt / Defs.MUNITION_SUBSTEPS;
            var e = world.ecs;
            foreach (var g in e.groups(BodyColumns.OnMunition))
            {
                var c = new BodyColumns(g);
                foreach (var r in c)
                {
                    for (int s = 0; s < Defs.MUNITION_SUBSTEPS; s++)
                    {
                        if (!flying(r.hit_t)) break;   // a contact this step ends it
                        substep(world, c, r, step);
                    }
                }
            }
        }

        private static void substep(World world, BodyColumns c, RoundRow r, float dt)
        {
            var wd = Defs.WEAPONS[r.wid];
            var def = Defs.MUNITION_AIRFRAME;
            var air = AirData.measure(c.attitude_at(r.index), r.vel);

            pilot(c, r, def, air);
            aerodynamics(c, r, def, wd, air);
            thrust(c, r, wd, air);
            gravity(c, r);
            rigid_body(c, r, def, dt);
            attitude(c, r, dt);
            integrate(world, c, r, wd, dt);
        }

        /// <summary>The surfaces: what the autopilot is holding them at, from the demand
        /// and the flow.
        ///
        /// The demand arrives in the units every guidance law already speaks - a
        /// world-frame acceleration - and is read in the one plane a wing can pull in:
        /// the plane square to the flow, through its two axes, the most vertical one and
        /// the side.  That projection gives the bank (the direction of the demand's own
        /// lateral share) and the pull (its magnitude), and those two are the whole of
        /// what a bank-to-turn aeroplane does: roll until the wing points at the demand,
        /// then pull as hard as the demand asks.
        ///
        /// The pull is spent as an angle of attack, which is the only way a wing makes
        /// lift, and the angle is clamped between `MUNITION_ALPHA_FLOOR` and
        /// `MUNITION_ALPHA_LIMIT` of the stall.  That clamp *is* the load-factor envelope:
        /// `q S CL(ceiling) / m g` is the pull available at this speed, so a slow round
        /// under-turns and sags rather than rolling onto its back, and the height channel
        /// answers it.
        ///
        /// Three rates come out of it, about the three body axes:
        ///
        ///   * roll, on the bank error - the one loop that makes the round bank into a
        ///     turn and come out level;
        ///   * pitch, on the angle-of-attack error - the elevator;
        ///   * yaw, on the side-slip, to hold the nose into the flow.  This one is slow on
        ///     purpose.  The fin is already weathercocking the nose onto the flow
        ///     (`yaw_stability`), and a tight loop here would fly the sideslip out as fast
        ///     as it appeared - which is the one thing this airframe is supposed to show.
        ///
        /// The deflections are then the moment those rates need, less the moment the air
        /// is already making, over the moment one unit of deflection makes.  That
        /// inversion is what makes the loop's timing a stated number (`RATE_TIME`)
        /// instead of a gain to be found: a round with no airspeed has no
        /// `control_power`, so it saturates, and a round at 90 m/s asks for a sliver of a
        /// deflection to do the same job.</summary>
        private static void pilot(BodyColumns c, RoundRow r, AirframeDef def, in AirData air)
        {
            int i = r.index;
            var attitude = c.attitude_at(i);
            var rate = c.body_rate_at(i);
            var velocity = r.vel;
            var vhat = velocity.len > 1e-3f ? velocity.unit : attitude.rotate(Quat.FWD);

            // the demand, square to the flow, in the wing's own plane
            var demand = c.demand_at(i);
            var want = demand - vhat * demand.dot(vhat);
            var up_plane = new Vec3(0f, 1f, 0f) - vhat * vhat.y;
            if (up_plane.len2 < 1e-6f) up_plane = attitude.rotate(Quat.UP);
            up_plane = up_plane.unit;
            var side_plane = vhat.cross(up_plane);

            float n_up = want.dot(up_plane) / Flight.GRAVITY;    // in g
            float n_side = want.dot(side_plane) / Flight.GRAVITY;

            // The bank that points the wing at the demand, and the pull that answers it.
            //
            // A wing makes lift in one direction - its own normal - and the bank is where
            // that points.  What it *cannot* do is point downwards in any useful way: a
            // demand that wants to lose height faster than the weight is taking the round
            // down is answered by unloading the wing, not by rolling it onto its back.  So
            // the bank is read from the demand's vertical share floored at nothing, held to
            // the airframe's cap, and what the wing then pulls is the demand's own
            // projection on the direction it ended up pointing.  A demand inside the cap
            // gets exactly itself; one that asks for a steeper bank than the cap allows
            // gets all the vertical it can and as much lateral as the cap leaves - which
            // is what a bank-limited aeroplane does, and the reason the height channel
            // survives a turn it cannot finish.
            float bank_now = bank_of(attitude, vhat);
            float bank_cmd = 0f;
            if (MathF.Abs(n_side) > 1e-4f || n_up > 1e-4f)
                bank_cmd = MathF.Atan2(n_side, MathF.Max(n_up, 0f));
            // the steepest bank the airframe will hold.  A dive is read off the demand's
            // own vertical share rather than off a phase: a round that wants to sink is a
            // round allowed to go flat, and one holding the band is not
            float bank_limit = want.y < 0f ? Defs.DRONE_BANK_DIVE : Defs.DRONE_BANK_MAX;
            bank_cmd = MathUtil.clamp(bank_cmd, -bank_limit, bank_limit);

            // the pull, spent as the angle of attack that makes it
            float pull = MathF.Max(0f, n_up * MathF.Cos(bank_cmd) + n_side * MathF.Sin(bank_cmd));
            float lift_scale = MathF.Max(air.dynamic_pressure * def.wing_area, 1e-9f);
            float cl_cmd = pull * mass_of(r) * Flight.GRAVITY / lift_scale;
            float alpha_cmd = MathUtil.clamp(cl_cmd / def.lift_slope,
                                             Defs.MUNITION_ALPHA_FLOOR,
                                             def.angle_stall * Defs.MUNITION_ALPHA_LIMIT);

            float roll_rate = MathUtil.clamp(Defs.MUNITION_BANK_GAIN
                                             * MathUtil.wrap_pi(bank_cmd - bank_now),
                                             -Defs.MUNITION_ROLL_RATE, Defs.MUNITION_ROLL_RATE);

            // The path is turning under the airframe, and the two angles are measured
            // against the path: a banked round whose course is curving has to pitch and
            // yaw *with* it to keep the same angle of attack and the same side-slip, or
            // the errors it chases are the ones the turn is creating.  The rate the path
            // is turning at is the *total* acceleration's share square to it over the
            // speed - `v` rotates toward `a` at `|a_perp| / v` - and the total is the
            // demand less the weight it was written to cancel: the demand is a specific
            // force, and gravity is not part of what turns the path.
            var total = demand - new Vec3(0f, Flight.GRAVITY, 0f);
            var accel_normal = total - vhat * total.dot(vhat);
            var path_rate = vhat.cross(accel_normal) / MathF.Max(velocity.len, 1f);
            float pitch_ff = path_rate.dot(attitude.rotate(Quat.RIGHT));
            float yaw_ff = path_rate.dot(attitude.rotate(Quat.UP));

            float pitch_rate = MathUtil.clamp(pitch_ff + Defs.MUNITION_ALPHA_GAIN
                                              * (alpha_cmd - air.angle_of_attack),
                                              -Defs.MUNITION_PITCH_RATE, Defs.MUNITION_PITCH_RATE);
            float yaw_rate = MathUtil.clamp(yaw_ff - Defs.MUNITION_BETA_GAIN * air.side_slip,
                                            -Defs.MUNITION_YAW_RATE, Defs.MUNITION_YAW_RATE);

            // the moment those rates need, less the one the air is already making
            var inertia = def.inertia;
            var needed = new Vec3(
                inertia.x * (roll_rate - rate.x) / Defs.MUNITION_RATE_TIME,
                inertia.y * (yaw_rate - rate.y) / Defs.MUNITION_RATE_TIME,
                inertia.z * (pitch_rate - rate.z) / Defs.MUNITION_RATE_TIME)
                - Aero.natural_moment(def, air, rate);
            var power = Aero.control_power(def, air);
            c.set_control(i, new Vec3(
                power.x > 1e-9f ? MathUtil.clamp(needed.x / power.x, -1f, 1f) : 0f,
                power.y > 1e-9f ? MathUtil.clamp(needed.y / power.y, -1f, 1f) : 0f,
                power.z > 1e-9f ? MathUtil.clamp(needed.z / power.z, -1f, 1f) : 0f));
        }

        /// <summary>The air's answer: the moment it makes about each axis, and the
        /// acceleration the four forces add up to.</summary>
        private static void aerodynamics(BodyColumns c, RoundRow r, AirframeDef def,
                                         WeaponDef wd, in AirData air)
        {
            int i = r.index;
            var control = c.control_at(i);
            var rate = c.body_rate_at(i);
            c.set_torque(i, Aero.moment(def, air, rate, control));
            c.set_acceleration(i, Aero.force_acceleration(
                def, wd.mass, c.attitude_at(i), r.vel, air, throttle(wd, air.speed)));
        }

        /// <summary>The rate follows the moment: `w += M/I dt` about each axis.  An
        /// explicit step, at a quarter of a tick, which is what the substep count is
        /// sized for.</summary>
        private static void rigid_body(BodyColumns c, RoundRow r, AirframeDef def, float dt)
        {
            int i = r.index;
            var torque = c.torque_at(i);
            var inertia = def.inertia;
            var rate = c.body_rate_at(i) + new Vec3(torque.x / inertia.x,
                                                    torque.y / inertia.y,
                                                    torque.z / inertia.z) * dt;
            c.set_body_rate(i, rate);
        }

        /// <summary>The orientation follows the rate.  The step is exact for a rate held
        /// over it - `attitude * axis_angle(w, |w| dt)` - so a fast roll does not lose
        /// angle to the step size, and the round-off is taken out each time because a
        /// quaternion is multiplied 120 times a second for five minutes.</summary>
        private static void attitude(BodyColumns c, RoundRow r, float dt)
        {
            int i = r.index;
            var rate = c.body_rate_at(i);
            float spin = rate.len;
            if (spin < 1e-6f) return;
            c.set_attitude(i, (c.attitude_at(i) * Quat.axis_angle(rate, spin * dt)).unit);
        }

        /// <summary>The motor that never goes out: a throttle on the speed error, pushing
        /// along the nose.  Pulled up into a climb, gravity takes the speed first, the
        /// error opens the throttle, and the excess thrust over the level-flight
        /// requirement is what climbs.
        ///
        /// Thrust acts along +X, so at a high angle of attack it carries a share of the
        /// lift as well - which is what a nose-mounted motor does.</summary>
        private static void thrust(BodyColumns c, RoundRow r, WeaponDef wd, in AirData air)
        {
            if (air.speed >= wd.maxvel) return;      // the structure's ceiling
            float push = wd.thrust * throttle(wd, air.speed);
            if (push <= 0f) return;
            c.add_acceleration(r.index,
                               c.attitude_at(r.index).rotate(Quat.FWD) * push);
        }

        /// <summary>The throttle the governor is holding, from the speed error alone.
        /// `MUNITION_TRIM_THROTTLE` is the opening that balances the drag at
        /// `DRONE_CRUISE`.</summary>
        private static float throttle(WeaponDef wd, float speed)
            => MathUtil.clamp(Defs.MUNITION_TRIM_THROTTLE
                              + Defs.MUNITION_THROTTLE_GAIN * (Defs.DRONE_CRUISE - speed),
                              0f, 1f);

        private static void gravity(BodyColumns c, RoundRow r)
            => c.add_acceleration(r.index, new Vec3(0f, -Flight.GRAVITY, 0f));

        /// <summary>The one stage that spends the sum: the velocity, the structure's
        /// speed ceiling, and the leg it covered - published for `FirstHit` at a quarter
        /// of a tick, which is the finest leg any round on the field flies.</summary>
        private static void integrate(World world, BodyColumns c, RoundRow r, WeaponDef wd,
                                      float dt)
        {
            var p0 = r.pos;
            var v = r.vel + c.acceleration_at(r.index) * dt;
            float speed = v.len;
            if (speed > wd.maxvel) v = v * (wd.maxvel / speed);
            _move(world, r, p0, v, dt);
        }

        private static float mass_of(RoundRow r) => Defs.WEAPONS[r.wid].mass;
    }
}
