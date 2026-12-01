// The planner: the one system that turns a task's target into a route.
//
// A task says *what* ("the town at index 4", "the depot at this point"); this says
// *where the machine goes to get there*, once, and hands the result to the driver as
// a route id and a generation (`ai_route_id` / `ai_route_seq`).  It never drives, and
// it never confirms anything: a route is not an arrival.
//
// Which planner a task gets is the mission's business and nothing else's:
//
//   * a lane leg has no plan at all - the lane *is* the route (`World.lane_route`),
//     and the task's semantic way point is an index into it;
//   * a town is planned at two scales by the raider's own planner (`Raid.plan_to`):
//     the 128 m force gradient across the open field, and the facet navmesh for the
//     last few hundred metres into the streets;
//   * a return to the depot is planned on the facets alone - it is a few kilometres
//     across ground the hull can see.
//
// A plan that fails leaves the task in `PLAN` and sets `ai_plan_retry`; the same
// timer is what stops a hull that cannot reach its target from planning every tick
// for the rest of the battle.

namespace Mech.Server.Systems.AI;

public static class AiPlan
{
    /// <summary>Facet expansions a return leg may spend in one plan.</summary>
    public const int RETURN_BUDGET = 120000;

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var pos = e.fv("pos");
        foreach (var g in e.groups(AiTaskColumns.OnMech))
        {
            var c = new AiTaskColumns(g);
            bool raider = g.has(AiTags.RAID);
            foreach (var t in c)
            {
                int i = t.index;
                if (c.plan_retry[i] > 0f) c.plan_retry[i] = MathF.Max(0f, c.plan_retry[i] - dt);
                byte kind = c.kind[i];
                if (kind == TaskKind.NONE) continue;
                if (TaskFlag.has(c.flags[i], TaskFlag.DONE)) continue;
                if (!TaskFlag.has(c.flags[i], TaskFlag.NEED_PLAN)) continue;
                if (c.plan_retry[i] > 0f) continue;
                c.flags[i] &= unchecked((byte)~TaskFlag.NEED_PLAN);
                float px = pos.get(t.eid, 0), pz = pos.get(t.eid, 2);
                switch (kind)
                {
                    case TaskKind.ADVANCE_LEG:
                        // the lane is the route: nothing to plan, and a map with no
                        // lanes gets the bare point the policy already wrote
                        c.phase[i] = TaskPhase.MOVE;
                        break;
                    case TaskKind.RELEASE_LOITER_ALL:
                        c.phase[i] = TaskPhase.RELEASING;
                        break;
                    case TaskKind.CAPTURE_TOWN:
                        plan_town(world, c, t, raider, px, pz);
                        break;
                    case TaskKind.SUPPLY:
                        if (c.phase[i] != TaskPhase.PLAN_RETURN) break;
                        plan_return(world, c, t, px, pz);
                        break;
                }
            }
        }
    }

    /// <summary>A town: the raider's strategic plan, or - for a mission that is not
    /// a raider, and for the last few hundred metres - the facets.  The route ends at
    /// the point the task named, which for a raider is the middle of the town it is
    /// about to stand next to (`AiTaskExecute.TOWN_STOP` decides when it is close
    /// enough).</summary>
    private static void plan_town(World world, AiTaskColumns c, AiTaskRow t,
                                  bool raider, float px, float pz)
    {
        int i = t.index;
        List<(float x, float z)> pts = new();
        int faction = world.ecs.uv("faction")[t.eid];
        if (raider && c.town[i] < world.towns.Count)
            pts = Raid.plan_to(world, faction, px, pz, c.town[i]);
        if (pts.Count < 2) pts = facets(world, t.eid, px, pz, c.x[i], c.z[i]);
        if (_commit(world, c, t, pts)) { c.phase[i] = TaskPhase.MOVE; return; }
        // no plan at all: walk at the point and let the local layer find the way
        // round what is in between, which is what a raider did before the street
        // plan existed
        _point(world, c, t);
        c.phase[i] = TaskPhase.MOVE;
    }

    /// <summary>The way back: facets, from wherever the hull is standing now to the
    /// service ring of the depot (`AiSupply` chose it, and will re-choose if the town
    /// changes hands while we drive).</summary>
    private static void plan_return(World world, AiTaskColumns c, AiTaskRow t, float px, float pz)
    {
        int i = t.index;
        var pts = facets(world, t.eid, px, pz, c.x[i], c.z[i]);
        if (_commit(world, c, t, pts)) { c.phase[i] = TaskPhase.RETURNING; return; }
        // the depot is kilometres away and the facet search is a local one: drive at
        // the ring and let `Paths` take the obstacles as they come
        _point(world, c, t);
        c.phase[i] = TaskPhase.RETURNING;
    }

    /// <summary>One facet plan over the whole way, if the search can pay for it.
    /// `RETURN_BUDGET` is what a return leg is allowed: three kilometres of open
    /// ground is a few tens of thousands of expansions at 16 m a facet, and a hull
    /// that cannot be planned for is driven at its point instead.</summary>
    private static List<(float x, float z)> facets(World world, int eid,
                                                   float px, float pz, float gx, float gz) =>
        Paths.plan(world.terrain, NavProfile.of(world.ecs.uv("etype")[eid]),
                   px, pz, gx, gz, RETURN_BUDGET);

    /// <summary>No route: the task's own point, published as a bare aim point
    /// (`nav_route = -1`), which the driver pursues and the detour layer bends.</summary>
    private static void _point(World world, AiTaskColumns c, AiTaskRow t)
    {
        int i = t.index;
        if (c.route_id[i] >= 0) Nav.free(world, c.route_id[i]);
        c.route_id[i] = -1;
        c.route_seq[i] += 1;
        c.plan_retry[i] = 0f;
    }

    /// <summary>Register a plan as this task's route.  A plan shorter than a leg is
    /// not a plan: the task stays in `PLAN` and waits out `AI_PLAN_GAP`.</summary>
    private static bool _commit(World world, AiTaskColumns c, AiTaskRow t,
                                List<(float x, float z)> pts)
    {
        int i = t.index;
        if (pts.Count < 2)
        {
            c.plan_retry[i] = Defs.AI_PLAN_GAP;
            return false;
        }
        if (c.route_id[i] >= 0) Nav.free(world, c.route_id[i]);
        c.route_id[i] = Nav.add(world, pts);
        c.route_seq[i] += 1;                 // the driver has to be handed this one
        c.plan_retry[i] = 0f;
        return true;
    }
}
