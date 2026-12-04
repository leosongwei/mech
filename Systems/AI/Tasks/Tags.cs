// The vocabulary of an AI mech's mission, and the columns the task systems bind.
//
// A mission is a state machine over three words, and they are *task* words, not
// tactical ones: `ai_task_kind` says what the machine is doing, `ai_task_phase`
// where in it it stands, and `ai_task_flags` carries the one-bit verdicts the task
// layer produces and reads (`Systems/AI/Tasks/`).  The tactical posture a driver
// produces stays where it was - `ai_state` (`Systems/AI/Support/Tags.cs`), written by
// `AiMove` - because "closing the distance" and "walking to the second way point of
// the return leg" are answers to different questions.
//
// The record shape is the same in the current-task slot and in the queue, so a pop
// is a copy and there is no third place a task can live.

namespace Mech.Server.Systems.AI;

/// <summary>What a mech crew has been told to do.  Every kind here has exactly one
/// executor, and the executor is the only writer of its progress.</summary>
public static class TaskKind
{
    public const byte NONE = 0;               // nothing in hand: the policy decides
    public const byte ADVANCE_LEG = 1;        // walk one semantic way point of the lane
    public const byte CAPTURE_TOWN = 2;       // take a town, then hold it
    public const byte RELEASE_LOITER_ALL = 3; // put a snapshotted batch of loitering rounds in the air
    public const byte SUPPLY = 4;             // go back, stand ten seconds, come out full
}

/// <summary>Where in its own kind a task stands.  `PLAN` and `MOVE` are the two
/// every moving kind shares; the rest belong to one kind each, which is what keeps
/// one enum from becoming a diagram.</summary>
public static class TaskPhase
{
    public const byte IDLE = 0;
    public const byte PLAN = 1;               // no live route for this task yet
    public const byte MOVE = 2;               // the route is published, the driver has it
    public const byte CAPTURING = 3;          // stood in the ring, waiting for the town
    public const byte HOLDING = 4;            // ours: keep it for `ai_task_limit` seconds
    public const byte RELEASING = 5;          // launching the snapshot, round by round
    public const byte SELECT = 6;             // supply: choose the town to go back to
    public const byte PLAN_RETURN = 7;        // supply: plan the way back from where it stands
    public const byte RETURNING = 8;          // supply: driving there, still shooting
    public const byte SERVICING = 9;          // supply: ten seconds at the wrench
}

/// <summary>The phase words by name, for a harness line that has to be read by a
/// human (`Harness/Check.cs`).</summary>
public static class TaskPhaseName
{
    public static string of(byte phase) => phase switch
    {
        TaskPhase.IDLE => "idle",
        TaskPhase.PLAN => "plan",
        TaskPhase.MOVE => "move",
        TaskPhase.CAPTURING => "ring",
        TaskPhase.HOLDING => "hold",
        TaskPhase.RELEASING => "launch",
        TaskPhase.SELECT => "select",
        TaskPhase.PLAN_RETURN => "return-plan",
        TaskPhase.RETURNING => "return",
        TaskPhase.SERVICING => "service",
        _ => "?",
    };
}

/// <summary>The one-byte verdicts.  `NEED_PLAN` and `ARRIVED` are *requests*, set by
/// the executor and the navigator and consumed by the planner and the executor; the
/// three terminal words are what ends a task and are replaced by the next one.</summary>
public static class TaskFlag
{
    public const byte NONE = 0;
    public const byte SUCCEEDED = 1 << 0;
    public const byte FAILED = 1 << 1;
    public const byte CANCELLED = 1 << 2;
    public const byte NEED_PLAN = 1 << 3;     // ask `AiPlan` for a route
    public const byte ARRIVED = 1 << 4;       // a driver really reached the task's point
    public const byte DONE = SUCCEEDED | FAILED | CANCELLED;

    public static bool has(byte flags, byte bit) => (flags & bit) != 0;
}

/// <summary>Every task column, bound once per archetype.  `Names` is the query: the
/// AI mech component set (`Components.AI_TASK_COMPS`) narrowed by `mech_ai`.</summary>
public class AiTaskColumns : Columns<AiTaskRow>
{
    public int[] id = null!, progress = null!, next_progress = null!;
    public int[] lane_cursor = null!, route_id = null!, route_seq = null!, pub_seq = null!;
    public byte[] kind = null!, phase = null!, flags = null!, town = null!;
    public byte[] next_kind = null!, next_town = null!;
    public byte[] q_count = null!, q_kind = null!, q_town = null!, q_flags = null!;
    public byte[] faction = null!, lane = null!, goal = null!;
    public int[] q_progress = null!;
    public float[] pos = null!, q_x = null!, q_z = null!, q_limit = null!;
    public byte[] supply_requested = null!, man_on = null!;
    public float[] x = null!, z = null!, limit = null!, next_x = null!, next_z = null!;
    public float[] next_limit = null!, plan_retry = null!;
    public float[] man_phase = null!, man_win = null!, man_best = null!;

