// The fixed FIFO behind a mech's current task: one running, four waiting.
//
// The whole of the mission's memory is in the mech's own components
// (`Components.AI_TASK_COMPS`), so this file is a set of record copies and nothing
// else.  It is the *only* writer of the queue columns, which is what makes "a
// supply never pre-empts" a property of the code rather than of the order the
// policies happen to run in:
//
//   * `enqueue` appends a record, refuses the same one twice, and refuses rather
//     than dropping or overwriting when the queue is full.  A policy that was
//     refused simply asks again next tick - it is evaluated every tick, so a
//     retry needs no state;
//   * `enqueue_supply` writes the supply *and* the follow-up record the current
//     task carries, or neither: a supply that arrives between a hull and the way
//     point it was walking would lose the way point;
//   * `pop` fills an empty current-task slot from the head, and a finished task
//     hands its own `ai_next_*` descriptor to `enqueue` on its way out
//     (`Systems/AI/Tasks/AiTaskExecute.cs`).
//
// Nothing here decides anything: which task to queue is a policy's
// (`AiTaskFront`, `AiTaskRaid`, `AiSupplyPolicy`), and what a task does is the
// executor's.

namespace Mech.Server.Systems.AI;

public static class AiTaskQueue
{
    /// <summary>Retire finished tasks and fill empty slots from the queue.  It runs
    /// after the policies (which read the verdict and queue what comes next) and
    /// before the executor, so a hull that finished a way point this tick starts the
    /// next one in the same tick.</summary>
    public static void run(World world, float dt)
    {
        foreach (var g in world.ecs.groups(AiTaskColumns.OnMech))
        {
            var c = new AiTaskColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                if (c.kind[i] != TaskKind.NONE && TaskFlag.has(c.flags[i], TaskFlag.DONE))
                {
                    // the task in hand named what came after it (a supply's follow-up
                    // leg, a raider's next town): that record joins the queue before
                    // the slot is emptied
                    if (c.next_kind[i] != TaskKind.NONE)
                        enqueue(t, Record.of(c.next_kind[i], c.next_town[i],
                                             c.next_x[i], c.next_z[i],
                                             c.next_progress[i], c.next_limit[i]));
                    clear(world, t);
                }
                if (c.kind[i] == TaskKind.NONE) pop(t);
            }
        }
    }

    /// <summary>The record a queue entry holds, and the one a policy hands over.</summary>
    public struct Record
    {
        public byte kind;
        public byte town;
        public float x, z;
        public int progress;
        public float limit;

        public static Record of(byte kind, byte town, float x, float z, int progress, float limit) =>
            new() { kind = kind, town = town, x = x, z = z, progress = progress, limit = limit };
    }

    /// <summary>Append one record.  Answers false when the queue is full or the same
    /// record is already waiting, and the caller's answer to that is to try again
    /// next tick.</summary>
    public static bool enqueue(AiTaskRow t, in Record rec)
    {
        int n = t.columns.q_count[t.index];
        if (n >= Defs.AI_TASK_QUEUE) return false;
        var c = t.columns;
        for (int s = 0; s < n; s++)
        {
            int b = t.index * Defs.AI_TASK_QUEUE + s;
            if (c.q_kind[b] != rec.kind || c.q_town[b] != rec.town) continue;
            if (c.q_progress[b] != rec.progress) continue;
            return false;                       // the same request, twice
        }
        write(t, n, rec);
        c.q_count[t.index] = (byte)(n + 1);
        return true;
    }

    /// <summary>Queue a supply, and the follow-up record the task in hand carries if
    /// it has one - atomically, because a supply that lands without it strands the
    /// hull at the depot with no way point to walk back to.</summary>
    public static bool enqueue_supply(AiTaskRow t)
    {
        var c = t.columns;
        if (c.supply_requested[t.index] != 0) return false;
        int n = c.q_count[t.index];
        bool follow = c.next_kind[t.index] != TaskKind.NONE;
        if (n + (follow ? 2 : 1) > Defs.AI_TASK_QUEUE) return false;
        var supply = Record.of(TaskKind.SUPPLY, 255, 0f, 0f, 0, Defs.AI_SUPPLY_TIME);
        write(t, n, supply);
        n += 1;
        if (follow)
        {
            write(t, n, Record.of(c.next_kind[t.index], c.next_town[t.index],
                                  c.next_x[t.index], c.next_z[t.index],
                                  c.next_progress[t.index], c.next_limit[t.index]));
            n += 1;
        }
        c.q_count[t.index] = (byte)n;
        c.supply_requested[t.index] = 1;
        return true;
    }

    /// <summary>Fill an empty current-task slot from the head of the queue.  A task
    /// in hand - running or finished but not yet retired - is never touched: the
    /// executor retires it, which is the only hand-off.</summary>
    public static bool pop(AiTaskRow t)
    {
        var c = t.columns;
        if (c.kind[t.index] != TaskKind.NONE) return false;
        int n = c.q_count[t.index];
        if (n == 0) return false;
        int b = t.index * Defs.AI_TASK_QUEUE;
        set(t, c.q_kind[b], c.q_town[b], c.q_x[b], c.q_z[b], (int)c.q_progress[b], c.q_limit[b]);
        // shift the rest down: four records, and a queue that is a ring buffer is one
        // more index nobody can debug
        for (int s = 1; s < n; s++)
        {
            int from = t.index * Defs.AI_TASK_QUEUE + s;
            int to = t.index * Defs.AI_TASK_QUEUE + (s - 1);
            c.q_kind[to] = c.q_kind[from]; c.q_town[to] = c.q_town[from];
            c.q_x[to] = c.q_x[from]; c.q_z[to] = c.q_z[from];
            c.q_progress[to] = c.q_progress[from]; c.q_limit[to] = c.q_limit[from];
            c.q_flags[to] = c.q_flags[from];
        }
        c.q_count[t.index] = (byte)(n - 1);
        return true;
    }

    /// <summary>How many records are waiting behind the task in hand.</summary>
    public static int pending(AiTaskRow t) => t.columns.q_count[t.index];

    /// <summary>Read the whole current task in one place, for a policy that has to
    /// know whether it is still on the way point it queued.</summary>
    public static Record current(AiTaskRow t) =>
        Record.of(t.kind, t.town, t.x, t.z, t.progress, t.limit);

    /// <summary>Put a record in the current-task slot: the executor's and
    /// `AiTaskQueue.pop`'s one door into it.</summary>
    public static void set(AiTaskRow t, byte kind, byte town, float x, float z,
                           int progress, float limit)
    {
        var c = t.columns;
        c.kind[t.index] = kind;
        c.phase[t.index] = kind == TaskKind.NONE ? TaskPhase.IDLE : TaskPhase.PLAN;
        c.flags[t.index] = TaskFlag.NEED_PLAN;
        c.town[t.index] = town;
        c.x[t.index] = x;
        c.z[t.index] = z;
        c.progress[t.index] = progress;
        c.limit[t.index] = limit;
        c.route_id[t.index] = -1;
        c.route_seq[t.index] += 1;
        c.plan_retry[t.index] = 0f;
        c.next_kind[t.index] = TaskKind.NONE;
        c.next_town[t.index] = 255;
        c.next_progress[t.index] = 0;
        c.next_limit[t.index] = 0f;
    }

    /// <summary>Retire the task in hand.  The slot goes back to `NONE`, the route the
    /// mission was following is released, and any plan generation still in flight is
    /// invalidated by the bumped `ai_route_seq`.</summary>
    public static void clear(World world, AiTaskRow t)
    {
        var c = t.columns;
        if (c.route_id[t.index] >= 0) Nav.free(world, c.route_id[t.index]);
        c.kind[t.index] = TaskKind.NONE;
        c.phase[t.index] = TaskPhase.IDLE;
        c.flags[t.index] = TaskFlag.NONE;
        c.town[t.index] = 255;
        c.x[t.index] = 0f; c.z[t.index] = 0f;
        c.progress[t.index] = 0;
        c.limit[t.index] = 0f;
        c.route_id[t.index] = -1;
        c.route_seq[t.index] += 1;
        c.next_kind[t.index] = TaskKind.NONE;
        c.next_town[t.index] = 255;
    }

    private static void write(AiTaskRow t, int slot, in Record rec)
    {
        var c = t.columns;
        int b = t.index * Defs.AI_TASK_QUEUE + slot;
        c.q_kind[b] = rec.kind;
        c.q_town[b] = rec.town;
        c.q_x[b] = rec.x;
        c.q_z[b] = rec.z;
        c.q_progress[b] = rec.progress;
        c.q_limit[b] = rec.limit;
        c.q_flags[b] = 0;
    }
}
