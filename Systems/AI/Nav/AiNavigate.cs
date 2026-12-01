// The navigator: the one reader of the driver's arrival record, and the keeper of the
// route a task believes it is following.
//
// Two jobs, both of them the same question asked twice ("is what the mission thinks
// happening actually happening?"):
//
//   1. **the arrival** - the driver leaves one record per tick (`arr_*`,
//      `Systems/Movement/Support/Drive.cs`) naming the way point it *really* reached.
//      If that point is the one the task named, the task is told so with `ARRIVED`;
//      the record is consumed here and nowhere else, so one arrival is one
//      confirmation.  A *skipped* way point - the cursor stepped over it because the
//      hull had been shoved past it - is not an arrival and advances nothing;
//   2. **the route** - a route the world freed, or that was handed to another hull,
//      is not this task's route any more: the task is sent back to the planner
//      instead of driving a line that no longer exists.
//
// It writes no `nav_*`: publishing a route is `AiMove`'s, and so is stopping for a
// target or for the wrench.

namespace Mech.Server.Systems.AI;

public static class AiNavigate
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var arr_leg = e.iv("arr_leg");
        var arr_route = e.iv("arr_route");
        var arr_x = e.fv("arr_x");
        var arr_z = e.fv("arr_z");
        var arr_skip = e.uv("arr_skip");
        foreach (var g in e.groups(AiTaskColumns.OnMech))
        {
            var c = new AiTaskColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                int eid = t.eid;
                // ---- the arrival --------------------------------------------------
                if (arr_leg[eid] >= 0)
                {
                    float ax = arr_x[eid], az = arr_z[eid];
                    bool skipped = arr_skip[eid] != 0;
                    arr_leg[eid] = -1;
                    arr_route[eid] = -1;
                    arr_skip[eid] = 0;
                    byte kind = c.kind[i];
                    bool working = !skipped && kind != TaskKind.NONE
                                   && !TaskFlag.has(c.flags[i], TaskFlag.DONE);
                    bool moving = c.phase[i] == TaskPhase.MOVE
                                  || c.phase[i] == TaskPhase.RETURNING;
                    if (working && moving
                        && MathUtil.dist2d(ax, az, c.x[i], c.z[i]) <= Defs.AI_LEG_ARRIVE)
                        c.flags[i] |= TaskFlag.ARRIVED;
                }
                // ---- the route ----------------------------------------------------
                if (c.kind[i] == TaskKind.NONE || TaskFlag.has(c.flags[i], TaskFlag.DONE)) continue;
                if (c.route_id[i] < 0) continue;
                if (Nav.get(world, c.route_id[i]) is not null) continue;
                c.route_id[i] = -1;
                c.flags[i] |= TaskFlag.NEED_PLAN;
            }
        }
    }
}
