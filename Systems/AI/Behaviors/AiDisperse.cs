// The dispense slot: the one launcher of an AI mech's loitering rounds.
//
// A loitering munition is not fired at a hull it can see.  The round is put in the
// air *over a town* and searches from there (`Systems/Flights/Drone.cs`), so the
// arm that carries one is skipped by the ground fire control
// (`Systems/AI/Support/Engage.cs`) and this system is the only thing that pulls its
// tube.  Two sources, one door:
//
//   * **a task**: `RELEASE_LOITER_ALL` snapshots the rounds the arms hold when it is
//     accepted and asks for exactly that many launches at a fixed town.  The count
//     lives in `ai_task_progress`; the arms' own cooldown still paces them, so the
//     batch goes out at the rate the tubes allow and the task completes on the last
//     tube, not on the last explosion;
//   * **the auto case**: with no such task in hand, a crew puts a round over the
//     nearest enemy town inside `Defs.LOITER_TOWN_REACH` whenever a tube is ready.
//
// Both go through `Weapons.pull`, which is the one place ammunition is spent and the
// one place a crew's launch gap is applied.  A servicing hull (`WorkGate`) launches
// nothing: that is the bypass the rearm gate cannot reach on its own, because a pull
// is not a trigger.

namespace Mech.Server.Systems.AI;

public static class AiDisperse
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var wd = Defs.WEAPONS[Defs.WID_LOITER];
        foreach (var g in e.groups(MechColumns.OnMech))
        {
            var c = new MechColumns(g);
            foreach (var r in c)
            {
                if (WorkGate.busy(world, r.eid)) continue;
                if (!_has_loiter(world, r, out int arm)) continue;
                bool batch = false;
                var row = r.index;
                if (g.has("ai_task_kind"))
                {
                    var t = new AiTaskColumns(g);
                    if (t.kind[row] == TaskKind.RELEASE_LOITER_ALL
                        && t.phase[row] == TaskPhase.RELEASING
                        && t.progress[row] < (int)t.limit[row])
                    {
                        batch = true;
                        if (_pull(world, r, arm, wd, t.town[row])) t.progress[row] += 1;
                        continue;
                    }
                }
                if (batch) continue;
                var town = _nearest_enemy_town(world, r.faction, r.pos, Defs.LOITER_TOWN_REACH);
                if (town is null) continue;
                _pull(world, r, arm, wd, town.index);
            }
        }
    }

    /// <summary>Is there an arm that carries the loitering munition and still has the
    /// metal to launch it?</summary>
    private static bool _has_loiter(World world, CrewRow r, out int arm)
    {
        for (arm = 0; arm < 2; arm++)
        {
            if (r.weapon_at(arm) != Defs.WID_LOITER) continue;
            if (r.mag_at(arm) <= 0) continue;
            if (r.arm_hp_at(arm) <= 0f) continue;
            if (world.ecs.fv("cool").get(r.eid, arm) > 1e-4f) continue;
            return true;
        }
        return false;
    }

    /// <summary>One launch at the middle of a town, with the one event line the
    /// battle census reads.</summary>
    private static bool _pull(World world, CrewRow r, int arm, WeaponDef wd, int town_index)
    {
        if (town_index >= world.towns.Count) return false;
        var town = world.towns[town_index];
        var orbit = new Vec3(town.x, 0f, town.z);
        if (!Weapons.pull(world, r.eid, arm, Defs.WID_LOITER, wd, -1, orbit)) return false;
        world.emit("drone", ("x", town.x), ("y", 0f), ("z", town.z),
                   ("faction", r.faction), ("eid", r.eid));
        return true;
    }

    /// <summary>Does this hull still carry a loitering arm at all?  A task that has
    /// launched its whole snapshot and one whose arms are gone are different answers,
    /// and the second one ends the task as failed.</summary>
    public static bool has_arm(World world, int eid)
    {
        var e = world.ecs;
        for (int arm = 0; arm < 2; arm++)
        {
            if (e.uv("weapon").get(eid, arm) != Defs.WID_LOITER) continue;
            if (e.fv("arm_hp").get(eid, arm) <= 0f) continue;
            return true;
        }
        return false;
    }

    /// <summary>...and is there a round left in the one it does carry?</summary>
    public static bool has_round(World world, int eid)
    {
        var e = world.ecs;
        for (int arm = 0; arm < 2; arm++)
        {
            if (e.uv("weapon").get(eid, arm) != Defs.WID_LOITER) continue;
            if (e.iv("mag").get(eid, arm) + e.iv("ammo").get(eid, arm) <= 0) continue;
            return true;
        }
        return false;
    }

    /// <summary>The town this machine should deny, or null: the nearest one the other
    /// side holds within `reach`, in map order for the ties.  A crew behind its own
    /// lines does not spend a tube on a town the munition would reach with its battery
    /// half gone.</summary>
    private static Town? _nearest_enemy_town(World world, byte faction, Vec3 from, float reach)
    {
        Town? best = null;
        float best_d = reach;
        foreach (var t in world.towns)
        {
            if (t.owner < 0 || t.owner == faction) continue;
            float d = MathUtil.dist2d(from.x, from.z, t.x, t.z);
            if (d >= best_d) continue;
            best_d = d;
            best = t;
        }
        return best;
    }
}
