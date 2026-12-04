// The lane mission, as a policy: it queues one semantic way point at a time.
//
// A front hull does not drive - it *walks the lane*, and what a tick of that looks
// like is a task.  `ADVANCE_LEG` names the next lane point at least `AI_LEG_SPAN`
// metres further on; when the driver really gets there the executor says so, and this
// policy queues the one after it.  That is the whole loop, and it is what gives the
// mission somewhere to stand while a supply waits its turn: the leg in hand finishes,
// the queue's head becomes the current task, and the lane carries on from wherever
// the depot let the hull go.
//
// The stop-and-shoot tactic is not here - it is the move slot's posture
// (`Systems/AI/Behaviors/AiMove.cs`), because it decides a *speed* every tick and this
// decides a *task* once every few hundred metres.
//
// No new ordinary task is queued while a supply is waiting (`ai_supply_requested`):
// the queue is FIFO, and a leg queued behind the supply would be walked after it, so
// the policy stops queueing and lets the queue drain.

namespace Mech.Server.Systems.AI;

/// <summary>The lane policy's schema: the mission's own state, narrowed to the hulls
/// that walk a lane.  Everything it reads is a task column, so its row is the mission's
/// row - the query is the whole of what this policy adds.</summary>
public sealed class FrontColumns : AiTaskColumns
{
    private static readonly string[] front_names =
        Components.Cat(Components.Cat(names, AiTags.MECH), AiTags.FRONT);

    /// <summary>Every mech walking a lane.</summary>
    public static readonly string[] OnFront = front_names;

    public FrontColumns(Group g) : base(g) { }

    public override string[] Names => front_names;
}

public static class AiTaskFront
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(FrontColumns.OnFront))
        {
            var c = new FrontColumns(g);
            foreach (var t in c)
            {
                // a supply is waiting its turn: queue nothing that would outrank it
                if (t.supply_waiting) continue;
                byte kind = t.kind;
                if (!t.done && kind != TaskKind.NONE) continue;   // one task is in hand
                // the leg that just finished is the one the cursor is standing on
                if (kind == TaskKind.ADVANCE_LEG && t.has(TaskFlag.SUCCEEDED))
                {
                    t.lane_cursor = Math.Max(t.lane_cursor, t.progress);
                }
                var (tx, tz, next) = waypoint(world, t.faction, t.lane,
                                              t.pos.x, t.pos.z, t.lane_cursor);
                AiTaskQueue.enqueue(t, AiTaskQueue.Record.of(
                    TaskKind.ADVANCE_LEG, 255, tx, tz, next, 0f));
            }
        }
    }

    /// <summary>The lane point this hull walks to next: at least `AI_LEG_SPAN` of lane
    /// measured from where it stands now, so a leg is a leg and not the 55 m between
    /// two way points.  On a map with no lanes (the range) it is the enemy command
    /// post, which is the same point the old lane policy pointed a drone at.</summary>
    private static (float x, float z, int index) waypoint(World world, int faction, int lane,
                                                          float px, float pz, int cursor)
    {
        var route = Nav.get(world, world.lane_route(faction, lane));
        if (route is null)
        {
            var (bx, bz) = Policy.enemy_base(world, (byte)faction);
            return (bx, bz, -1);
        }
        int n = route.pts.Count;
        int start = Math.Min(Math.Max(cursor, 0), n - 1);
        // the nearest lane point to the hull, searched forward from the cursor: a
        // hull that was shoved backwards does not walk back to collect the lane
        int from = start;
        float best = float.PositiveInfinity;
        for (int k = start; k < n; k++)
        {
            float d = MathUtil.dist2d(px, pz, route.pts[k].x, route.pts[k].z);
            if (d >= best) continue;
            best = d;
            from = k;
        }
        // ...then forward until a leg's worth of lane has gone by
        int k2 = from;
        float run = 0f;
        while (k2 + 1 < n && run < Defs.AI_LEG_SPAN)
        {
            var (ax, az) = route.pts[k2];
            var (bx, bz) = route.pts[k2 + 1];
            run += MathUtil.dist2d(ax, az, bx, bz);
            k2 += 1;
        }
        var (tx, tz) = route.pts[k2];
        return (tx, tz, k2);
    }
}
