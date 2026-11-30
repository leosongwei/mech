namespace Mech.Server.Systems;

/// <summary>The shared optical picture, as two tables (`Core/Link.cs`): vehicles report
/// hostile armour and guided rounds inside a 4 km, 80-degree forward cone, guided rounds
/// report the hull they hold, and every reader asks the table.
///
/// Three kinds of row, one lifetime:
///
///   * **a hull a vehicle is looking at** - written here, every tick it stays in the cone
///     and in sight.  The observer's own radar strength and its bearing rule are what
///     decide, so the side's picture of a round is never better than the best machine in
///     it;
///   * **a hull a guided round is holding** - written from `Systems/Seeker.cs` as the
///     round refreshes its stare point (`report`).  Traffic out only: a round never reads
///     the table to find something;
///   * **a round in the air** - written here from the vehicles' receivers and wiped at
///     the top of the next tick, because a placement is a statement about *now*.
///
/// A row is dropped `LIFE` ticks after its last report, so a report that stops being
/// renewed (the round lost its lock, the observer turned away) fades on its own.  Hull
/// rows keep their last place and velocity: what the side knows is where the contact
/// *was*, and that is what a munition is sent to or sent at.
///
/// `Datalink` is the only writer of the tables except the round reports above, and every
/// consumer asks through `known` / `missile_known` or through `Visibility.source`.</summary>
public static class Datalink
{
    public const float RANGE = 4000f;
    public const float CONE = Defs.BEAM_CONE;
    /// <summary>How many ticks a row survives without a report: one report plus the lag
    /// of a stage that writes it after the AI block has read the picture, and the slack
    /// of a receiver whose look is intermittent.</summary>
    public const int LIFE = 4;

