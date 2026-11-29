using Mech.Server.Systems;

namespace Mech.Server.Systems;

/// <summary>The shared optical picture: vehicles report hostile armour and guided rounds
/// inside a 4 km, 80-degree forward cone.  One current bit and one last-seen tick are kept
/// per faction; Datalink is the only writer and consumers use `Visibility`.</summary>
public static class Datalink
{
    public const float RANGE = 4000f;
    public const float CONE = Defs.BEAM_CONE;

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var seen = e.query("link_seen");
        for (int k = 0; k < seen.Length; k++)
        {
            int id = seen[k];
            e.uv("link_seen").set(id, 0, 0);
            e.uv("link_seen").set(id, 1, 0);
        }
        world.linked_missiles[Defs.FACTION_RED].Clear();
        world.linked_missiles[Defs.FACTION_BLUE].Clear();
        prune(world);

        int[] ids = Array.Empty<int>();
        float[] points = Array.Empty<float>();
        var observers = e.query("datalink");
        var targets = e.query("datalink");
        var targetSet = new HashSet<int>(targets);
        var pos = e.fv("pos");
        var faction = e.uv("faction");
        var link = e.uv("link_seen");
        var last = e.iv("link_seen_tick");
        foreach (int observer in observers)
        {
            if (!e.is_alive(observer)) continue;
            int mine = faction[observer];
            float yaw = e.has(observer, "gaze") ? e.fv("gaze").get(observer, 0)
                          : e.has(observer, "vehicle") ? e.fv("turret_yaw")[observer]
                                                       : e.fv("sight_yaw")[observer];
            var (eye, _, _) = Weapons.aim_of(world, observer);
            var (ci, cj) = world.grid.cell_of(eye.x, eye.z);
            int n = world.grid.box_into(ci, cj, (int)(RANGE * world.grid.inv) + 1,
                                        ref ids, ref points);
            for (int k = 0; k < n; k++)
            {
                int target = ids[k];
                if (target == observer || !targetSet.Contains(target) || faction[target] == mine
                    || !e.is_alive(target) || link.get(target, mine) != 0) continue;
                var p = new Vec3(points[k * 3], points[k * 3 + 1], points[k * 3 + 2]);
                float dx = p.x - eye.x, dy = p.y - eye.y, dz = p.z - eye.z;
                if (dx * dx + dy * dy + dz * dz > RANGE * RANGE) continue;
                if (!in_cone(yaw, dx, dz)) continue;
                var td = Defs.UNIT_DEFS[e.uv("etype")[target]];
                var at = new Vec3(p.x, p.y + td.height * 0.5f, p.z);
                if (!Sight.clear(world, eye, at)) continue;
                link.set(target, mine, 1);
                last.set(target, mine, world.tick);
            }
        }

        var projectiles = world.projectiles();
        foreach (int observer in observers)
        {
            if (!e.is_alive(observer)) continue;
            int mine = faction[observer];
            float yaw = e.has(observer, "gaze") ? e.fv("gaze").get(observer, 0)
                          : e.has(observer, "vehicle") ? e.fv("turret_yaw")[observer]
                                                       : e.fv("sight_yaw")[observer];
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
                if (world.linked_missiles[mine].Contains(pid)) continue;
                var p = pos.get3(pid);
                float dx = p.x - eye.x, dy = p.y - eye.y, dz = p.z - eye.z;
                if (dx * dx + dy * dy + dz * dz > RANGE * RANGE) continue;
                if (!in_cone(yaw, dx, dz)) continue;
                if (!Sight.clear(world, eye, p)) continue;
                if (_placed(e, ovel, strength, eye, p, pid)) world.linked_missiles[mine].Add(pid);
            }
        }
    }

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
    /// observation, or a guided round's sighting of the last few ticks.
    ///
    /// The vehicles' half is rebuilt every tick by `run`.  The rounds' half is the
    /// outbound direction of `report`: a round that holds a hull reports it every tick,
    /// so while it looks the entry is fresh; the moment it loses the lock the entry ages
    /// out by itself, because nothing renews it.  One query, two sources of observation,
    /// and a consumer does not need to know which of them saw it.</summary>
    public static bool known(World world, int faction, int target) =>
        (world.ecs.has(target, "link_seen")
         && world.ecs.uv("link_seen").get(target, faction) != 0)
        || sighted(world, faction, target);

    /// <summary>s a guided round's sighting stays in the picture after the last tick it
    /// was refreshed on.  `systems` write the report after the AI block has read the
    /// picture, so the entry is one tick old by the time a crew sees it; two ticks are
    /// one report plus that lag.</summary>
    public const float SIGHT_LIFE = 2f / 30f * 2f;

    /// <summary>A guided round is looking at this hull right now.</summary>
    public static void report(World world, int faction, int target)
    {
        if (target < 0) return;
        world.munition_sight[(faction, target)] = world.time;
    }

    private static bool sighted(World world, int faction, int target)
        => world.munition_sight.TryGetValue((faction, target), out float t)
           && world.time - t <= SIGHT_LIFE;

    /// <summary>Forget the sightings that have aged out.  One pass over the table a
    /// tick, so it holds the rounds currently looking and nothing else.</summary>
    private static void prune(World world)
    {
        if (world.munition_sight.Count == 0) return;
        var dead = new List<(int, int)>();
        foreach (var (key, t) in world.munition_sight)
            if (world.time - t > SIGHT_LIFE) dead.Add(key);
        foreach (var key in dead) world.munition_sight.Remove(key);
    }

    public static bool missile_known(World world, int faction, int projectile) =>
        faction >= 0 && faction < world.linked_missiles.Length
        && world.linked_missiles[faction].Contains(projectile);
}
