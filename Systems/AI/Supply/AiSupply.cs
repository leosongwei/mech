// The way back, and the ten seconds at the wrench.
//
// Four phases, and each one has exactly one thing it is allowed to do:
//
//   SELECT       choose the depot.  It is `Waves.respawn_town` - the same A/B/C the
//                dead use, and for the same reason: the nearest own town picks the
//                lane, the nearest *available* town on that lane is the depot, and one
//                town back from it is where the hull goes.  No own town under the sun
//                means the command base.  Chosen from where the hull stands *now*, not
//                from where it was when the request latched;
//   PLAN_RETURN  hand the point to `AiPlan` and wait for a route (`RETURNING` is the
//                planner's answer, not this system's);
//   RETURNING    drive, shoot what is in the way, and re-check the depot: a town that
//                has been captured, contested or cut off while the hull was on its way
//                is not a depot, and the hull goes back to SELECT.  Arriving inside the
//                service ring starts the wrench;
//   SERVICING    `work_remaining_time` counts down - the same column a pilot's rearm
//                uses, so the same gate stops the machine (`WorkGate`) - and at zero
//                the hull comes out full: every arm's magazine and drum, the hull's
//                pool, and both arms';
//
// It is free, it books nothing, it costs the enemy nothing: no money, no player work
// order, no change to income or bounty.  The only thing it costs is the time.

using Mech.Server.Modes.Battle;

namespace Mech.Server.Systems.AI;

public static class AiSupply
{
    /// <summary>The funnel, for `--check battle`: how many crews latched a request, how
    /// many actually began their ten seconds, and how many came out full.  The three
    /// numbers are the only way to tell "the battle is too heavy for anybody to get
    /// home" (legal) from "the state machine does not finish" (a fault).</summary>
    public static int latched, served, completed;

    /// <summary>m from the depot's middle at which the service begins.  It is the
    /// pilot's ring (`Net/Server.cs::at_base`, 220 m, strictly inside) and the hull is
    /// *navigated* to a point on that ring rather than into the town: the blocks of a
    /// town are not a parking spot.</summary>
    public const float APPROACH = 60.0f;      // m inside the ring the route aims at

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var pos = e.fv("pos");
        var work = e.fv("work_remaining_time");
        foreach (var g in e.groups(AiTaskColumns.OnMech))
        {
            var c = new AiTaskColumns(g);
            var crew = new CrewColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                if (c.kind[i] != TaskKind.SUPPLY) continue;
                if (TaskFlag.has(c.flags[i], TaskFlag.DONE)) continue;
                int eid = t.eid;
                float px = pos.get(eid, 0), pz = pos.get(eid, 2);
                switch (c.phase[i])
                {
                    // a supply is queued in `PLAN` like every other task; choosing the
                    // depot is what its first phase is for
                    case TaskPhase.PLAN:
                    case TaskPhase.SELECT: select(world, c, t, crew.faction[i], px, pz); break;
                    case TaskPhase.PLAN_RETURN:
                        // the planner answers by moving the phase on
                        break;
                    case TaskPhase.RETURNING:
                        returning(world, c, t, crew.faction[i], px, pz, work);
                        break;
                    case TaskPhase.SERVICING:
                        work[eid] = MathF.Max(0f, work[eid] - dt);
                        if (work[eid] > 0f) break;
                        refill(world, eid);
                        c.supply_requested[i] = 0;
                        c.flags[i] |= TaskFlag.SUCCEEDED;
                        completed++;
                        break;
                }
            }
        }
    }

    /// <summary>Choose the depot and the point on its ring the hull drives to.</summary>
    private static void select(World world, AiTaskColumns c, AiTaskRow t, byte faction,
                               float px, float pz)
    {
        int i = t.index;
        var town = Waves.respawn_town(world, faction, px, pz);
        float cx, cz;
        byte index;
        if (town is null)
        {
            (cx, cz) = world.terrain.bases[faction];
            index = 255;
        }
        else
        {
            cx = town.x; cz = town.z;
            index = (byte)town.index;
        }
        // a point on the ring, on the side the hull is coming from
        float dx = px - cx, dz = pz - cz;
        float d = MathF.Sqrt(dx * dx + dz * dz);
        float r = MathF.Max(1f, Defs.AI_SUPPLY_SERVICE - APPROACH);
        if (d < 1e-3f) { dx = 1f; dz = 0f; d = 1f; }
        c.town[i] = index;
        c.x[i] = cx + dx / d * r;
        c.z[i] = cz + dz / d * r;
        c.phase[i] = TaskPhase.PLAN_RETURN;
        c.flags[i] |= TaskFlag.NEED_PLAN;
    }

    /// <summary>Drive to the depot, or find another one if this one stopped being
    /// one.  Arriving starts the wrench and clears the drive intent: `AiMove` reads
    /// the phase and holds the machine where it stands.</summary>
    private static void returning(World world, AiTaskColumns c, AiTaskRow t, byte faction,
                                  float px, float pz, FView work)
    {
        int i = t.index;
        if (!valid(world, faction, c.town[i]))
        {
            c.phase[i] = TaskPhase.SELECT;
            return;
        }
        if (!inside(world, faction, c.town[i], px, pz)) return;
        work[t.eid] = Defs.AI_SUPPLY_TIME;
        c.phase[i] = TaskPhase.SERVICING;
        served++;
    }

    /// <summary>Is the depot still ours, still connected to our base, and still not
    /// being fought over?  The base itself is always a depot.</summary>
    private static bool valid(World world, byte faction, int town)
    {
        if (town == 255) return true;
        if (town >= world.towns.Count) return false;
        var t = world.towns[town];
        if (t.owner != faction || t.contested) return false;
        return Waves.chain_of(world, faction, t).Contains(t);
    }

    /// <summary>Inside the service ring: the pilot's own rule, strictly.</summary>
    private static bool inside(World world, byte faction, int town, float px, float pz)
    {
        float cx, cz;
        if (town == 255 || town >= world.towns.Count)
            (cx, cz) = world.terrain.bases[faction];
        else
            (cx, cz) = (world.towns[town].x, world.towns[town].z);
        return MathF.Sqrt((px - cx) * (px - cx) + (pz - cz) * (pz - cz)) < Defs.AI_SUPPLY_SERVICE;
    }

    /// <summary>Come out full: every arm reloaded, the hull and both arms welded back
    /// up, and the cooling and reload clocks cleared so the machine is not "loaded but
    /// cannot fire" for the first three seconds after the wrench.
    ///
    /// The weapon itself is not touched - a supply is not a shop - and neither is
    /// anything the supply does not own: money, player work orders, smoke.</summary>
    public static void refill(World world, int eid)
    {
        var e = world.ecs;
        e.fv("hp")[eid] = e.fv("hpmax")[eid];
        if (e.has(eid, "arm_hp"))
        {
            for (int arm = 0; arm < 2; arm++)
            {
                e.fv("arm_hp").set(eid, arm, e.fv("arm_hpmax").get(eid, arm));
                e.fv("cool").set(eid, arm, 0f);
                e.fv("reload_t").set(eid, arm, 0f);
            }
        }
        for (int arm = 0; arm < 2; arm++)
        {
            int wid = e.uv("weapon").get(eid, arm);
            if (wid == Defs.WID_NONE) continue;
            var wd = Defs.WEAPONS[wid];
            e.iv("mag").set(eid, arm, wd.mag);
            e.iv("ammo").set(eid, arm, wd.reserve);
        }
    }
}
