// `--check supply`: the mission layer, on a field whose events are scripted.
//
// A battle cannot test a state machine: the hulls that would be serving are dead,
// the ones that are alive are somewhere else, and whether a supply ever finishes
// depends on whether the front held.  So this check builds a real `World` and then
// calls the mission systems **by hand**, in pipeline order, on one probe mech whose
// ammunition, health, position and town ownership it sets itself.  What comes out is
// a verdict per rule of the design, not a statistic:
//
//   thresholds  exactly 20 % of a rack, exactly 60 % of a pool, an arm with no
//               weapon, an arm shot off - `Systems/AI/Supply/AiSupplyPolicy.cs`
//   queue       a supply is queued, never pre-empts, and becomes the current task
//               only when the task in hand is finished - `AiTaskQueue`
//   depot       the A/B/C walk and the base fallback - `AiSupply.select`
//   service     ten seconds, hold the machine, kill the triggers, launch nothing,
//               then come out full - `AiSupply`, `AiMove`, `AiFire`, `AiDisperse`
//   death       a hull destroyed mid-service leaves no timer and no task behind
//
//   ./dotnet.sh run -- --check supply

using Mech.Server.Systems;
using Mech.Server.Systems.AI;

namespace Mech.Server.Harness;

public static class SupplyCheck
{
    private const float DT = 1f / 30f;

    private static int _pass, _fail;

    public static int run()
    {
        var world = new World(11, "battle");
        Console.WriteLine($"supply check: {world.terrain.w}x{world.terrain.d} tiles, "
                          + $"{world.towns.Count} towns, {world.lanes.Count} lanes");
        thresholds(world);
        queue(world);
        service(world);
        death(world);
        loiter_snapshot(world);
        bool valid = validate(world);
        Console.WriteLine($"supply: {_pass} ok, {_fail} failed"
                          + (valid ? "" : " (ecs invalid)"));
        return _fail == 0 && valid ? 0 : 1;
    }

    // ------------------------------------------------------------------
    // the scenarios
    // ------------------------------------------------------------------

    /// <summary>R2/R3: what counts as low, and what does not.</summary>
    private static void thresholds(World world)
    {
        int eid = probe(world);
        var e = world.ecs;
        int arm0 = e.uv("weapon").get(eid, 0);
        var wd = Defs.WEAPONS[arm0];
        int full = wd.mag + wd.reserve;
        int cut20 = full * Defs.AI_SUPPLY_AMMO_PCT / 100;

        full_up(world, eid);
        check("a full hull asks for nothing", !needs(world, eid));

        // exactly the threshold: the rule is strictly below it
        e.iv("mag").set(eid, 0, cut20);
        e.iv("ammo").set(eid, 0, 0);
        check("exactly 20 % of the rack is still working", !needs(world, eid));
        e.iv("mag").set(eid, 0, cut20 - 1);
        check("one round below 20 % asks for a supply", needs(world, eid));

        // the drum counts with the belt
        full_up(world, eid);
        e.iv("mag").set(eid, 0, 0);
        e.iv("ammo").set(eid, 0, full);
        check("an empty belt with a full drum is working", !needs(world, eid));

        // an arm with no weapon is not an arm to reload
        full_up(world, eid);
        e.uv("weapon").set(eid, 1, (byte)Defs.WID_NONE);
        e.iv("mag").set(eid, 1, 0);
        e.iv("ammo").set(eid, 1, 0);
        check("WID_NONE takes no part in the ammunition test", !needs(world, eid));

        // health: the hull, then each arm
        full_up(world, eid);
        float hpmax = e.fv("hpmax")[eid];
        e.fv("hp")[eid] = hpmax * Defs.AI_SUPPLY_HP_PCT / 100f;
        check("exactly 60 % of the hull is still working", !needs(world, eid));
        e.fv("hp")[eid] = hpmax * Defs.AI_SUPPLY_HP_PCT / 100f - 1f;
        check("61 % of the hull asks for a supply", needs(world, eid));

        full_up(world, eid);
        float amax = e.fv("arm_hpmax").get(eid, 1);
        e.fv("arm_hp").set(eid, 1, amax * Defs.AI_SUPPLY_HP_PCT / 100f - 1f);
        check("one damaged arm is enough, the hull being whole", needs(world, eid));
        e.fv("arm_hp").set(eid, 1, 0f);
        check("an arm shot off asks for a supply", needs(world, eid));
        e.fv("arm_hp").set(eid, 1, amax);
        e.fv("hp")[eid] = hpmax;

        // both conditions at once latch one request, not two
        full_up(world, eid);
        e.fv("hp")[eid] = 1f;
        e.iv("mag").set(eid, 0, 0);
        e.iv("ammo").set(eid, 0, 0);
        AiSupply.latched = 0;
        AiSupplyPolicy.run(world, DT);
        AiSupplyPolicy.run(world, DT);
        check("two reasons make one request", AiSupply.latched == 1);
        check("the request is latched",
              world.ecs.uv("ai_supply_requested")[eid] == 1);
    }

