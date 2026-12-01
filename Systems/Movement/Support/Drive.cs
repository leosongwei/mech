// The crew's intent, read by the machine: which point to steer at, and the legs
// that walk a hull towards it.
//
// A crew says *where* (`nav_route`, or `nav_x` / `nav_z`) and *how fast*
// (`nav_speed`); it says nothing about how a chassis gets there.  This file is the
// one translation every driver shares - route cursor, next way point, and the fan
// a walking hull tries when the step ahead of it is blocked - and the wheeled
// driver takes it from there with its own steering.

namespace Mech.Server.Systems.Movement;

public static class Drive
{
    /// <summary>How close a walking hull wants to come to its way point before it
    /// counts as reached (`nav` step, metres).  A way point that stands beside a
    /// house allows less (`Nav.add`): the figure here is the lookahead of a hull on
    /// the open lane, where the line past a way point is the line to it.</summary>
    public const float LEGS_ARRIVE = 55.0f;

    // the fan a walking hull tries when the step ahead of it is blocked: straight
    // out to the side first, then wider, and finally the way it came - the way out
    // of a court is usually the way in
    private static readonly float[] FAN =
        { 0.5f, -0.5f, 1.0f, -1.0f, 1.6f, -1.6f, 2.2f, -2.2f, MathF.PI };
    // m: the steps a fan bearing has to be clear for
    private static readonly float[] PROBE = { 0.8f, 2.0f, 4.0f };

    /// <summary>Whether a hull of radius `rad` standing at (x, z, y) can drive a
    /// few metres out along (dx, dz).
    ///
    /// Tested *along the first few metres*, not at one point in front: the
    /// integration moves one step at a time and refuses any step where the hull does
    /// not fit, so a fan that only looks 14 m out will happily steer through a house
    /// whose far side is open.  The climb is rise over the distance to the probe,
    /// against the same figure `Integrate.step` refuses a move on - a machine's
    /// `max_grad`, so the fan and the feet agree about what a wall is.</summary>
    private static bool clear_run(Terrain terrain, float x, float z, float y, float rad,
                                  float grad, float dx, float dz)
    {
        foreach (float step in PROBE)
        {
            float px = x + dx * step, pz = z + dz * step;
            if (terrain.blocked(px, pz) || terrain.blocked(px + rad, pz) ||
                terrain.blocked(px - rad, pz) || terrain.blocked(px, pz + rad) ||
                terrain.blocked(px, pz - rad))
                return false;
            if (terrain.trunk_blocked(px, pz, rad)) return false;
            if (terrain.height_at(px, pz) - y > grad * step + 0.02f) return false;
        }
        return true;
    }

    /// <summary>The point this hull is driving at, and the speed it may make.
    ///
    /// A route is followed with the cursor in `path_i`; a point (`nav_route` = -1)
    /// is steered at directly.  `radius` is the acceptance radius: way points
    /// inside it (or behind the hull, `Nav.passed`) are dropped, which is what lets
    /// a car carry speed into a corner and cut across the inside of it.</summary>
    public static void target(World world, MoveRow r, float radius, out float ax, out float az)
    {
        var route = Nav.get(world, r.nav_route);
        if (route is null)
        {
            ax = r.nav_x;
            az = r.nav_z;
            // a bare point is a way point too, and it has an acceptance radius: a
            // mission that waits for a point must not have to infer arrival from
            // "there is no route" (`Systems/AI/Nav/AiNavigate.cs`)
            float bx = ax - r.pos.x, bz = az - r.pos.z;
            if (bx * bx + bz * bz <= radius * radius)
                note(world, r, -1, 0, ax, az, skipped: false);
            return;
        }
        int was = r.path_i;
        r.path_i = Nav.advance(route, r.path_i, r.pos.x, r.pos.z, radius);
        if (r.path_i != was)
        {
            // the last point the cursor passed is the one that was reached - or
            // dropped: `Nav.advance` also steps over a point the hull has been
            // shoved past, and that is a route fact, not an arrival
            int k = Math.Min(r.path_i - 1, route.pts.Count - 1);
            var (wx, wz) = Nav.at(route, k);
            float d = MathUtil.dist2d(r.pos.x, r.pos.z, wx, wz);
            float rad = Nav.arrive(route, k) is float own ? MathF.Min(radius, own) : radius;
            note(world, r, r.nav_route, k, wx, wz, skipped: d > rad);
        }
        (ax, az) = Nav.at(route, r.path_i);
    }

