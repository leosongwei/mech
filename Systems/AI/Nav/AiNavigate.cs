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

/// <summary>A mech's mission, plus the driver's arrival record
/// (`Systems/Movement/Support/Drive.cs` writes it, this is its only reader).  The two
/// sit in one schema because one row of one hull is the whole exchange.</summary>
public sealed class NavigateColumns : AiTaskColumns
{
    public int[] arr_route = null!, arr_leg = null!;
    public float[] arr_x = null!, arr_z = null!;
    public byte[] arr_skip = null!;

    /// <summary>Every mech with a task, plus the record its driver leaves.</summary>
    public static readonly string[] OnNavigate = Components.Cat(
        OnMech, "arr_route", "arr_leg", "arr_x", "arr_z", "arr_skip");

    public NavigateColumns(Group g) : base(g) { }

    public override string[] Names => OnNavigate;

    protected override void bind(Group g)
    {
        base.bind(g);
        arr_route = g.i("arr_route"); arr_leg = g.i("arr_leg");
        arr_x = g.f("arr_x"); arr_z = g.f("arr_z");
        arr_skip = g.u8("arr_skip");
    }
}

public static class AiNavigate
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(NavigateColumns.OnNavigate))
        {
            var c = new NavigateColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                // ---- the arrival --------------------------------------------------
                if (c.arr_leg[i] >= 0)
                {
                    float ax = c.arr_x[i], az = c.arr_z[i];
                    bool skipped = c.arr_skip[i] != 0;
                    c.arr_leg[i] = -1;
                    c.arr_route[i] = -1;
                    c.arr_skip[i] = 0;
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
