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

/// <summary>A mech's mission, plus the two arms the release test reads: which weapon
/// an arm carries and what is left in it.  Only a mech owns arms, so the schema is the
/// query, and a task that has to know whether its release is even possible reads its
/// own row.
/// </summary>
public sealed class ExecuteColumns : AiTaskColumns
{
    public byte[] weapon = null!;
    public float[] arm_hp = null!;
    public int[] mag = null!, ammo = null!;

    /// <summary>Every mech with a task, plus the arms it would fire it with.</summary>
    public static readonly string[] OnExecute = Components.Cat(
        OnMech, "weapon", "arm_hp", "mag", "ammo");

    public ExecuteColumns(Group g) : base(g) { }

    public override string[] Names => OnExecute;

    protected override void bind(Group g)
    {
        base.bind(g);
        weapon = g.u8("weapon"); arm_hp = g.f("arm_hp");
        mag = g.i("mag"); ammo = g.i("ammo");
    }
}

public static class AiTaskExecute
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(ExecuteColumns.OnExecute))
        {
            var c = new ExecuteColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                byte kind = c.kind[i];
                if (kind == TaskKind.NONE) continue;
                if (TaskFlag.has(c.flags[i], TaskFlag.DONE)) continue;
                switch (kind)
                {
                    case TaskKind.ADVANCE_LEG: advance_leg(c, t); break;
                    case TaskKind.CAPTURE_TOWN: capture(world, c, t, dt); break;
                    case TaskKind.RELEASE_LOITER_ALL: release(c, t); break;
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
    private static void capture(World world, ExecuteColumns c, AiTaskRow t, float dt)
    {
        int i = t.index;
        int town = c.town[i];
        if (town >= world.towns.Count) { c.flags[i] |= TaskFlag.FAILED; return; }
        var target = world.towns[town];
        bool ours = target.owner == c.faction[i];
        switch (c.phase[i])
        {
            case TaskPhase.PLAN:
                // nothing is planned yet: `AiPlan` owns the way to the ring
                break;
            case TaskPhase.MOVE:
                if (ours) { stand(c, i); break; }
                if (TaskFlag.has(c.flags[i], TaskFlag.ARRIVED)) { c.phase[i] = TaskPhase.CAPTURING; break; }
                if (MathUtil.dist2d(c.pos[i * 3], c.pos[i * 3 + 2], target.x, target.z)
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
    private static void release(ExecuteColumns c, AiTaskRow t)
    {
        int i = t.index;
        if (c.progress[i] >= (int)c.limit[i]) { c.flags[i] |= TaskFlag.SUCCEEDED; return; }
        if (!has_round(c, i) && !has_arm(c, i)) c.flags[i] |= TaskFlag.FAILED;
    }

    /// <summary>Is a loitering round left in an arm that still has one?</summary>
    private static bool has_round(ExecuteColumns c, int i)
    {
        for (int arm = 0; arm < 2; arm++)
        {
            if (c.weapon[i * 2 + arm] != Defs.WID_LOITER) continue;
            if (c.mag[i * 2 + arm] + c.ammo[i * 2 + arm] <= 0) continue;
            return true;
        }
        return false;
    }

    /// <summary>...and is the arm itself still there to fire it?</summary>
    private static bool has_arm(ExecuteColumns c, int i)
    {
        for (int arm = 0; arm < 2; arm++)
        {
            if (c.weapon[i * 2 + arm] != Defs.WID_LOITER) continue;
            if (c.arm_hp[i * 2 + arm] <= 0f) continue;
            return true;
        }
        return false;
    }
}
