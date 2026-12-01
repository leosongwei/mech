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
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var nav_route = e.iv("nav_route");
        var nav_x = e.fv("nav_x");
        var nav_z = e.fv("nav_z");
        var nav_speed = e.fv("nav_speed");
        var path_i = e.iv("path_i");
        var belief = e.fv("ai_tgt");

        foreach (var g in e.groups(AiTaskColumns.OnMech))
        {
            var c = new AiTaskColumns(g);
            var crew = new CrewColumns(g);
            bool front = g.has(AiTags.FRONT);
            foreach (var t in c)
            {
                int i = t.index;
                int eid = t.eid;
                byte kind = c.kind[i];
                if (kind == TaskKind.NONE) { nav_speed[eid] = 0f; continue; }
                byte phase = c.phase[i];
                // the wrench holds the machine where it stands: the driver brakes
                // with the same chain a pilot's rearm uses
                if (WorkGate.busy(world, eid)) { nav_speed[eid] = 0f; continue; }
                bool moving = phase == TaskPhase.MOVE || phase == TaskPhase.RETURNING;
                if (!moving)
                {
                    nav_speed[eid] = 0f;
                    crew.state[i] = kind == TaskKind.CAPTURE_TOWN
                        ? (phase == TaskPhase.HOLDING ? AiState.HOLD : AiState.ASSAULT)
                        : AiState.ADVANCE;
                    continue;
                }
                publish(world, c, crew, t, nav_route, nav_x, nav_z, path_i);
                // ---- posture -------------------------------------------------
                float speed = Defs.UNIT_DEFS[crew.etype[i]].speed;
                crew.state[i] = AiState.ADVANCE;
                if (front && kind == TaskKind.ADVANCE_LEG)
                {
                    // a target in sight: close the distance if it is far, else stand
                    // and work it.  The alarm owns the gun while a round is inbound
                    // and the machine keeps driving - it is not stopped by what it is
                    // shooting at.
                    if (crew.cover[i] == 0 && belief[i * 8 + 7] > 0.5f)
                    {
                        bool seen = belief[i * 8 + 6] <= 0f;
                        var eye = crew.row(i).eye;
                        float d = MathUtil.dist2d(eye.x, eye.z, belief[i * 8], belief[i * 8 + 2]);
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
                nav_speed[eid] = speed;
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
    private static void publish(World world, AiTaskColumns c, CrewColumns crew, AiTaskRow t,
                                IView nav_route, FView nav_x, FView nav_z, IView path_i)
    {
        int i = t.index;
        if (c.pub_seq[i] == c.route_seq[i]) return;         // already handed over
        c.pub_seq[i] = c.route_seq[i];
        int eid = t.eid;
        if (c.route_id[i] >= 0)
        {
            nav_route[eid] = c.route_id[i];
            path_i[eid] = 0;
            return;
        }
        int lane = world.lane_route(crew.faction[i], crew.lane[i]);
        if (c.kind[i] == TaskKind.ADVANCE_LEG && lane >= 0)
        {
            nav_route[eid] = lane;
            // the semantic way point is this lane point; the driver's cursor starts
            // there and steps over anything it has already passed
            path_i[eid] = c.progress[i];
            return;
        }
        nav_route[eid] = -1;
        nav_x[eid] = c.x[i];
        nav_z[eid] = c.z[i];
        path_i[eid] = 0;
    }
}