    internal static readonly string[] names =
        Components.Cat(Components.AI_TASK_COMPS, "pos", "faction", "lane", "ai_goal");

    public static readonly string[] OnMech = Components.Cat(names, AiTags.MECH);

    public AiTaskColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        id = g.i("ai_task_id"); progress = g.i("ai_task_progress");
        next_progress = g.i("ai_next_progress"); lane_cursor = g.i("ai_lane_cursor");
        route_id = g.i("ai_route_id"); route_seq = g.i("ai_route_seq");
        pub_seq = g.i("ai_pub_seq");
        kind = g.u8("ai_task_kind"); phase = g.u8("ai_task_phase");
        flags = g.u8("ai_task_flags"); town = g.u8("ai_task_town");
        next_kind = g.u8("ai_next_kind"); next_town = g.u8("ai_next_town");
        q_count = g.u8("ai_q_count"); q_kind = g.u8("ai_q_kind");
        q_town = g.u8("ai_q_town"); q_flags = g.u8("ai_q_flags");
        supply_requested = g.u8("ai_supply_requested"); man_on = g.u8("ai_man_on");
        faction = g.u8("faction"); lane = g.u8("lane"); goal = g.u8("ai_goal");
        pos = g.f("pos");
        q_x = g.f("ai_q_x"); q_z = g.f("ai_q_z");
        q_progress = g.i("ai_q_progress"); q_limit = g.f("ai_q_limit");
        x = g.f("ai_task_x"); z = g.f("ai_task_z"); limit = g.f("ai_task_limit");
        next_x = g.f("ai_next_x"); next_z = g.f("ai_next_z");
        next_limit = g.f("ai_next_limit"); plan_retry = g.f("ai_plan_retry");
        man_phase = g.f("ai_man_phase"); man_win = g.f("ai_man_win");
        man_best = g.f("ai_man_best");
    }

    public override AiTaskRow row(int i) => new(this, i);
}

/// <summary>One mech's task columns.  Every accessor is the buffer element
/// itself; the queue is addressed by slot index, never by entity id.</summary>
public readonly struct AiTaskRow : IRow<AiTaskColumns>
{
    private readonly AiTaskColumns _c;
    public readonly int i;

    public AiTaskRow(AiTaskColumns c, int i) { _c = c; this.i = i; }

    public AiTaskColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public byte kind => _c.kind[i];
    /// <summary>What the policy queued behind this task: the record a finished task
    /// leaves in the queue.</summary>
    public byte next_kind => _c.next_kind[i];
    public byte next_town => _c.next_town[i];
    public float next_x => _c.next_x[i];
    public float next_z => _c.next_z[i];
    public int next_progress => _c.next_progress[i];
    public float next_limit => _c.next_limit[i];
    /// <summary>Where in its own kind the task stands (`TaskPhase`).</summary>
    public ref byte phase => ref _c.phase[i];
    public byte town => _c.town[i];
    /// <summary>How far a release has got, or how many legs of a lane are done.</summary>
    public ref int progress => ref _c.progress[i];
    public float x => _c.x[i];
    public float z => _c.z[i];
    /// <summary>s the hold phase was asked for.</summary>
    public ref float limit => ref _c.limit[i];
    public ref int route_id => ref _c.route_id[i];
    /// <summary>The generation of that route: a publication for another generation is
    /// not this task's, and a plan for another one is thrown away.</summary>
    public ref int route_seq => ref _c.route_seq[i];
    /// <summary>The generation the move slot last handed over.</summary>
    public ref int pub_seq => ref _c.pub_seq[i];
    public ref int lane_cursor => ref _c.lane_cursor[i];
    public byte faction => _c.faction[i];
    public byte lane => _c.lane[i];
    /// <summary>Where the hull stands: the task row reads its own position rather than
    /// asking the mover for it.</summary>
    public Vec3 pos => new(_c.pos[i * 3], _c.pos[i * 3 + 1], _c.pos[i * 3 + 2]);

    /// <summary>A supply is waiting its turn: the lane policy queues nothing that
    /// would outrank it.</summary>
    public bool supply_waiting => _c.supply_requested[i] != 0;

    // ---- the far-range weave, one per hull --------------------------------
    public ref byte man_on => ref _c.man_on[i];
    public ref float man_phase => ref _c.man_phase[i];
    public ref float man_win => ref _c.man_win[i];
    public ref float man_best => ref _c.man_best[i];

    /// <summary>Is the task in hand finished by its own verdict?</summary>
    public bool done => TaskFlag.has(_c.flags[i], TaskFlag.DONE);
    public bool has(byte flag) => TaskFlag.has(_c.flags[i], flag);
    /// <summary>Set one of the task's own verdicts (`SUCCEEDED`, `FAILED`, ...).</summary>
    public void verdict(byte flag) => _c.flags[i] |= flag;
}
