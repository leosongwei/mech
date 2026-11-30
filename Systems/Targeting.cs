// Which loitering munition goes after which contact: the side's decision, made once a
// tick over the whole table.
//
// A round used to pick for itself - first hull in its aperture, nearest its stare point
// - and that is not a decision a flock can make.  Twenty rounds put over one town all
// see the same first hull, all take it, one machine absorbs the flight.  So the picking
// is here instead, and a round with no assignment only searches (`Systems/Recon.cs`).
//
// Two rules, and they are the whole system:
//
//   * **nearest first**, one contact at a time.  Every pair (round, contact) inside
//     `REACH` is a candidate; the list is sorted by distance and walked once, so the
//     closest round in the whole picture gets its hull first, and a round is never sent
//     past a nearer one to the same place.  Sorting the pairs (rather than walking the
//     contacts) is what makes the answer a property of the geometry and not of the order
//     the table happens to be in;
//   * **at most `PER_TARGET` rounds per contact.**  Enough to kill a hull that dodges -
//     two rounds converge from different bearings - and not enough to empty the sky on
//     one target's head.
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
    public const int PER_TARGET = 2;

    private static readonly ILogger log = MechLog.get("mech.munition");

    // reused buffers: the free rounds, this tick's pairs, and who has been taken
    private static readonly List<int> _free = new();
    private static readonly List<(float d, int pid, int tid)> _pairs = new();
    private static readonly HashSet<int> _taken = new();

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var rounds = world.projectiles();
        for (int f = 0; f < world.links.Length; f++)
        {
            var link = world.links[f];
            _clean(world, link, f);
            if (link.rows.Count == 0) continue;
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
                _assign(world, e, row, pid, tid);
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
