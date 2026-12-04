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

/// <summary>What the executor reads: the mission's state machine and the arms the one
/// kind that spends them would empty.  The two belong to one hull and one row, so they
/// are one schema.</summary>
public sealed class ExecuteColumns : Columns<ExecuteRow>
{
    // the mission
    public byte[] kind = null!, phase = null!, flags = null!, town = null!;
    public int[] progress = null!;
    public float[] limit = null!, x = null!, z = null!;
    public byte[] faction = null!;
    public float[] pos = null!;

    // the arms a `RELEASE_LOITER_ALL` counts on
    public byte[] weapon = null!;
    public float[] arm_hp = null!;
    public int[] mag = null!, ammo = null!;

    private static readonly string[] names =
    {
        "ai_task_kind", "ai_task_phase", "ai_task_flags", "ai_task_town",
        "ai_task_progress", "ai_task_limit", "ai_task_x", "ai_task_z",
        "faction", "pos", "weapon", "arm_hp", "mag", "ammo",
    };

    /// <summary>Every AI mech with a mission and the arms it may spend on it.</summary>
    public static readonly string[] OnExecute = Components.Cat(names, AiTags.MECH);

    public ExecuteColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        kind = g.u8("ai_task_kind"); phase = g.u8("ai_task_phase");
        flags = g.u8("ai_task_flags"); town = g.u8("ai_task_town");
        progress = g.i("ai_task_progress");
        limit = g.f("ai_task_limit"); x = g.f("ai_task_x"); z = g.f("ai_task_z");
        faction = g.u8("faction"); pos = g.f("pos");
        weapon = g.u8("weapon"); arm_hp = g.f("arm_hp");
        mag = g.i("mag"); ammo = g.i("ammo");
    }

    public override ExecuteRow row(int i) => new ExecuteRow(this, i);
}

/// <summary>One mech's task, as the executor advances it.  The phases are the task's own
/// words; the arms are the hull's, and only one kind reads them.</summary>
public readonly struct ExecuteRow : IRow<ExecuteColumns>
{
    private readonly ExecuteColumns _c;
    public readonly int i;

    public ExecuteRow(ExecuteColumns c, int i) { _c = c; this.i = i; }

    public ExecuteColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public byte kind => _c.kind[i];
    /// <summary>Where in its own kind the task stands (`TaskPhase`); the executor is its
    /// only writer.</summary>
    public ref byte phase => ref _c.phase[i];
    public byte town => _c.town[i];
    public ref int progress => ref _c.progress[i];
    /// <summary>s the hold phase was asked for; the executor counts it down.</summary>
    public ref float limit => ref _c.limit[i];
    public byte faction => _c.faction[i];
    public Vec3 pos => new(_c.pos[i * 3], _c.pos[i * 3 + 1], _c.pos[i * 3 + 2]);

    /// <summary>Is the task in hand finished by its own verdict?</summary>
    public bool done => TaskFlag.has(_c.flags[i], TaskFlag.DONE);
    public bool has(byte flag) => TaskFlag.has(_c.flags[i], flag);
    /// <summary>Set one of the task's own verdicts (`SUCCEEDED`, `FAILED`, ...).</summary>
    public void verdict(byte flag) => _c.flags[i] |= flag;

    /// <summary>Is a loitering round left in an arm that still has one?</summary>
    public bool has_round
    {
        get
        {
            for (int arm = 0; arm < 2; arm++)
            {
                int k = i * 2 + arm;
                if (_c.weapon[k] != Defs.WID_LOITER) continue;
                if (_c.mag[k] + _c.ammo[k] <= 0) continue;
                return true;
            }
            return false;
        }
    }

    /// <summary>...and is the arm itself still there to fire it?</summary>
    public bool has_arm
    {
        get
        {
            for (int arm = 0; arm < 2; arm++)
            {
                int k = i * 2 + arm;
                if (_c.weapon[k] != Defs.WID_LOITER) continue;
                if (_c.arm_hp[k] <= 0f) continue;
                return true;
            }
            return false;
        }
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
            foreach (var r in c)
            {
                byte kind = r.kind;
                if (kind == TaskKind.NONE) continue;
                if (r.done) continue;
                switch (kind)
                {
                    case TaskKind.ADVANCE_LEG: advance_leg(r); break;
                    case TaskKind.CAPTURE_TOWN: capture(world, r, dt); break;
                    case TaskKind.RELEASE_LOITER_ALL: release(r); break;
                    // the supply runs its own four phases (`Systems/AI/Supply/`)
                    case TaskKind.SUPPLY: break;
                }
            }
        }
    }

    /// <summary>One semantic way point of the lane: reached, and the task is over.
    /// The next one is the front policy's business, not this task's.</summary>
    private static void advance_leg(ExecuteRow r)
    {
        if (r.phase != TaskPhase.MOVE) return;
        if (r.has(TaskFlag.ARRIVED)) r.verdict(TaskFlag.SUCCEEDED);
    }

    /// <summary>A town: drive to its ring, stand in it until the town is ours, then
    /// hold it for the time the policy asked for.  `Waves` owns the ownership, so the
    /// middle phase is a reading, not a capture.</summary>
    private static void capture(World world, ExecuteRow r, float dt)
    {
        int town = r.town;
        if (town >= world.towns.Count) { r.verdict(TaskFlag.FAILED); return; }
        var target = world.towns[town];
        bool ours = target.owner == r.faction;
        switch (r.phase)
        {
            case TaskPhase.PLAN:
                // nothing is planned yet: `AiPlan` owns the way to the ring
                break;
            case TaskPhase.MOVE:
                if (ours) { stand(r); break; }
                if (r.has(TaskFlag.ARRIVED)) { r.phase = TaskPhase.CAPTURING; break; }
                if (MathUtil.dist2d(r.pos.x, r.pos.z, target.x, target.z) <= Raid.TOWN_STOP)
                    r.phase = TaskPhase.CAPTURING;
                break;
            case TaskPhase.CAPTURING:
                if (ours) stand(r);
                break;
            case TaskPhase.HOLDING:
                if (!ours) { r.phase = TaskPhase.CAPTURING; break; }   // taken back
                r.limit -= dt;
                if (r.limit <= 0f) r.verdict(TaskFlag.SUCCEEDED);
                break;
        }
    }

    /// <summary>The town is ours: a task that asked to hold it starts its clock, and
    /// one that only asked for the capture is done.</summary>
    private static void stand(ExecuteRow r)
    {
        if (r.limit > 0f) r.phase = TaskPhase.HOLDING;
        else r.verdict(TaskFlag.SUCCEEDED);
    }

    /// <summary>The snapshot of loitering rounds all went out: `AiDisperse` counts
    /// them in `ai_task_progress`, and the arms that could have carried them are the
    /// part that fails.</summary>
    private static void release(ExecuteRow r)
    {
        if (r.progress >= (int)r.limit) { r.verdict(TaskFlag.SUCCEEDED); return; }
        if (!r.has_round && !r.has_arm) r.verdict(TaskFlag.FAILED);
    }
}
