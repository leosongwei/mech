// The munition's airframe, measured before anything is flown: what it needs to hold
// itself up at three speeds, how fast each of its modes settles, and how much of its
// envelope the surfaces can actually spend.
//
// The other flight checks measure a result - where a round landed, how high it held,
// what it hit.  This one measures the aeroplane, because those readings are unreadable
// without it: a round that sags out of its band is asking a question this table answers
// ("is 41.7 m/s inside the envelope at all?") and one that oscillates is asking another
// ("is the fastest mode still short of the step?").
//
// Three tables, all of them closed form, and then one short flight:
//
//   trim       the lift coefficient, the angle of attack, the drag and the throttle that
//              balance the weight at 20, 41.7 and 90 m/s.  A wing loading of 37.5 kg/m²
//              wants CL 0.35 at the cruise, and the angle that makes it is what the
//              autopilot holds in level flight.
//   modes      the roll, pitch and yaw time constants and the Dutch roll, each at the
//              three speeds, with `dt/tau` at `MUNITION_SUBSTEPS`: a mode faster than
//              the step is a mode this airframe cannot have.
//   authority  the steady rate at full deflection on each channel, and the load factor
//              the wing has at each speed - the envelope the guidance is flying inside.
//   level      thirty seconds of a round told to hold a level acceleration: the drift in
//              speed and height that the tables above predict.
//
// Every row is a statement about `Defs.MUNITION_AIRFRAME` and nothing else, which is why
// the check can be read as the airframe's specification rather than as a test result.

namespace Mech.Server.Harness;

public static class AeroCheck
{
    private const float DT = 1f / 30f;
    private const float G = Flight.GRAVITY;

    private static readonly AirframeDef D = Defs.MUNITION_AIRFRAME;
    private static readonly WeaponDef WD = Defs.WEAPONS[Defs.WID_LOITER];
    private static readonly float Mass = WD.mass;

    private static readonly float[] SPEEDS = { 20f, Defs.DRONE_CRUISE, 90f };

    public static int run()
    {
        int bad = 0;
        trim(ref bad);
        modes(ref bad);
        authority(ref bad);
        flight(ref bad);
        return bad;
    }

    // ---------------------------------------------------------------- trim
    private static float LiftScale(float speed)
        => 0.5f * Flight.RHO * speed * speed * D.wing_area;

    /// <summary>The lift coefficient a given load factor needs at this speed.</summary>
    private static float LiftCoefficient(float speed, float load) => load * Mass * G / LiftScale(speed);

    private static float DragAcceleration(float speed, float cl, float beta)
        => LiftScale(speed) * Aero.drag_coefficient(D, cl, beta) / Mass;

