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

/// <summary>What the navigator reads: the mission's state and the driver's arrival
/// record.  The record is the mover's, the state the mission's, and one hull holds both
/// - so they are one schema, and one arrival is one row.</summary>
public sealed class NavigateColumns : Columns<NavigateRow>
{
    // the driver's record
    public int[] arr_route = null!, arr_leg = null!;
    public float[] arr_x = null!, arr_z = null!;
    public byte[] arr_skip = null!;

    // the mission
    public byte[] kind = null!, phase = null!, flags = null!;
    public float[] x = null!, z = null!;
    public int[] route_id = null!;

    private static readonly string[] names =
    {
        "arr_route", "arr_leg", "arr_x", "arr_z", "arr_skip",
        "ai_task_kind", "ai_task_phase", "ai_task_flags", "ai_task_x", "ai_task_z",
        "ai_route_id",
    };

    /// <summary>Every AI mech with a mission, and the record its driver leaves.</summary>
    public static readonly string[] OnNavigate = Components.Cat(names, AiTags.MECH);

    public NavigateColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        arr_route = g.i("arr_route"); arr_leg = g.i("arr_leg");
        arr_x = g.f("arr_x"); arr_z = g.f("arr_z");
        arr_skip = g.u8("arr_skip");
        kind = g.u8("ai_task_kind"); phase = g.u8("ai_task_phase");
        flags = g.u8("ai_task_flags");
        x = g.f("ai_task_x"); z = g.f("ai_task_z");
        route_id = g.i("ai_route_id");
    }

    public override NavigateRow row(int i) => new NavigateRow(this, i);
}

/// <summary>One mech: the way point its driver really reached this tick, and the task
/// that asked for it.</summary>
public readonly struct NavigateRow : IRow<NavigateColumns>
{
    private readonly NavigateColumns _c;
    public readonly int i;

    public NavigateRow(NavigateColumns c, int i) { _c = c; this.i = i; }

    public NavigateColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    /// <summary>Take this tick's arrival: the way point the driver really reached, and
    /// whether it was reached or only dropped behind.  The record is cleared here, so
    /// one arrival is one confirmation.</summary>
    public bool take_arrival(out float x, out float z, out bool skipped)
    {
        x = _c.arr_x[i];
        z = _c.arr_z[i];
        skipped = _c.arr_skip[i] != 0;
        if (_c.arr_leg[i] < 0) return false;
        _c.arr_leg[i] = -1;
        _c.arr_route[i] = -1;
        _c.arr_skip[i] = 0;
        return true;
    }

    public byte kind => _c.kind[i];
    public byte phase => _c.phase[i];
    public float x => _c.x[i];
    public float z => _c.z[i];

    /// <summary>Is the task in hand finished by its own verdict?</summary>
    public bool done => TaskFlag.has(_c.flags[i], TaskFlag.DONE);
    /// <summary>Set one of the task's own verdicts (`ARRIVED`, `NEED_PLAN`).</summary>
    public void verdict(byte flag) => _c.flags[i] |= flag;

    /// <summary>The route the task believes it is following, or -1.  A route the world
    /// freed is not this task's any more, so the task asks for another one.</summary>
    public ref int route_id => ref _c.route_id[i];
}

public static class AiNavigate
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(NavigateColumns.OnNavigate))
        {
            var c = new NavigateColumns(g);
            foreach (var r in c)
            {
                // ---- the arrival --------------------------------------------------
                if (r.take_arrival(out float ax, out float az, out bool skipped))
                {
                    byte kind = r.kind;
                    bool working = !skipped && kind != TaskKind.NONE && !r.done;
                    bool moving = r.phase == TaskPhase.MOVE || r.phase == TaskPhase.RETURNING;
                    if (working && moving
                        && MathUtil.dist2d(ax, az, r.x, r.z) <= Defs.AI_LEG_ARRIVE)
                        r.verdict(TaskFlag.ARRIVED);
                }
                // ---- the route ----------------------------------------------------
                if (r.kind == TaskKind.NONE || r.done) continue;
                if (r.route_id < 0) continue;
                if (Nav.get(world, r.route_id) is not null) continue;
                r.route_id = -1;
                r.verdict(TaskFlag.NEED_PLAN);
            }
        }
    }
}
