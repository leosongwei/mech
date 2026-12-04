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
    /// <summary>Every mech with a task, plus the crew whose driver leaves the record.</summary>
    public static readonly string[] OnNavigate =
        Components.Cat(AiTaskColumns.OnMech, CrewColumns.names);

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(OnNavigate))
        {
            var c = new AiTaskColumns(g);
            var crew = new CrewColumns(g);
            foreach (var t in c)
            {
                // ---- the arrival --------------------------------------------------
                if (crew.row(t.index).take_arrival(out float ax, out float az, out bool skipped))
                {
                    byte kind = t.kind;
                    bool working = !skipped && kind != TaskKind.NONE && !t.done;
                    bool moving = t.phase == TaskPhase.MOVE || t.phase == TaskPhase.RETURNING;
                    if (working && moving
                        && MathUtil.dist2d(ax, az, t.x, t.z) <= Defs.AI_LEG_ARRIVE)
                        t.verdict(TaskFlag.ARRIVED);
                }
                // ---- the route ----------------------------------------------------
                if (t.kind == TaskKind.NONE || t.done) continue;
                if (t.route_id < 0) continue;
                if (Nav.get(world, t.route_id) is not null) continue;
                t.route_id = -1;
                t.verdict(TaskFlag.NEED_PLAN);
            }
        }
    }
}
