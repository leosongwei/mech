// Which loitering munition goes after which contact: the side's decision, made once a
// tick over the whole table.
//
// A round used to pick for itself - first hull in its aperture, nearest its stare point
// - and that is not a decision a flock can make.  Twenty rounds put over one town all
// see the same first hull, all take it, one machine absorbs the flight.  So the picking
// is here instead, and a round with no assignment only searches (`Systems/Recon.cs`).
//
// Three rules, and they are the whole system:
//
//   * **nearest first**, one contact at a time.  Every pair (round, contact) inside
//     `REACH` is a candidate; the list is sorted by distance and walked once, so the
//     closest round in the whole picture gets its hull first, and a round is never sent
//     past a nearer one to the same place.  Sorting the pairs (rather than walking the
//     contacts) is what makes the answer a property of the geometry and not of the order
//     the table happens to be in;
//   * **at most `PER_TARGET` rounds per contact.**  Four is more than one hull's worth of
//     interceptors, and not enough to empty the sky on one target's head;
//   * **one round per `ALLOC` seconds per contact.**  A contact with room for more takes
//     a single round each time its timer (`LinkRow.alloc_timer`) comes round.  Rounds
//     assigned in one tick fly one bearing and arrive as one cluster, which one burst of
//     proximity-fused 30 mm answers; a second apart they come in over four different
//     bearings, and the hull has to keep answering for them.  A hull that dies in the
//     meantime leaves the later rounds high with somewhere to climb back to.
//
// What the round is given is the seeker's own shape, not a special case: `target`, the
// deck of the hull in `tgt_mem`, the hull's velocity in `tgt_vel`, `stare_ok` set.
// `Systems/Seeker.cs` runs later in the same tick and refreshes all four off the live
// hull, so a round assigned a hull it can see starts the flight already locked.
//
// The contact keeps the list (`LinkRow.drones`), which is how the cap is enforced and how
// a round comes off a contact that has died: an entry pointing at a dead round, or at a
// round whose `target` is no longer that contact, is dropped before the walk.

using Microsoft.Extensions.Logging;

namespace Mech.Server.Systems;

public static class Targeting
{
    /// <summary>How far a round may be sent at a contact: 3 km, the same reach its tube
    /// already had (`Defs.DRONE_REACH`, `Defs.LOITER_TOWN_REACH`).  A munition cruises at
    /// 41.7 m/s, so this is eighty seconds of flight - a fifth of the battery - and a
    /// round is only ever sent at what the side can still see.</summary>
    public const float REACH = 3000f;

    /// <summary>How many rounds one contact may soak up.</summary>
    public const int PER_TARGET = 4;

    /// <summary>How long a contact waits between two rounds: one second.  A contact with
    /// room for more takes a single round each time this elapses, and the wait starts
    /// again the moment one is sent.</summary>
    public const float ALLOC = 1f;

    private static readonly ILogger log = MechLog.get("mech.munition");

