// The raiding mission, as a policy: pick the weak spot, queue the town, walk it.
//
// The route is the strategic planner's (`Systems/AI/Strategies/Raid.cs`), and it has
// not changed: A* over a 128 m force gradient from the hull to the town, then the
// facet navmesh for the last few hundred metres.  What changed is where the mission
// *state* lives.  There is no per-party table of routes and targets any more - a
// raider's town is its own component (`ai_goal`), its route is its own task's
// (`ai_route_id`), the time it has spent pushing at something is its own
// `raid_stuck`, and a party's hulls never share any of it.
//
// The tick is a queue and a stuck watch:
//
//   * no task in hand and none waiting -> choose a town and queue `CAPTURE_TOWN`
//     with the party's hold time as its limit;
//   * pushing at something for `Raid.STUCK_SKIP` seconds -> hand the task back to the
//     planner, which re-plans from where the hull actually stands (the old mission
//     stepped its own cursor over the way point instead, which lost the fact that it
//     had arrived nowhere);
//   * a supply waiting its turn blocks new ordinary tasks, the same as the lane.
//
// The 90 s hold, the capture itself and the "keep the ring" behaviour are not here:
// the hold is a phase of the task (`AiTaskExecute`), standing still is the move
// slot's posture (`AiMove`), and the town changes hands in `Waves`.

namespace Mech.Server.Systems.AI;

public static class AiTaskRaid
{
    /// <summary>Every mech on a raiding party: the mission's row, narrowed by the tag
    /// that says whose mission it is.</summary>
    public static readonly string[] OnRaid = Components.Cat(AiTaskColumns.OnMech, AiTags.RAID);

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var stuck = e.fv("raid_stuck");
        var vel_cmd = e.fv("vel_cmd");
        var vel = e.fv("vel");
        foreach (var g in e.groups(OnRaid))
        {
            var c = new AiTaskColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                int eid = t.eid;
                byte kind = c.kind[i];
                bool running = kind != TaskKind.NONE && !TaskFlag.has(c.flags[i], TaskFlag.DONE);
                if (running && kind == TaskKind.CAPTURE_TOWN && c.phase[i] == TaskPhase.MOVE)
                    watch_stuck(world, c, t, stuck, vel_cmd, vel, dt);
                if (c.supply_requested[i] != 0) continue;
                if (running) continue;
                // the town this hull was working is not worth working any more: it
                // is ours (the hold ran out and took it), it is the enemy's no longer,
                // or it never existed
                if (kind == TaskKind.CAPTURE_TOWN && TaskFlag.has(c.flags[i], TaskFlag.SUCCEEDED))
                    c.goal[i] = Raid.NO_TOWN;
                int goal = c.goal[i];
                if (goal != Raid.NO_TOWN && goal < world.towns.Count
                    && world.towns[goal].owner != 1 - c.faction[i])
                    goal = Raid.NO_TOWN;
                if (goal == Raid.NO_TOWN)
                    goal = Raid.choose_town(world, c.faction[i], c.lane[i]);
                c.goal[i] = (byte)goal;
                float tx, tz;
                if (goal == Raid.NO_TOWN)
                {
                    (tx, tz) = Policy.enemy_base(world, c.faction[i]);
                }
                else
                {
                    tx = world.towns[goal].x;
                    tz = world.towns[goal].z;
                }
                AiTaskQueue.enqueue(t, AiTaskQueue.Record.of(
                    TaskKind.CAPTURE_TOWN, (byte)goal, tx, tz, 0, Raid.RAID_HOLD));
            }
        }
    }

    /// <summary>The seconds this hull has spent pushing at something: the command and
    /// the real velocity are both in the ECS, and a hull making a quarter of what it
    /// asked for is against a wall, a trunk or a house.  After `STUCK_SKIP` the route
    /// is handed back to the planner, which reads the ground the hull is actually on.
    /// </summary>
    private static void watch_stuck(World world, AiTaskColumns c, AiTaskRow t, FView stuck,
                                    FView vel_cmd, FView vel, float dt)
    {
        int i = t.index;
        int eid = t.eid;
        float cx = vel_cmd.get(eid, 0), cz = vel_cmd.get(eid, 2);
        float rx = vel.get(eid, 0), rz = vel.get(eid, 2);
        float want = MathF.Sqrt(cx * cx + cz * cz);
        float real = MathF.Sqrt(rx * rx + rz * rz);
        if (want < 1f || real >= MathF.Min(Raid.STUCK_RATE * want, Raid.STUCK_FAST))
        {
            stuck[eid] = 0f;
            return;
        }
        stuck[eid] += dt;
        if (stuck[eid] < Raid.STUCK_SKIP) return;
        stuck[eid] = 0f;
        // the route goes back to the planner, and the plan generation is bumped so
        // the driver is handed the new one on the next tick
        if (c.route_id[i] >= 0) Nav.free(world, c.route_id[i]);
        c.route_id[i] = -1;
        c.route_seq[i] += 1;
        c.flags[i] |= TaskFlag.NEED_PLAN;
    }
}