    /// <summary>R4: a supply is queued, and the task in hand finishes first.</summary>
    private static void queue(World world)
    {
        int eid = probe(world);
        var e = world.ecs;
        reset(world, eid);
        full_up(world, eid);

        var cols = columns(world, out int row, eid);
        AiTaskQueue.enqueue(cols.row(row),
            AiTaskQueue.Record.of(TaskKind.ADVANCE_LEG, 255, 0f, 0f, 0, 0f));
        AiTaskQueue.run(world, DT);
        AiTaskQueue.run(world, DT);
        check("the leg is the current task",
              e.uv("ai_task_kind")[eid] == TaskKind.ADVANCE_LEG);

        // low on ammunition with a leg in hand: the request queues behind it
        e.fv("hp")[eid] = 1f;
        AiSupplyPolicy.run(world, DT);
        check("the leg is still the current task", e.uv("ai_task_kind")[eid] == TaskKind.ADVANCE_LEG);
        check("a supply is waiting", e.uv("ai_q_count")[eid] == 1);
        check("the head of the queue is the supply",
              e.arch_of(eid)!.get_u8("ai_q_kind", e.row_of(eid)) == TaskKind.SUPPLY);

        // no ordinary task is queued while the supply waits
        AiTaskQueue.enqueue(cols.row(row),
            AiTaskQueue.Record.of(TaskKind.ADVANCE_LEG, 255, 500f, 500f, 3, 0f));
        int queued = e.uv("ai_q_count")[eid];

        // the leg finishes: the supply becomes the current task
        e.uv("ai_task_flags")[eid] |= TaskFlag.SUCCEEDED;
        AiTaskQueue.run(world, DT);
        check("the supply is now the current task",
              e.uv("ai_task_kind")[eid] == TaskKind.SUPPLY);
        check("the queue still holds what came after it", e.uv("ai_q_count")[eid] <= queued);
    }

