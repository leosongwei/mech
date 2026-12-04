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

public static class AiMove
{
    /// <summary>Every mech with a mission, plus the crew that publishes its route.</summary>
    public static readonly string[] OnBehavior =
        Components.Cat(AiTaskColumns.OnMech, CrewColumns.names);

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(OnBehavior))
        {
            // the query is the union of two schemas, and one group serves both: the
            // task's row names the hull, the crew's row answers for it
            var c = new AiTaskColumns(g);
            var crew = new CrewColumns(g);
            bool front = g.has(AiTags.FRONT);
            foreach (var t in c)
            {
                var r = crew.row(t);          // the same hull's crew half
                byte kind = t.kind;
                if (kind == TaskKind.NONE) { r.nav_speed = 0f; continue; }
                byte phase = t.phase;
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
                publish(world, t, r);
                // ---- posture -------------------------------------------------
                float speed = Defs.UNIT_DEFS[r.etype].speed;
                r.state = AiState.ADVANCE;
                if (front && kind == TaskKind.ADVANCE_LEG)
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
    private static void publish(World world, AiTaskRow t, CrewRow r)
    {
        if (t.pub_seq == t.route_seq) return;               // already handed over
        t.pub_seq = t.route_seq;
        if (t.route_id >= 0)
        {
            r.route = t.route_id;
            r.path_i = 0;
            return;
        }
        int lane = world.lane_route(r.faction, r.lane);
        if (t.kind == TaskKind.ADVANCE_LEG && lane >= 0)
        {
            r.route = lane;
            // the semantic way point is this lane point; the driver's cursor starts
            // there and steps over anything it has already passed
            r.path_i = t.progress;
            return;
        }
        r.route = -1;
        r.nav_x = t.x;
        r.nav_z = t.z;
        r.path_i = 0;
    }
}
