// When a mech crew decides it has had enough, and how it says so.
//
// Two conditions, either of which is enough, and both strict (a hull exactly on the
// threshold keeps working, which is what makes the number legible in a battle):
//
//   * **ammunition** - one arm carries `weapon != WID_NONE` and `mag + ammo` is
//     below `AI_SUPPLY_AMMO_PCT` of what the rack holds when full.  The magazine and
//     the drum are one figure: a hull that is reloading is not low, and the arms are
//     never added together - a machine with one empty arm has one arm it cannot
//     fight with.  `WID_NONE` is not an arm;
//   * **damage** - the hull, or either arm, is below `AI_SUPPLY_HP_PCT` of its own
//     pool.  An arm shot off is at zero and counts: that is exactly the arm the
//     supply is for.  Nothing is averaged and nothing is skipped because the arm
//     carries no weapon.
//
// A trigger latches (`ai_supply_requested`) and is never reconsidered: a hull that
// took another hit on the way home, or one whose ammunition was partly restored, is
// still going back.  The request clears when the service finishes.

namespace Mech.Server.Systems.AI;

public static class AiSupplyPolicy
{
    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(AiTaskColumns.OnMech))
        {
            var c = new AiTaskColumns(g);
            var crew = new CrewColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                if (c.supply_requested[i] != 0) continue;
                // already being served: the timer is the answer, not another request
                if (c.kind[i] == TaskKind.SUPPLY && c.phase[i] == TaskPhase.SERVICING) continue;
                if (!needs(world, crew, i)) continue;
                if (AiTaskQueue.enqueue_supply(t)) AiSupply.latched++;
            }
        }
    }

    /// <summary>R2/R3 in one expression: low on ammunition, or hurt anywhere.</summary>
    public static bool needs(World world, CrewColumns c, int i)
    {
        for (int arm = 0; arm < 2; arm++)
        {
            int wid = c.weapon[i * 2 + arm];
            if (wid == Defs.WID_NONE) continue;
            var wd = Defs.WEAPONS[wid];
            int full = wd.mag + wd.reserve;
            int have = c.mag[i * 2 + arm] + c.ammo[i * 2 + arm];
            if (have * 100 < full * Defs.AI_SUPPLY_AMMO_PCT) return true;
        }
        if (c.hp[i] * 100f < c.hpmax[i] * Defs.AI_SUPPLY_HP_PCT) return true;
        if (c.arm_hp is null) return false;
        for (int arm = 0; arm < 2; arm++)
        {
            float max = c.arm_hpmax![i * 2 + arm];
            if (max <= 0f) continue;
            if (c.arm_hp[i * 2 + arm] * 100f < max * Defs.AI_SUPPLY_HP_PCT) return true;
        }
        return false;
    }
}
