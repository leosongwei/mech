// The move slot: the one writer of an AI mech's `nav_*`.
//
// What it submits is the *posture* the task in hand implies, never the task:
//
//   * a task in a moving phase gets its route published (once per task generation,
//     so a detour the nav layer spliced in is not thrown away next tick) and the
//     machine's own top speed;
//   * a task in a standing phase (planning, capturing, serving) gets `nav_speed =
//     0`, which the driver turns into a brake through the machine's own chain;
//   * a hull at the wrench (`WorkGate`) gets the same zero, exactly like a pilot
//     waiting for his rearm, and its existing speed decays through the same
//     `Mech.Thrust` brake - no second stopping rule is introduced anywhere.
//
// The front's old stop-and-shoot tactic lives here too, and it is a *posture*: a
// lane hull stops to work a target it can see, stands and hoses the point it last
// saw one at, and otherwise walks.  A raider never stops for a target - that is
// what makes the two policies different - and a hull on its way back to the depot
// is on transit: it keeps driving and shoots on the move.

namespace Mech.Server.Systems.AI;

/// <summary>What the move slot reads: the mission's own state on one side (which task,
/// which phase, the route generation it is on) and the hull's on the other (where it is
/// going, how fast, what it believes).  The two are one row of one mech, so they are one
/// schema - a pass that binds two schemas and joins them by row number is a pass that
/// has not said what it reads.</summary>
public sealed class AiMoveColumns : Columns<AiMoveRow>
{
    // the mission
    public byte[] kind = null!, phase = null!;
    public int[] progress = null!, route_id = null!, route_seq = null!, pub_seq = null!;
    public float[] x = null!, z = null!;

    // the hull
    public float[] nav_speed = null!, nav_x = null!, nav_z = null!;
    public int[] nav_route = null!, path_i = null!;
    public byte[] etype = null!, faction = null!, lane = null!, state = null!, cover = null!;
    public float[] belief = null!, eye = null!, work = null!;
    /// <summary>The mission tag, on the hulls that carry it: a lane hull stops to work a
    /// target it can see, a raider does not.  Bound as an optional column, so the row
    /// answers the question and the pass carries nothing between its two loops.</summary>
    public byte[]? front;

    private static readonly string[] names =
    {
        "ai_task_kind", "ai_task_phase", "ai_task_progress",
        "ai_route_id", "ai_route_seq", "ai_pub_seq", "ai_task_x", "ai_task_z",
        "nav_speed", "nav_route", "nav_x", "nav_z", "path_i",
        "etype", "faction", "lane", "ai_state", "ai_cover", "ai_tgt", "gaze_eye",
        "work_remaining_time",
    };

    /// <summary>Every AI mech: the mission and the hull that walks it.</summary>
    public static readonly string[] OnMove = Components.Cat(names, AiTags.MECH);

    public AiMoveColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        kind = g.u8("ai_task_kind"); phase = g.u8("ai_task_phase");
        progress = g.i("ai_task_progress");
        route_id = g.i("ai_route_id"); route_seq = g.i("ai_route_seq");
        pub_seq = g.i("ai_pub_seq");
        x = g.f("ai_task_x"); z = g.f("ai_task_z");
        nav_speed = g.f("nav_speed"); nav_route = g.i("nav_route");
        nav_x = g.f("nav_x"); nav_z = g.f("nav_z"); path_i = g.i("path_i");
        etype = g.u8("etype"); faction = g.u8("faction"); lane = g.u8("lane");
        state = g.u8("ai_state"); cover = g.u8("ai_cover");
        belief = g.f("ai_tgt"); eye = g.f("gaze_eye");
        work = g.f("work_remaining_time");
        front = g.has(AiTags.FRONT) ? g.u8(AiTags.FRONT) : null;
    }

    public override AiMoveRow row(int i) => new AiMoveRow(this, i);
}

