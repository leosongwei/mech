// The lane, for the hulls that carry no mission of their own: a carrier and a man.
//
// A mech crew's lane service is a task (`Systems/AI/Tasks/AiTaskFront.cs`) because a
// mech can be sent back to a depot, can be given a batch of loitering rounds and can
// hold a town.  A carrier and a rifleman do one thing - walk their lane, stop when
// something is in the sight, hose the ground when it is gone - and they have always
// done it with two writes and a state word.  This is that, unchanged: the same route
// on first order, the same 55 % of the machine's engagement range as the distance at
// which it stops to work a target, the same stand-and-suppress while the memory
// walks.
//
// It is not a policy over tasks and it never touches a mech: a hull in the mission
// stage's query owns `nav_*` through `AiMove`, and this pass skips it by component
// (`ai_task_kind` is on a mech crew and on nothing else).

namespace Mech.Server.Systems.AI;

public static class AiLane
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(CrewColumns.OnCrew))
        {
            if (!g.has(AiTags.FRONT)) continue;
            if (g.has("ai_task_kind")) continue;         // a mech's lane is a task
            var c = new CrewColumns(g);
            foreach (var r in c)
            {
                var s = Policy.sense(world, c, r.index);
                // a round is coming for this hull: the alarm owns the gun this tick
                // and the crew keeps driving (the machine is not stopped by what it
                // is shooting at)
                if (s.covered)
                {
                    r.state_mem = AiState.ADVANCE;
                    _route(world, c, r);
                    Policy.cruise(c, r.index);
                    continue;
                }
                decide(world, c, r, s);
            }
        }
    }

    /// <summary>One tick of the tactic: state out, intent out, nothing else.</summary>
    private static void decide(World world, CrewColumns c, CrewRow r, in Situation s)
    {
        int i = r.index;
        var d = Defs.UNIT_DEFS[r.etype];
        _route(world, c, r);

        // ---- a target in sight -------------------------------------------------
        if (s.target >= 0 && s.target_seen)
        {
            r.state_mem = AiState.ENGAGE;
            if (s.target_dist > d.ai_range * 0.55f) Policy.cruise(c, i);
            else Policy.halt(c, i);              // close enough: stand and shoot it out
            return;
        }
        // ---- lost it: hose where it went --------------------------------------
        if (s.target_known)
        {
            r.state_mem = AiState.SUPPRESS;
            Policy.halt(c, i);
            return;
        }
        r.state_mem = AiState.ADVANCE;
        Policy.cruise(c, i);
    }

    /// <summary>The lane it was spawned on (`World.register_routes`), or - on a map
    /// with no lanes at all, the range - the enemy command post as a point.</summary>
    private static void _route(World world, CrewColumns c, CrewRow r)
    {
        if (r.route >= 0) return;
        int lane = world.lane_route(r.faction, r.lane);
        float speed = Defs.UNIT_DEFS[r.etype].speed;
        if (lane >= 0)
        {
            Policy.route(c, r.index, lane, speed);
            return;
        }
        var (bx, bz) = Policy.enemy_base(world, r.faction);
        Policy.point(c, r.index, bx, bz, speed);
    }
}