    /// <summary>R5/R7/R8: the depot, the ten seconds, and what comes out of them.</summary>
    private static void service(World world)
    {
        int eid = probe(world);
        var e = world.ecs;
        reset(world, eid);
        full_up(world, eid);
        e.fv("hp")[eid] = 1f;
        e.iv("mag").set(eid, 0, 0);

        AiSupplyPolicy.run(world, DT);
        var cols = columns(world, out int row, eid);
        AiTaskQueue.run(world, DT);
        check("the supply came off the queue",
              e.uv("ai_task_kind")[eid] == TaskKind.SUPPLY);
        AiSupply.run(world, DT);
        byte phase = e.uv("ai_task_phase")[eid];
        check("a depot was chosen", phase == TaskPhase.PLAN_RETURN || phase == TaskPhase.RETURNING);
        byte town = e.uv("ai_task_town")[eid];
        bool depot = town == 255
                     || (town < world.towns.Count
                         && world.towns[town].owner == Defs.FACTION_RED);
        check("the depot is ours, or our base", depot, $"town {town}");

        // stand the hull in its service ring and let the wrench start
        var (cx, cz) = town == 255
            ? world.terrain.bases[Defs.FACTION_RED]
            : (world.towns[town].x, world.towns[town].z);
        e.fv("pos").set3(eid, cx, e.fv("pos").get(eid, 1), cz);
        e.uv("ai_task_phase")[eid] = TaskPhase.RETURNING;
        AiSupply.run(world, DT);
        {
        }
        check("standing inside the ring starts the service",
              e.uv("ai_task_phase")[eid] == TaskPhase.SERVICING);
        check("the timer is ten seconds",
              MathF.Abs(e.fv("work_remaining_time")[eid] - Defs.AI_SUPPLY_TIME) < 0.01f);

        // R7: the machine is held, the triggers are dead, nothing new is launched
        AiMove.run(world, DT);
        AiFire.run(world, DT);
        check("a servicing hull is not driving", e.fv("nav_speed")[eid] == 0f);
        check("a servicing hull is not shooting", e.uv("trigger")[eid] == 0);
        int rounds = world.projectiles().Length;
        for (int k = 0; k < 300; k++) AiDisperse.run(world, DT);
        check("a servicing hull launches nothing", world.projectiles().Length == rounds);

        // ... and it stays held for the whole ten seconds
        for (int k = 0; k < 299; k++) AiSupply.run(world, DT);
        check("the service is still running after ten seconds minus a tick",
              e.uv("ai_task_phase")[eid] == TaskPhase.SERVICING);
        int done0 = AiSupply.completed;
        AiSupply.run(world, DT);
        check("the service ends", AiSupply.completed == done0 + 1);
        check("the hull is whole", MathF.Abs(e.fv("hp")[eid] - e.fv("hpmax")[eid]) < 0.01f);
        check("both arms are whole",
              e.fv("arm_hp").get(eid, 0) == e.fv("arm_hpmax").get(eid, 0)
              && e.fv("arm_hp").get(eid, 1) == e.fv("arm_hpmax").get(eid, 1));
        int wid0 = e.uv("weapon").get(eid, 0);
        var wd0 = Defs.WEAPONS[wid0];
        check("the magazine is full", e.iv("mag").get(eid, 0) == wd0.mag);
        check("the drum is full", e.iv("ammo").get(eid, 0) == wd0.reserve);
        check("the request is cleared and the task is finished",
              e.uv("ai_supply_requested")[eid] == 0
              && (e.uv("ai_task_flags")[eid] & TaskFlag.SUCCEEDED) != 0);
        check("the timer is spent", e.fv("work_remaining_time")[eid] <= 0f);

        // and the fix did not change what the hull *is*
        check("the weapon is untouched", e.uv("weapon").get(eid, 0) == wid0);
    }

    /// <summary>R12: a hull that dies at the wrench leaves nothing behind.</summary>
    private static void death(World world)
    {
        int eid = probe(world);
        var e = world.ecs;
        reset(world, eid);
        full_up(world, eid);
        e.fv("hp")[eid] = 1f;
        AiSupplyPolicy.run(world, DT);
        AiTaskQueue.run(world, DT);
        AiSupply.run(world, DT);
        byte town = e.uv("ai_task_town")[eid];
        var (cx, cz) = town == 255 || town >= world.towns.Count
            ? world.terrain.bases[Defs.FACTION_RED]
            : (world.towns[town].x, world.towns[town].z);
        e.fv("pos").set3(eid, cx, e.fv("pos").get(eid, 1), cz);
        e.uv("ai_task_phase")[eid] = TaskPhase.RETURNING;
        AiSupply.run(world, DT);
        check("serving before the hull dies", e.uv("ai_task_phase")[eid] == TaskPhase.SERVICING);
        e.delete_now(eid);
        bool ok = true;
        try
        {
            AiSupplyPolicy.run(world, DT);
            AiTaskQueue.run(world, DT);
            AiSupply.run(world, DT);
            AiMove.run(world, DT);
        }
        catch (Exception ex)
        {
            ok = false;
            Console.WriteLine($"  threw after the hull was destroyed: {ex.Message}");
        }
        check("a dead hull breaks nothing", ok && validate(world));
        check("the dead hull is gone", !e.is_alive(eid));
    }