    /// <summary>Record this tick's answer for the mission: the way point the driver
    /// really reached, which route it belongs to, and whether it was reached or only
    /// left behind.  The mission layer reads it and clears it
    /// (`Systems/AI/Nav/AiNavigate.cs`), so one arrival is consumed once.</summary>
    private static void note(World world, MoveRow r, int route, int leg,
                             float x, float z, bool skipped)
    {
        var e = world.ecs;
        e.iv("arr_route")[r.eid] = route;
        e.iv("arr_leg")[r.eid] = leg;
        e.fv("arr_x")[r.eid] = x;
        e.fv("arr_z")[r.eid] = z;
        e.uv("arr_skip")[r.eid] = skipped ? (byte)1 : (byte)0;
    }

    /// <summary>Walk a hull at its intent: the command is the direction to the way
    /// point at `nav_speed`, fanned out when the step ahead is blocked.
    ///
    /// A walking hull's machine is its legs, so the command *is* the velocity it
    /// will make - `Mech.run` puts the ramp and the leg alignment on top of it.</summary>
    public static void legs(World world, MoveRow r, float dt)
    {
        float speed = r.nav_speed;
        if (speed <= 0f)
        {
            r.vel_cmd = new Vec3(0f, 0f, 0f);
            return;
        }
        speed = MathF.Min(speed, Defs.UNIT_DEFS[r.etype].speed);
        target(world, r, LEGS_ARRIVE, out float ax, out float az);
        drive(world, r, ax, az, speed);
    }

    /// <summary>Walk a hull at a point it was already told to aim at.  The split from
    /// `legs` exists for the one caller that picks its own aim point -
    /// `Systems/Movement/Mech/CrewDrive.cs`, which weaves a crew's machine across the
    /// approach - so that the obstacle fan and the ground rules stay in one place.</summary>
    public static void drive(World world, MoveRow r, float ax, float az, float speed)
    {
        float px = r.pos.x, pz = r.pos.z;
        float dx = ax - px, dz = az - pz;
        float d = MathF.Sqrt(dx * dx + dz * dz);
        if (d < 1e-3f)
        {
            r.vel_cmd = new Vec3(0f, 0f, 0f);
            return;
        }
        dx /= d;
        dz /= d;
        // obstacle avoidance: fan out when the ground ahead is not clear for a
        // hull this size
        var terrain = world.terrain;
        float rad = Defs.UNIT_DEFS[r.etype].radius * 0.6f;
        float grad = Defs.max_gradient(r.etype);
        float y = r.pos.y;
        if (!clear_run(terrain, px, pz, y, rad, grad, dx, dz))
        {
            float bese = MathF.Atan2(dz, dx);
            // The escape is the *smallest course change* that clears, with the legs the
            // hull already has as the tie-break: the bearing it is already turning into
            // wins while it stays clear, so a hull that has to pass a house commits to
            // one side of it and walks that side.  A fixed list of bearings read in
            // order hands a hull between two clear ones the one that comes first, which
            // alternates every few ticks - and a ramp that reverses itself leaves the
            // hull grinding in place beside its own base for the rest of the battle.
            float swing_best = float.MaxValue;
            for (int k = 0; k < FAN.Length; k++)
            {
                float a = bese + FAN[k];
                float nx = MathF.Cos(a), nz = MathF.Sin(a);
                if (!clear_run(terrain, px, pz, y, rad, grad, nx, nz)) continue;
                float swing = MathF.Abs(MathUtil.wrap_pi(a - r.leg_yaw));
                if (swing >= swing_best) continue;
                swing_best = swing;
                dx = nx;
                dz = nz;
            }
        }
        r.vel_cmd = new Vec3(dx * speed, 0f, dz * speed);
    }
}
