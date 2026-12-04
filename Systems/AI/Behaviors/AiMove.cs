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

/// <summary>A crew's columns plus the driver's route cursor: everything the move slot
/// publishes, in one schema.  `nav_*` is what this pass writes and the driver reads,
/// and `path_i` is the cursor the publication resets - one row of one hull is the whole
/// exchange, so they are bound together.
/// </summary>
public sealed class MoveBehaviorColumns : CrewColumns
{
    public int[] path_i = null!;

    /// <summary>Every mech with a mission and the crew that publishes its route.</summary>
    public static readonly string[] OnBehavior =
        Components.Cat(Components.Cat(AiTaskColumns.OnMech, "path_i"), names);

    public MoveBehaviorColumns(Group g) : base(g) { }

    public override string[] Names => OnBehavior;

    protected override void bind(Group g)
    {
        base.bind(g);
        path_i = g.i("path_i");
    }
}

public static class AiMove
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(MoveBehaviorColumns.OnBehavior))
        {
            var c = new AiTaskColumns(g);
            var crew = new MoveBehaviorColumns(g);
            bool front = g.has(AiTags.FRONT);
            foreach (var t in c)
            {
                int i = t.index;
                byte kind = c.kind[i];
                if (kind == TaskKind.NONE) { crew.nav_speed[i] = 0f; continue; }
                byte phase = c.phase[i];
                // the wrench holds the machine where it stands: the driver brakes
                // with the same chain a pilot's rearm uses
                if (WorkGate.busy(world, t.eid)) { crew.nav_speed[i] = 0f; continue; }
                bool moving = phase == TaskPhase.MOVE || phase == TaskPhase.RETURNING;
                if (!moving)
                {
                    crew.nav_speed[i] = 0f;
                    crew.state[i] = kind == TaskKind.CAPTURE_TOWN
                        ? (phase == TaskPhase.HOLDING ? AiState.HOLD : AiState.ASSAULT)
                        : AiState.ADVANCE;
                    continue;
                }
                publish(world, c, crew, t);
                // ---- posture -------------------------------------------------
                float speed = Defs.UNIT_DEFS[crew.etype[i]].speed;
                crew.state[i] = AiState.ADVANCE;
                if (front && kind == TaskKind.ADVANCE_LEG)
                {
                    // a target in sight: close the distance if it is far, else stand
                    // and work it.  The alarm owns the gun while a round is inbound
                    // and the machine keeps driving - it is not stopped by what it is
                    // shooting at.
                    var r = crew.row(i);
                    if (crew.cover[i] == 0 && r.has_belief)
                    {
                        bool seen = r.belief_age <= 0f;
                        var eye = r.eye;
                        var belief = r.belief_pos;
                        float d = MathUtil.dist2d(eye.x, eye.z, belief.x, belief.z);
                        float ai_range = Defs.UNIT_DEFS[crew.etype[i]].ai_range;
                        if (seen)
                        {
                            crew.state[i] = AiState.ENGAGE;
                            if (d <= ai_range * 0.55f) speed = 0f;
                        }
                        else
                        {
                            crew.state[i] = AiState.SUPPRESS;
                            speed = 0f;
                        }
                    }
                }
                crew.nav_speed[i] = speed;
            }
        }
    }

    /// <summary>Hand the driver the route this task generation wants, once.
    ///
    /// A lane hull's route is the map's own lane (`World.lane_route`), which the
    /// state owns and the task never frees; a raider's and a return leg's route is
    /// registered by `AiPlan` and owned by the task, which releases it when the task
    /// is retired.  On a map with no lanes the lane hull is given a bare point, the
    /// same way the old lane policy did.
    ///
    /// The generation is the task's `ai_route_seq`: it is bumped every time a task
    /// starts or ends, so a route published for the last task is never mistaken for
    /// this one's.
    /// </summary>
    private static void publish(World world, AiTaskColumns c, MoveBehaviorColumns crew,
                                AiTaskRow t)
    {
        int i = t.index;
        if (c.pub_seq[i] == c.route_seq[i]) return;         // already handed over
        c.pub_seq[i] = c.route_seq[i];
        if (c.route_id[i] >= 0)
        {
            crew.nav_route[i] = c.route_id[i];
            crew.path_i[i] = 0;
            return;
        }
        int lane = world.lane_route(crew.faction[i], crew.lane[i]);
        if (c.kind[i] == TaskKind.ADVANCE_LEG && lane >= 0)
        {
            crew.nav_route[i] = lane;
            // the semantic way point is this lane point; the driver's cursor starts
            // there and steps over anything it has already passed
            crew.path_i[i] = c.progress[i];
            return;
        }
        crew.nav_route[i] = -1;
        crew.nav_x[i] = c.x[i];
        crew.nav_z[i] = c.z[i];
        crew.path_i[i] = 0;
    }
}