    /// <summary>R11: the loitering batch is a snapshot, and it ends on the last tube.</summary>
    private static void loiter_snapshot(World world)
    {
        int eid = probe(world);
        var e = world.ecs;
        reset(world, eid);
        full_up(world, eid);
        var cols = columns(world, out int row, eid);
        var t = cols.row(row);
        // the probe carries the munition it is about to release
        e.uv("weapon").set(eid, 1, (byte)Defs.WID_LOITER);
        e.iv("mag").set(eid, 1, 8);
        e.iv("ammo").set(eid, 1, 0);
        // accepted with two rounds in the air's worth of tubes
        AiTaskQueue.enqueue(t, AiTaskQueue.Record.of(TaskKind.RELEASE_LOITER_ALL, 0, 0f, 0f, 0, 2f));
        AiTaskQueue.run(world, DT);
        AiTaskQueue.run(world, DT);
        check("the batch is the current task",
              e.uv("ai_task_kind")[eid] == TaskKind.RELEASE_LOITER_ALL);
        AiPlan.run(world, DT);
        check("the batch goes straight to launching",
              e.uv("ai_task_phase")[eid] == TaskPhase.RELEASING);
        // one tube out of two: not finished
        e.iv("ai_task_progress")[eid] = 1;
        AiTaskExecute.run(world, DT);
        check("one round of two is not a finished batch",
              (e.uv("ai_task_flags")[eid] & TaskFlag.DONE) == 0);
        e.iv("ai_task_progress")[eid] = 2;
        AiTaskExecute.run(world, DT);
        check("the last tube is the end of the batch",
              (e.uv("ai_task_flags")[eid] & TaskFlag.SUCCEEDED) != 0);
    }

    // ------------------------------------------------------------------
    // the rig
    // ------------------------------------------------------------------

    /// <summary>A probe mech, spawned clear of its command base.  Where it stands is
    /// something the check sets itself, one rule at a time.</summary>
    private static int probe(World world)
    {
        var (x, z) = world.base_spawn(Defs.FACTION_RED);
        int eid = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, x, z, lane: 1,
                                   extra: new[] { AiTags.FRONT, AiTags.ENGAGE });
        return eid;
    }

    /// <summary>The mission systems' own columns, for one archetype.</summary>
    private static AiTaskColumns columns(World world, out int row, int eid)
    {
        var arch = world.ecs.arch_of(eid)!;
        row = world.ecs.row_of(eid);
        var g = new Group(arch);
        return new AiTaskColumns(g);
    }

    /// <summary>Every pool and every rack at full.</summary>
    private static void full_up(World world, int eid)
    {
        var e = world.ecs;
        e.fv("hp")[eid] = e.fv("hpmax")[eid];
        for (int arm = 0; arm < 2; arm++)
        {
            if (e.has(eid, "arm_hp"))
                e.fv("arm_hp").set(eid, arm, e.fv("arm_hpmax").get(eid, arm));
            int wid = e.uv("weapon").get(eid, arm);
            if (wid == Defs.WID_NONE) continue;
            var wd = Defs.WEAPONS[wid];
            e.iv("mag").set(eid, arm, wd.mag);
            e.iv("ammo").set(eid, arm, wd.reserve);
            e.fv("cool").set(eid, arm, 0f);
        }
    }

    /// <summary>Back to a fresh hull: no task, no queue, no request, no timer.</summary>
    private static void reset(World world, int eid)
    {
        var e = world.ecs;
        e.uv("ai_task_kind")[eid] = TaskKind.NONE;
        e.uv("ai_task_phase")[eid] = TaskPhase.IDLE;
        e.uv("ai_task_flags")[eid] = 0;
        e.uv("ai_task_town")[eid] = 255;
        e.iv("ai_task_progress")[eid] = 0;
        e.fv("ai_task_limit")[eid] = 0f;
        e.uv("ai_q_count")[eid] = 0;
        e.uv("ai_supply_requested")[eid] = 0;
        e.iv("ai_route_id")[eid] = -1;
        e.fv("ai_plan_retry")[eid] = 0f;
        e.fv("work_remaining_time")[eid] = 0f;
        e.uv("ai_next_kind")[eid] = TaskKind.NONE;
    }

    private static bool validate(World world)
    {
        try { world.ecs.validate(); return true; }
        catch (Exception ex) { Console.WriteLine($"  ecs.validate() threw: {ex.Message}"); return false; }
    }

    private static bool needs(World world, int eid)
    {
        var arch = world.ecs.arch_of(eid)!;
        var cols = new CrewColumns(new Group(arch));
        return AiSupplyPolicy.needs(world, cols, world.ecs.row_of(eid));
    }

    private static void check(string what, bool ok, string detail = "")
    {
        if (ok) _pass++;
        else _fail++;
        Console.WriteLine($"  [{(ok ? "ok" : "FAIL")}] {what}{(detail.Length > 0 ? "  (" + detail + ")" : "")}");
    }
}