    public static LinkTable table(World world, int faction) => world.links[faction];

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var side in world.links) prune(world, side);

        int[] ids = Array.Empty<int>();
        float[] points = Array.Empty<float>();
        var observers = e.query("datalink");
        var targets = e.query("datalink");
        var targetSet = new HashSet<int>(targets);
        var pos = e.fv("pos");
        var faction = e.uv("faction");
        foreach (int observer in observers)
        {
            if (!e.is_alive(observer)) continue;
            int mine = faction[observer];
            var link = world.links[mine];
            float yaw = _yaw(e, observer);
            var (eye, _, _) = Weapons.aim_of(world, observer);
            var (ci, cj) = world.grid.cell_of(eye.x, eye.z);
            int n = world.grid.box_into(ci, cj, (int)(RANGE * world.grid.inv) + 1,
                                        ref ids, ref points);
            for (int k = 0; k < n; k++)
            {
                int target = ids[k];
                if (target == observer || !targetSet.Contains(target) || faction[target] == mine
                    || !e.is_alive(target)) continue;
                var row = link.get(target);
                if (row is not null && row.eye == world.tick) continue;
                var p = new Vec3(points[k * 3], points[k * 3 + 1], points[k * 3 + 2]);
                float dx = p.x - eye.x, dy = p.y - eye.y, dz = p.z - eye.z;
                if (dx * dx + dy * dy + dz * dz > RANGE * RANGE) continue;
                if (!in_cone(yaw, dx, dz)) continue;
                var td = Defs.UNIT_DEFS[e.uv("etype")[target]];
                var at = new Vec3(p.x, p.y + td.height * 0.5f, p.z);
                if (!Sight.clear(world, eye, at)) continue;
                link.write(target, faction[target], _kind(e, target), p,
                           e.fv("vel").get3(target), world.tick, eye: true);
            }
        }

        var projectiles = world.projectiles();
        foreach (int observer in observers)
        {
            if (!e.is_alive(observer)) continue;
            int mine = faction[observer];
            var link = world.links[mine];
            float yaw = _yaw(e, observer);
            var (eye, _, _) = Weapons.aim_of(world, observer);
            // the observer's own receiver: what its radar can *place* is what the
            // rest of the side gets to place, so the side's picture of a round is
            // never better than the best machine in it
            float strength = Defs.UNIT_DEFS[e.uv("etype")[observer]].radar_strength;
            var ovel = e.has(observer, "vel") ? e.fv("vel").get3(observer) : Vec3.zero;
            foreach (int pid in projectiles)
            {
                if (!e.is_alive(pid) || faction[pid] == mine) continue;
                int kind = e.uv("proj_kind")[pid];
                // every round with a motor and an airframe is worth sharing with the
                // rest of the side: the rocket pod's, the beam rider's, the top
                // attack's and the loitering munition's.  A bullet is not - it is a
                // tracer that is gone before a report could be passed on
                if (kind != Defs.PROJ_ROCKET && kind != Defs.PROJ_SACLOS
                    && kind != Defs.PROJ_TOP && kind != Defs.PROJ_DRONE) continue;
                if (link.has(pid)) continue;
                var p = pos.get3(pid);
                float dx = p.x - eye.x, dy = p.y - eye.y, dz = p.z - eye.z;
                if (dx * dx + dy * dy + dz * dz > RANGE * RANGE) continue;
                if (!in_cone(yaw, dx, dz)) continue;
                if (!Sight.clear(world, eye, p)) continue;
                if (_placed(e, ovel, strength, eye, p, pid))
                    link.write(pid, faction[pid], LinkKind.missile, p,
                               e.fv("vel").get3(pid), world.tick, eye: true);
            }
        }
    }

    /// <summary>The heading this observer looks along: a round's head, a wheeled hull's
    /// turret, or a machine's own sight.</summary>
    private static float _yaw(ECS e, int observer) =>
        e.has(observer, "gaze") ? e.fv("gaze").get(observer, 0)
            : e.has(observer, "vehicle") ? e.fv("turret_yaw")[observer]
                                         : e.fv("sight_yaw")[observer];

    /// <summary>A row's kind comes off the hull's own tags: a wheeled hull is a vehicle,
    /// anything else that observes and is observed is a machine.</summary>
    private static LinkKind _kind(ECS e, int target) =>
        e.has(target, "vehicle") ? LinkKind.vehicle : LinkKind.mech;

    /// <summary>Does this observer's radar hold a solution on that round: bearing,
    /// slant range and closing speed, i.e. a position and a velocity vector.
    ///
    /// The same law the pilot's own warning receiver answers (`d^2 &lt;= K * v_closing`,
    /// `Defs.radar_k`) and the same one the crew's interceptor fires on, so "a friend
    /// has detected it" means exactly what "I have detected it" means.  Two machines
    /// seeing a round through a cone is a shadow; a solution is a target.
    /// </summary>
    private static bool _placed(ECS e, Vec3 ovel, float strength, Vec3 eye,
                                Vec3 p, int pid)
    {
        if (strength <= 0f) return false;
        var rcs = Defs.WEAPONS[e.uv("proj_wid")[pid]].rcs;
        var vel = e.fv("vel").get3(pid);
        float rx = p.x - eye.x, ry = p.y - eye.y, rz = p.z - eye.z;
        float vr = (vel.x - ovel.x) * rx + (vel.y - ovel.y) * ry + (vel.z - ovel.z) * rz;
        float d = MathF.Sqrt(rx * rx + ry * ry + rz * rz);
        float vc = -vr / MathF.Max(d, 1e-3f);
        if (vc > Defs.RADAR_V_REF) vc = Defs.RADAR_V_REF;   // the echo saturates
        return d * d <= Defs.radar_k(strength, rcs) * vc;
    }

    private static bool in_cone(float yaw, float dx, float dz) =>
        MathF.Abs(MathUtil.wrap_pi(MathF.Atan2(dz, dx) - yaw)) <= CONE;

    /// <summary>Is this hull in the faction's current picture: a vehicle's own
    /// observation, or a guided round's sighting of the last few ticks.  One table, two
    /// sources of observation, and a consumer does not need to know which of them saw
    /// it.</summary>
    public static bool known(World world, int faction, int target) =>
        faction >= 0 && faction < world.links.Length && world.links[faction].has(target);

    /// <summary>A guided round is looking at this hull right now: the report carries the
    /// hull's place and velocity, so a contact nobody's optics have touched this tick
    /// still has a track on it.  The round renews the row every tick it holds the hull,
    /// so the row ages out by itself the moment the look stops.</summary>
    public static void report(World world, int faction, int target)
    {
        if (target < 0 || faction < 0 || faction >= world.links.Length) return;
        var e = world.ecs;
        if (!e.is_alive(target) || !e.has(target, "vel")) return;
        world.links[faction].write(target, e.uv("faction")[target], _kind(e, target),
                                   e.fv("pos").get3(target), e.fv("vel").get3(target),
                                   world.tick, eye: false);
    }

    /// <summary>Forget the rows nothing witnesses any more, and every round: a missile
    /// row is a placement about *now* and is written again by this tick's receivers.
    ///
    /// A hull row lives while one of its two witnesses does - a vehicle looking at it
    /// this tick, or a round reporting it within `LIFE`.</summary>
    private static void prune(World world, LinkTable link)
    {
        if (link.rows.Count == 0) return;
        var e = world.ecs;
        _dead.Clear();
        foreach (var (eid, row) in link.rows)
        {
            if (row.kind == LinkKind.missile || !e.is_alive(eid)
                || (row.eye < world.tick
                    && (row.look < 0 || world.tick - row.look > LIFE))) _dead.Add(eid);
        }
        foreach (int eid in _dead) link.forget(eid);
    }

    private static readonly List<int> _dead = new();

    public static bool missile_known(World world, int faction, int projectile) =>
        faction >= 0 && faction < world.links.Length
        && world.links[faction].get(projectile) is { kind: LinkKind.missile };
}