/// <summary>One mech, as its move slot sees it.  Every accessor is the buffer element
/// itself.</summary>
public readonly struct AiMoveRow : IRow<AiMoveColumns>
{
    private readonly AiMoveColumns _c;
    public readonly int i;

    public AiMoveRow(AiMoveColumns c, int i) { _c = c; this.i = i; }

    public AiMoveColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    // ---- the mission in hand ----------------------------------------------
    public byte kind => _c.kind[i];
    /// <summary>Where in its own kind the task stands (`TaskPhase`).</summary>
    public byte phase => _c.phase[i];
    /// <summary>How far along its lane this hull has walked.</summary>
    public int progress => _c.progress[i];
    /// <summary>The route the planner registered for this task, or -1.</summary>
    public ref int route_id => ref _c.route_id[i];

    /// <summary>Hand the driver this task generation's route, once: the publication is
    /// gated on `pub_seq == route_seq`, and the generation is bumped every time a task
    /// starts or ends, so a detour the nav layer spliced in is not thrown away next
    /// tick.</summary>
    public void publish(World world, int lane_route)
    {
        if (_c.pub_seq[i] == _c.route_seq[i]) return;        // already handed over
        _c.pub_seq[i] = _c.route_seq[i];
        if (_c.route_id[i] >= 0)
        {
            _c.nav_route[i] = _c.route_id[i];
            _c.path_i[i] = 0;
            return;
        }
        if (_c.kind[i] == TaskKind.ADVANCE_LEG && lane_route >= 0)
        {
            _c.nav_route[i] = lane_route;
            // the semantic way point is this lane point; the driver's cursor starts
            // there and steps over anything it has already passed
            _c.path_i[i] = _c.progress[i];
            return;
        }
        _c.nav_route[i] = -1;
        _c.nav_x[i] = _c.x[i];
        _c.nav_z[i] = _c.z[i];
        _c.path_i[i] = 0;
    }

    // ---- the hull ---------------------------------------------------------
    /// <summary>The speed this mech is asking its driver for.</summary>
    public ref float nav_speed => ref _c.nav_speed[i];
    /// <summary>The posture word its driver reads (`AiState`).</summary>
    public ref byte state => ref _c.state[i];
    /// <summary>s left of a work order: the machine is at the wrench, and the driver
    /// brakes through its own chain rather than through a second stopping rule.</summary>
    public float work => _c.work[i];
    /// <summary>Is this hull on the lane?  Only a lane hull has a stop-and-shoot
    /// tactic.</summary>
    public bool on_front => _c.front is not null && _c.front[i] != 0;
    public byte etype => _c.etype[i];
    /// <summary>The lane this hull walks, where it walks one.</summary>
    public byte lane => _c.lane[i];
    /// <summary>1 where the alarm owns the gun this tick: the maneuver stands down.</summary>
    public byte cover => _c.cover[i];
    public bool has_belief => _c.belief[i * 8 + 7] > 0.5f;
    /// <summary>s since the hull was last actually seen (0 = this tick).</summary>
    public float belief_age => _c.belief[i * 8 + 6];
    public Vec3 belief_pos => new(_c.belief[i * 8], _c.belief[i * 8 + 1], _c.belief[i * 8 + 2]);
    public Vec3 eye => new(_c.eye[i * 3], _c.eye[i * 3 + 1], _c.eye[i * 3 + 2]);

    /// <summary>The area the map gives this hull for its lane, published to the driver
    /// as a route id, and -1 where the map has no lanes (the range).</summary>
    public int lane_route(World world) => world.lane_route(_c.faction[i], _c.lane[i]);
}

public static class AiMove
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(AiMoveColumns.OnMove))
        {
            var c = new AiMoveColumns(g);
            foreach (var r in c)
            {
                byte kind = r.kind;
                if (kind == TaskKind.NONE) { r.nav_speed = 0f; continue; }
                byte phase = r.phase;
                // the wrench holds the machine where it stands: the driver brakes
                // with the same chain a pilot's rearm uses
                if (WorkGate.busy(r.work)) { r.nav_speed = 0f; continue; }
                bool moving = phase == TaskPhase.MOVE || phase == TaskPhase.RETURNING;
                if (!moving)
                {
                    r.nav_speed = 0f;
                    r.state = kind == TaskKind.CAPTURE_TOWN
                        ? (phase == TaskPhase.HOLDING ? AiState.HOLD : AiState.ASSAULT)
                        : AiState.ADVANCE;
                    continue;
                }
                r.publish(world, r.lane_route(world));
                // ---- posture -------------------------------------------------
                float speed = Defs.UNIT_DEFS[r.etype].speed;
                r.state = AiState.ADVANCE;
                if (r.on_front && kind == TaskKind.ADVANCE_LEG)
                {
                    // a target in sight: close the distance if it is far, else stand
                    // and work it.  The alarm owns the gun while a round is inbound
                    // and the machine keeps driving - it is not stopped by what it is
                    // shooting at.
                    if (r.cover == 0 && r.has_belief)
                    {
                        bool seen = r.belief_age <= 0f;
                        var eye = r.eye;
                        var belief = r.belief_pos;
                        float d = MathUtil.dist2d(eye.x, eye.z, belief.x, belief.z);
                        float ai_range = Defs.UNIT_DEFS[r.etype].ai_range;
                        if (seen)
                        {
                            r.state = AiState.ENGAGE;
                            if (d <= ai_range * 0.55f) speed = 0f;
                        }
                        else
                        {
                            r.state = AiState.SUPPRESS;
                            speed = 0f;
                        }
                    }
                }
                r.nav_speed = speed;
            }
        }
    }
}
