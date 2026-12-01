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
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var pos = e.fv("pos");
        foreach (var g in e.groups(AiTaskColumns.OnMech))
        {
            var c = new AiTaskColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                byte kind = c.kind[i];
                if (kind == TaskKind.NONE) continue;
                if (TaskFlag.has(c.flags[i], TaskFlag.DONE)) continue;
                switch (kind)
                {
                    case TaskKind.ADVANCE_LEG: advance_leg(c, t); break;
                    case TaskKind.CAPTURE_TOWN: capture(world, c, t, pos, dt); break;
                    case TaskKind.RELEASE_LOITER_ALL: release(world, c, t); break;
                    // the supply runs its own four phases (`Systems/AI/Supply/`)
                    case TaskKind.SUPPLY: break;
                }
            }
        }
    }

    /// <summary>One semantic way point of the lane: reached, and the task is over.
    /// The next one is the front policy's business, not this task's.</summary>
    private static void advance_leg(AiTaskColumns c, AiTaskRow t)
    {
        int i = t.index;
        if (c.phase[i] != TaskPhase.MOVE) return;
        if (TaskFlag.has(c.flags[i], TaskFlag.ARRIVED)) c.flags[i] |= TaskFlag.SUCCEEDED;
    }

    /// <summary>A town: drive to its ring, stand in it until the town is ours, then
    /// hold it for the time the policy asked for.  `Waves` owns the ownership, so the
    /// middle phase is a reading, not a capture.</summary>
    private static void capture(World world, AiTaskColumns c, AiTaskRow t, FView pos, float dt)
    {
        int i = t.index;
        int town = c.town[i];
        if (town >= world.towns.Count) { c.flags[i] |= TaskFlag.FAILED; return; }
        var target = world.towns[town];
        bool ours = target.owner == world.ecs.uv("faction")[t.eid];
        switch (c.phase[i])
        {
            case TaskPhase.PLAN:
                // nothing is planned yet: `AiPlan` owns the way to the ring
                break;
            case TaskPhase.MOVE:
                if (ours) { stand(c, i); break; }
                if (TaskFlag.has(c.flags[i], TaskFlag.ARRIVED)) { c.phase[i] = TaskPhase.CAPTURING; break; }
                if (MathUtil.dist2d(pos.get(t.eid, 0), pos.get(t.eid, 2), target.x, target.z)
                    <= Raid.TOWN_STOP)
                    c.phase[i] = TaskPhase.CAPTURING;
                break;
            case TaskPhase.CAPTURING:
                if (ours) stand(c, i);
                break;
            case TaskPhase.HOLDING:
                if (!ours) { c.phase[i] = TaskPhase.CAPTURING; break; }   // taken back
                c.limit[i] -= dt;
                if (c.limit[i] <= 0f) c.flags[i] |= TaskFlag.SUCCEEDED;
                break;
        }
    }

    /// <summary>The town is ours: a task that asked to hold it starts its clock, and
    /// one that only asked for the capture is done.</summary>
    private static void stand(AiTaskColumns c, int i)
    {
        if (c.limit[i] > 0f) c.phase[i] = TaskPhase.HOLDING;
        else c.flags[i] |= TaskFlag.SUCCEEDED;
    }

    /// <summary>The snapshot of loitering rounds all went out: `AiDisperse` counts
    /// them in `ai_task_progress`, and the arms that could have carried them are the
    /// part that fails.</summary>
    private static void release(World world, AiTaskColumns c, AiTaskRow t)
    {
        int i = t.index;
        if (c.progress[i] >= (int)c.limit[i]) { c.flags[i] |= TaskFlag.SUCCEEDED; return; }
        if (!AiDisperse.has_round(world, t.eid) && !AiDisperse.has_arm(world, t.eid))
            c.flags[i] |= TaskFlag.FAILED;
    }
}