    // reused buffers: the free rounds, this tick's pairs, and who has been taken
    private static readonly List<int> _free = new();
    private static readonly List<(float d, int pid, int tid)> _pairs = new();
    private static readonly HashSet<int> _taken = new();

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var rounds = world.projectiles();
        // once a second, the picture in numbers: how many hulls of each side are actually
        // alive, how many rows each table holds, and how many of those rows have no hull
        // behind them any more - a leftover row is what "targets everywhere" looks like
        // from inside
        if (log.IsEnabled(LogLevel.Debug) && world.tick % 30 == 0) _census(world, rounds);
        for (int f = 0; f < world.links.Length; f++)
        {
            var link = world.links[f];
            _clean(world, link, f);
            if (log.IsEnabled(LogLevel.Debug) && world.tick % 30 == 0)
                _trace(world, f, link, rounds);
            if (link.rows.Count == 0) continue;
            // every contact with room for more counts up towards its next round, whether
            // or not there is anything free to send: a contact that has waited out the
            // interval takes the next round that comes into reach on the tick it does
            foreach (var (_, row) in link.rows)
            {
                if (!row.is_hull || row.drones.Count >= PER_TARGET) continue;
                row.alloc_timer = MathF.Min(row.alloc_timer + dt, ALLOC);
            }
            _free.Clear();
            foreach (int pid in rounds)
            {
                if (!e.is_alive(pid)) continue;
                if (e.uv("faction")[pid] != f) continue;
                if (e.uv("proj_kind")[pid] != Defs.PROJ_DRONE) continue;
                if (!Flights.flying(e.fv("first_hit_t")[pid])) continue;
                if (e.iv("target")[pid] >= 0) continue;
                _free.Add(pid);
            }
            if (_free.Count == 0) continue;
            _pairs.Clear();
            foreach (var (tid, row) in link.rows)
            {
                if (!row.is_hull || row.drones.Count >= PER_TARGET) continue;
                foreach (int pid in _free)
                {
                    var p = e.fv("pos").get3(pid);
                    float d = MathUtil.dist2d(p.x, p.z, row.pos.x, row.pos.z);
                    if (d > REACH) continue;
                    _pairs.Add((d, pid, tid));
                }
            }
            if (_pairs.Count == 0) continue;
            // nearest pair first, and the ids break the ties: two runs of the same world
            // answer the same way whatever order the table was filled in
            _pairs.Sort((a, b) => a.d != b.d ? a.d.CompareTo(b.d)
                             : a.pid != b.pid ? a.pid.CompareTo(b.pid)
                                              : a.tid.CompareTo(b.tid));
            _taken.Clear();
            foreach (var (_, pid, tid) in _pairs)
            {
                if (_taken.Contains(pid)) continue;
                var row = link.get(tid);
                if (row is null || row.drones.Count >= PER_TARGET) continue;
                // one round per contact per interval: the list is distance-ordered, so the
                // first pair a contact owns is its nearest free round, and the ones behind
                // it belong to a later second
                if (row.alloc_timer < ALLOC) continue;
                _assign(world, e, row, pid, tid);
                row.alloc_timer = 0f;
                _taken.Add(pid);
            }
        }
    }

    /// <summary>Hand this contact to this round.</summary>
    private static void _assign(World world, ECS e, LinkRow row, int pid, int tid)
    {
        e.iv("target")[pid] = tid;
        e.fv("tgt_mem").set3(pid, Head.deck(world, tid));
        e.fv("tgt_vel").set3(pid, row.vel);
        e.uv("stare_ok")[pid] = 1;
        row.drones.Add(pid);

        if (log.IsEnabled(LogLevel.Debug))
            log.LogDebug("munition {pid} sent after hull {tid} ({dist:F0} m away,"
                         + " {n} on it)", pid, tid,
                         MathUtil.dist2d(e.fv("pos").get3(pid).x, e.fv("pos").get3(pid).z,
                                         row.pos.x, row.pos.z), row.drones.Count);
    }

    /// <summary>One line a second: the hulls, the rows and the rounds, side by side.</summary>
    private static void _census(World world, int[] rounds)
    {
        var e = world.ecs;
        var apc = new int[world.links.Length];
        var mech = new int[world.links.Length];
        foreach (var g in e.groups("combat", "etype", "faction"))
        {
            var et = g.u8("etype");
            var fac = g.u8("faction");
            for (int k = 0; k < g.n; k++)
            {
                if (fac[k] >= apc.Length) continue;
                if (et[k] == Defs.ETYPE_APC) apc[fac[k]]++;
                else if (et[k] == Defs.ETYPE_MECH) mech[fac[k]]++;
            }
        }
        int idle = 0, hunting = 0, orphan = 0;
        foreach (int pid in rounds)
        {
            if (!e.is_alive(pid) || e.uv("proj_kind")[pid] != Defs.PROJ_DRONE) continue;
            if (!Flights.flying(e.fv("first_hit_t")[pid])) continue;
            if (e.iv("target")[pid] < 0) idle++;
            else
            {
                hunting++;
                if (!e.has(e.iv("target")[pid], "pos")) orphan++;
            }
        }
        var side = new System.Text.StringBuilder();
        for (int f = 0; f < world.links.Length; f++)
        {
            int rows = 0, current = 0, ghost = 0;
            foreach (var (eid, row) in world.links[f].rows)
            {
                if (!row.is_hull) continue;
                rows++;
                if (row.stale <= Datalink.CURRENT) current++;
                if (!e.has(eid, "etype")) ghost++;
            }
            side.Append($" | hull f{f}: apc={apc[f]} mech={mech[f]}"
                        + $" | table f{f}: rows={rows} current={current}"
                        + $" no-hull-behind={ghost}");
        }
        log.LogDebug("census t={t:0.0}: munitions hunting={hunting} idle={idle}"
                     + " no-hull-target={orphan}{sides}",
                     world.time, hunting, idle, orphan, side.ToString());
    }

    /// <summary>One line a second naming every round this side has in the air.  An idle round
    /// says what it is circling, the nearest contact on the table, and why it was not sent
    /// there - past `REACH`, that contact already has its `PER_TARGET`, or that its timer has
    /// not come round yet.  A round with a target says
    /// which hull, how far its aim point is, how long ago anybody saw that hull, whether the
    /// hull behind the id still exists, and how high the round is flying: a round that keeps
    /// diving and pulling up over a hull it cannot hit is a picture no counter shows.  DEBUG
    /// only: a battle has a hundred rounds in the air and this is a diagnostic.</summary>
    private static void _trace(World world, int faction, LinkTable link, int[] rounds)
    {
        var e = world.ecs;
        int hulls = 0, room = 0;
        foreach (var (_, row) in link.rows)
        {
            if (!row.is_hull) continue;
            hulls++;
            if (row.drones.Count < PER_TARGET) room++;
        }
        var free = new List<int>();
        var sent = new List<int>();
        foreach (int pid in rounds)
        {
            if (!e.is_alive(pid) || e.uv("faction")[pid] != faction) continue;
            if (e.uv("proj_kind")[pid] != Defs.PROJ_DRONE) continue;
            if (!Flights.flying(e.fv("first_hit_t")[pid])) continue;
            (e.iv("target")[pid] >= 0 ? sent : free).Add(pid);
        }
        if (free.Count == 0 && sent.Count == 0) return;
        log.LogDebug("targeting f{f}: {hulls} contacts, {room} with room, {idle} idle,"
                     + " {n} on a hull", faction, hulls, room, free.Count, sent.Count);
        foreach (int pid in sent)
        {
            int tid = e.iv("target")[pid];
            var p = e.fv("pos").get3(pid);
            var aim = e.fv("tgt_mem").get3(pid);
            float d = MathUtil.dist2d(p.x, p.z, aim.x, aim.z);
            string hull = e.has(tid, "pos")
                ? $"{MathUtil.dist2d(p.x, p.z, e.fv("pos").get3(tid).x,
                                     e.fv("pos").get3(tid).z):0} m off its hull"
                : "no hull behind that id";
            log.LogDebug("  munition {pid} after #{tid}: aim {d:0} m, seen {seen:0.0} s ago,"
                         + " {hull}, {agl:0} m AGL, {speed:0.0} m/s, {age:0} s in the air",
                         pid, tid, d, link.get(tid)?.stale ?? -1f, hull,
                         p.y - world.terrain.height_at(p.x, p.z),
                         e.fv("vel").get3(pid).len, e.fv("proj_age").get(pid, 0));
        }
        foreach (int pid in free)
        {
            var p = e.fv("pos").get3(pid);
            var a = e.fv("orbit_act").get3(pid);
            int best = -1;
            float best_d = float.MaxValue;
            foreach (var (tid, hull) in link.rows)
            {
                if (!hull.is_hull) continue;
                float d = MathUtil.dist2d(p.x, p.z, hull.pos.x, hull.pos.z);
                if (d >= best_d) continue;
                best_d = d;
                best = tid;
            }
            string why = best < 0
                ? "nothing on the table at all"
                : best_d > REACH
                    ? $"past REACH: #{best} at {best_d:0} m"
                    : link.get(best) is { } row && row.drones.Count >= PER_TARGET
                        ? $"#{best} already has {row.drones.Count}"
                    : link.get(best) is { } waiting && waiting.alloc_timer < ALLOC
                        ? $"#{best} takes its next round in {ALLOC - waiting.alloc_timer:0.00} s"
                        : $"assignable to #{best} ({best_d:0} m)";
            log.LogDebug("  munition {pid} at ({x:0},{z:0}) circling ({ax:0},{az:0})"
                         + " age {age:0} s: {why}", pid, p.x, p.z, a.x, a.z,
                         e.fv("proj_age").get(pid, 0), why);
        }
    }

    /// <summary>Drop the rounds this contact no longer has: dead, or pointed at something
    /// else since (a target of their own died and they went back to loitering).</summary>
    private static void _clean(World world, LinkTable link, int faction)
    {
        var e = world.ecs;
        foreach (var (tid, row) in link.rows)
        {
            if (row.drones.Count == 0) continue;
            row.drones.RemoveAll(pid => !e.is_alive(pid) || e.uv("faction")[pid] != faction
                                        || e.iv("target")[pid] != tid);
        }
    }
}
