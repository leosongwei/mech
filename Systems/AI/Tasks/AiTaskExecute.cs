// One mech's task, advanced by one tick: the only writer of a task's phase and of
// its verdict.
//
// The rules it keeps, in one place because they are the whole design:
//
//   * a task ends when *its own* completion condition is met - a way point really
//     reached, a town really ours, a snapshot really launched, ten seconds really
//     served - and never because a queue entry is waiting;
//   * the world facts it reads are somebody else's: `Town.owner` is `Waves`',
//     arrival is the driver's (`AiNavigate` reads the record, this reads the flag);
//   * it writes no `nav_*`, no `trigger` and no `vel`: the phases are read by
//     `AiMove`, `AiFire` and `AiDisperse`, which are the only writers of those;
//   * the task's target lives in the task (`ai_task_x/z`, `ai_task_town`), never in
//     `nav_route` / `path_i` - a detour may rewrite the route under it and the
//     mission still knows what it was doing.

namespace Mech.Server.Systems.AI;

public static class AiTaskExecute
{
    /// <summary>Every mech with a task, plus the arms a release would spend.</summary>
    public static readonly string[] OnExecute =
        Components.Cat(Components.Cat(AiTaskColumns.OnMech, CrewColumns.names), "arm_hp");

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(OnExecute))
        {
            var c = new AiTaskColumns(g);
            var crew = new CrewColumns(g);
            foreach (var t in c)
            {
                byte kind = t.kind;
                if (kind == TaskKind.NONE) continue;
                if (t.done) continue;
                switch (kind)
                {
                    case TaskKind.ADVANCE_LEG: advance_leg(t); break;
                    case TaskKind.CAPTURE_TOWN: capture(world, t, dt); break;
                    case TaskKind.RELEASE_LOITER_ALL: release(t, crew.row(t.index)); break;
                    // the supply runs its own four phases (`Systems/AI/Supply/`)
                    case TaskKind.SUPPLY: break;
                }
            }
        }
    }

    /// <summary>One semantic way point of the lane: reached, and the task is over.
    /// The next one is the front policy's business, not this task's.</summary>
    private static void advance_leg(AiTaskRow t)
    {
        if (t.phase != TaskPhase.MOVE) return;
        if (t.has(TaskFlag.ARRIVED)) t.verdict(TaskFlag.SUCCEEDED);
    }

    /// <summary>A town: drive to its ring, stand in it until the town is ours, then
    /// hold it for the time the policy asked for.  `Waves` owns the ownership, so the
    /// middle phase is a reading, not a capture.</summary>
    private static void capture(World world, AiTaskRow t, float dt)
    {
        int town = t.town;
        if (town >= world.towns.Count) { t.verdict(TaskFlag.FAILED); return; }
        var target = world.towns[town];
        bool ours = target.owner == t.faction;
        switch (t.phase)
        {
            case TaskPhase.PLAN:
                // nothing is planned yet: `AiPlan` owns the way to the ring
                break;
            case TaskPhase.MOVE:
                if (ours) { stand(t); break; }
                if (t.has(TaskFlag.ARRIVED)) { t.phase = TaskPhase.CAPTURING; break; }
                if (MathUtil.dist2d(t.pos.x, t.pos.z, target.x, target.z) <= Raid.TOWN_STOP)
                    t.phase = TaskPhase.CAPTURING;
                break;
            case TaskPhase.CAPTURING:
                if (ours) stand(t);
                break;
            case TaskPhase.HOLDING:
                if (!ours) { t.phase = TaskPhase.CAPTURING; break; }   // taken back
                t.limit -= dt;
                if (t.limit <= 0f) t.verdict(TaskFlag.SUCCEEDED);
                break;
        }
    }

    /// <summary>The town is ours: a task that asked to hold it starts its clock, and
    /// one that only asked for the capture is done.</summary>
    private static void stand(AiTaskRow t)
    {
        if (t.limit > 0f) t.phase = TaskPhase.HOLDING;
        else t.verdict(TaskFlag.SUCCEEDED);
    }

    /// <summary>The snapshot of loitering rounds all went out: `AiDisperse` counts
    /// them in `ai_task_progress`, and the arms that could have carried them are the
    /// part that fails.</summary>
    private static void release(AiTaskRow t, CrewRow r)
    {
        if (t.progress >= (int)t.limit) { t.verdict(TaskFlag.SUCCEEDED); return; }
        if (!has_round(r) && !has_arm(r)) t.verdict(TaskFlag.FAILED);
    }

    /// <summary>Is a loitering round left in an arm that still has one?</summary>
    private static bool has_round(CrewRow r)
    {
        for (int arm = 0; arm < 2; arm++)
        {
            if (r.weapon_at(arm) != Defs.WID_LOITER) continue;
            if (r.mag_at(arm) + r.ammo_at(arm) <= 0) continue;
            return true;
        }
        return false;
    }

    /// <summary>...and is the arm itself still there to fire it?</summary>
    private static bool has_arm(CrewRow r)
    {
        for (int arm = 0; arm < 2; arm++)
        {
            if (r.weapon_at(arm) != Defs.WID_LOITER) continue;
            if (r.arm_hp_at(arm) <= 0f) continue;
            return true;
        }
        return false;
    }
}