    private static void trim(ref int bad)
    {
        Console.WriteLine("== the airframe: what holds it up, and at what angle ==");
        Console.WriteLine("speed  CL     alpha   CD     drag     throttle  ceiling");
        foreach (float v in SPEEDS)
        {
            float cl = LiftCoefficient(v, 1f);
            float alpha = cl / D.lift_slope;
            float cd = Aero.drag_coefficient(D, cl, 0f);
            float drag = DragAcceleration(v, cl, 0f);
            float throttle = drag / WD.thrust;
            float n = LiftScale(v) * D.lift_ceiling / (Mass * G);
            Console.WriteLine($"{v,5:0.0}  {cl,5:0.000}  {Deg(alpha),5:0.0}°  {cd,5:0.000}"
                              + $"  {drag,6:0.00}  {throttle,8:0.00}  {n,6:0.00} g");
            if (alpha > D.angle_stall && v > Defs.DRONE_CRUISE)
            {
                Console.WriteLine($"        the wing cannot hold this round up at {v:0.0} m/s");
                bad++;
            }
        }
        float stall_speed = MathF.Sqrt(2f * Mass * G / (Flight.RHO * D.wing_area * D.lift_ceiling));
        Console.WriteLine($"stalls at {stall_speed:0.0} m/s, the cruise is {Defs.DRONE_CRUISE:0.0}, "
                          + $"the tube is {WD.vel:0.0} and the ceiling {WD.maxvel:0.0}");
        Console.WriteLine($"stall at {Deg(D.angle_stall),0:0.0}°, the autopilot stops at "
                          + $"{Deg(D.angle_stall * Defs.MUNITION_ALPHA_LIMIT):0.0}° "
                          + $"(CL {D.lift_ceiling * Defs.MUNITION_ALPHA_LIMIT:0.00}), "
                          + $"floor {Deg(Defs.MUNITION_ALPHA_FLOOR):0.0}°");
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- modes
    /// <summary>The time each mode takes to settle, from the coefficients alone: a
    /// damping derivative is a rate of decay and the inertia is what it has to turn.
    ///
    /// `dt/tau` is the number this table exists for.  An explicit step integrates a
    /// first-order mode faithfully while it is well under one, oscillates near one and
    /// diverges past two; four substeps is `MUNITION_SUBSTEPS` and the last column says
    /// whether that is enough at the fastest speed the round can reach.</summary>
    private static void modes(ref int bad)
    {
        float dt = DT / Defs.MUNITION_SUBSTEPS;
        Console.WriteLine("== the modes, and whether the step can hold them ==");
        Console.WriteLine("speed  roll tau  pitch tau  pitch omega  yaw tau  dutch omega  "
                          + "dutch zeta  dt/tau");
        foreach (float v in SPEEDS)
        {
            float q = 0.5f * Flight.RHO * v * v;
            float scale = q * D.wing_area;
            float b2 = D.span * D.span / (2f * v);
            float c2 = D.chord * D.chord / (2f * v);

            float roll_damp = scale * b2 * -D.roll_damping;        // N·m per rad/s
            float pitch_damp = scale * c2 * -D.pitch_damping;
            float yaw_damp = scale * b2 * -D.yaw_damping;

            float roll_tau = D.inertia.x / roll_damp;
            float pitch_tau = D.inertia.z / pitch_damp;
            float yaw_tau = D.inertia.y / yaw_damp;
            float pitch_w = MathF.Sqrt(scale * D.chord * -D.pitch_stability / D.inertia.z);
            float dutch_w = MathF.Sqrt(scale * D.span * -D.yaw_stability / D.inertia.y);
            float dutch_z = yaw_damp / (2f * D.inertia.y * MathF.Max(dutch_w, 1e-3f));

            float worst = MathF.Max(dt / roll_tau, dt / pitch_tau);
            Console.WriteLine($"{v,5:0.0}  {roll_tau,8:0.000}  {pitch_tau,9:0.000}  "
                              + $"{pitch_w,11:0.0}  {yaw_tau,7:0.00}  {dutch_w,11:0.0}  "
                              + $"{dutch_z,10:0.00}  {worst,6:0.00}");
            if (worst > 0.5f)
            {
                Console.WriteLine($"        the step is too long for the mode at {v:0.0} m/s");
                bad++;
            }
        }
        Console.WriteLine($"{Defs.MUNITION_SUBSTEPS} substeps of {dt * 1000f:0.0} ms, "
                          + $"rate loop closed in {Defs.MUNITION_RATE_TIME:0.00} s");
        Console.WriteLine();
    }

    // ------------------------------------------------------------ authority
    /// <summary>What full deflection buys, steady state: the rate at which the moment
    /// from the surface balances the damping, and the angular acceleration that starts
    /// it.  This is the envelope the autopilot's caps are set inside.</summary>
    private static void authority(ref int bad)
    {
        Console.WriteLine("== full deflection: the steady rate, and the pull ==");
        Console.WriteLine("speed  roll     pitch    yaw      roll acc  pitch acc  load");
        foreach (float v in SPEEDS)
        {
            float q = 0.5f * Flight.RHO * v * v;
            float scale = q * D.wing_area;
            float h = D.span / (2f * v);
            float k = D.chord / (2f * v);

            float roll = scale * D.span * D.roll_control / (scale * D.span * h * -D.roll_damping);
            float pitch = scale * D.chord * D.pitch_control / (scale * D.chord * k * -D.pitch_damping);
            float yaw = scale * D.span * D.yaw_control / (scale * D.span * h * -D.yaw_damping);
            float roll_acc = scale * D.span * D.roll_control / D.inertia.x;
            float pitch_acc = scale * D.chord * D.pitch_control / D.inertia.z;
            float load = LiftScale(v) * (D.lift_slope * D.angle_stall
                                         * Defs.MUNITION_ALPHA_LIMIT) / (Mass * G);

            Console.WriteLine($"{v,5:0.0}  {Deg(roll),5:0}°/s  {Deg(pitch),5:0}°/s  "
                              + $"{Deg(yaw),5:0}°/s  {roll_acc,7:0.0}  {pitch_acc,9:0.0}  "
                              + $"{load,5:0.00} g");
        }
        Console.WriteLine($"caps: roll {Deg(Defs.MUNITION_ROLL_RATE):0}°/s, "
                          + $"pitch {Deg(Defs.MUNITION_PITCH_RATE):0}°/s, "
                          + $"yaw {Deg(Defs.MUNITION_YAW_RATE):0}°/s, "
                          + $"bank {Deg(Defs.DRONE_BANK_MAX):0}° ({Deg(Defs.DRONE_BANK_DIVE):0}° in a dive)");
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- flight
    /// <summary>Three rounds, thirty seconds each, with the guidance law taken out of the
    /// world and the demand written by this check: level, a two-g pull, and a banked
    /// turn.  What the rows report is the autopilot answering one ask and the airframe
    /// answering the autopilot - no law, no seeker, no target.
    ///
    /// A demand is a world-frame acceleration, so each of the three is one line: level
    /// is one g up, the pull is two, and the turn is the one g a level turn needs with
    /// its vertical share taken out of the bank - `(0, g cos phi, g sin phi)`, which is
    /// a bank of `phi` held while the round comes round.
    ///
    /// The numbers that matter are the trajectory's, not the attitude's: whether the
    /// speed survives, how far the round climbs or sinks, and how much side-slip the
    /// turn costs it - a wing banked without a rudder to follow slips, and the fin
    /// catches it, which is the whole of what this model added.</summary>
    private static void flight(ref int bad)
    {
        Level(ref bad);
        Fly("a two-g pull, from the cruise", 8f,
            _ => new Vec3(0f, 2f * G, 0f), ref bad);
        // the lateral share of a level turn is square to the heading, so the demand turns
        // with the round: a fixed world vector would be a command to fly one particular
        // compass direction and the bank would fall away as the heading left it
        Fly($"a {Deg(Defs.DRONE_BANK_MAX):0}-degree banked turn", 20f,
            v =>
            {
                float phi = Defs.DRONE_BANK_MAX;
                var right = new Vec3(-MathF.Sin(MathF.Atan2(v.z, v.x)), 0f,
                                     MathF.Cos(MathF.Atan2(v.z, v.x)));
                return new Vec3(0f, 1.30f * G * MathF.Cos(phi), 0f)
                       + right * (1.30f * G * MathF.Sin(phi));
            }, ref bad);
    }

    private static void Level(ref int bad)
        => Fly("level flight: what the governor settles on", 30f,
               _ => new Vec3(0f, G, 0f), ref bad);

    /// <summary>One round, one constant demand, and a row a second.</summary>
    private static void Fly(string label, float seconds, Func<Vec3, Vec3> demand, ref int bad)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        world.systems.Remove(Mech.Server.Systems.Flights.Guidance.Loiter.run);

        var start = new Vec3(2000f, world.terrain.height_at(2000f, 1500f) + 200f, 1500f);
        var launch = new Vec3(Defs.DRONE_CRUISE, 0f, 0f);
        int round = Check.Round(world, -1, Defs.FACTION_BLUE, Defs.WID_LOITER,
                                Defs.PROJ_DRONE, start, launch, WD.life, -1);

        Console.WriteLine($"== {label} ==");
        Console.WriteLine("  s   speed   alpha   beta  height   climb   bank  heading  control");
        float min_h = start.y, max_h = start.y, min_v = launch.len, max_v = launch.len;
        float heading0 = 0f;
        int rows = 0;
        for (int t = 0; t * DT < seconds; t++)
        {
            var p0 = State(world, round, out bool alive);
            if (!alive) break;
            world.ecs.fv("demand").set3(round, demand(Velocity(world, round)));
            world.update(DT);
            var p1 = State(world, round, out alive);
            if (!alive) break;
            var v1 = Velocity(world, round);
            min_h = MathF.Min(min_h, p1.y); max_h = MathF.Max(max_h, p1.y);
            min_v = MathF.Min(min_v, v1.len); max_v = MathF.Max(max_v, v1.len);
            if (t == 0) heading0 = MathF.Atan2(v1.z, v1.x);
            if (t % 30 == 29 && rows < 8)
            {
                var air = AirData.measure(Attitude(world, round), v1);
                float heading = MathF.Atan2(v1.z, v1.x);
                Console.WriteLine($"{t * DT,5:0}  {air.speed,6:0.0}  {Deg(air.angle_of_attack),6:0.0}°"
                                  + $"  {Deg(air.side_slip),5:0.0}°  {p1.y - start.y,6:0.0}  "
                                  + $"{v1.y,6:0.0}  {Deg(Bank(world, round)),4:0}°  "
                                  + $"{Deg(MathUtil.wrap_pi(heading - heading0)),7:0}°  "
                                  + Control(world, round));
                rows++;
            }
        }
        Console.WriteLine($"speed {min_v:0.0}-{max_v:0.0} m/s, height {min_h - start.y:0}"
                          + $" to {max_h - start.y:0} m");
        Console.WriteLine();
    }

    // ---------------------------------------------------------------- reading
    private static Vec3 State(World world, int round, out bool alive)
    {
        var e = world.ecs;
        alive = e.is_alive(round);
        if (!alive) return Vec3.zero;
        var a = e.arch_of(round)!;
        int row = e.row_of(round);
        var p = a.f("pos");
        return new Vec3(p[row * 3], p[row * 3 + 1], p[row * 3 + 2]);
    }

    private static Vec3 Velocity(World world, int round)
    {
        var a = world.ecs.arch_of(round)!;
        int row = world.ecs.row_of(round);
        var v = a.f("vel");
        return new Vec3(v[row * 3], v[row * 3 + 1], v[row * 3 + 2]);
    }

    private static Quat Attitude(World world, int round)
        => Quat.at(world.ecs.arch_of(round)!.f("attitude"), world.ecs.row_of(round));

    private static float Bank(World world, int round)
    {
        var v = Velocity(world, round);
        float s = v.len;
        return s > 1e-3f ? Mech.Server.Systems.Flights.bank_of(Attitude(world, round), v / s) : 0f;
    }

    private static string Control(World world, int round)
    {
        var a = world.ecs.arch_of(round)!;
        int row = world.ecs.row_of(round);
        var u = a.f("control");
        return $"{u[row * 3],5:0.00} {u[row * 3 + 1],5:0.00} {u[row * 3 + 2],5:0.00}";
    }

    private static float Deg(float rad) => rad * 180f / MathF.PI;
}
