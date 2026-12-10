// Headless harnesses: build a world, step it, print what happened.
//
// The Python backend has `tools/replay.py`, `tools/raid_trace.py`,
// `tools/intercept_check.py` and friends for this; in C# they are one console
// path on the same binary, because the whole simulation is in-process anyway:
//
//   ./dotnet.sh run -- --check battle --minutes 5 --players 4
//   ./dotnet.sh run -- --check range  --minutes 2
//
// The point is not a golden number - the RNG streams differ from Python's, and
// the porting rules allow that - but that a full battle runs without an
// exception, that the ECS bookkeeping survives (`ecs.validate` at the end), that
// the census matures the way AGENTS.md says it does (the field fills over the
// first minutes), and that the rates are sane.  Every ten seconds of simulated
// time it prints one line, so a hang or a blow-up (units without hp, a runaway
// spawn count, money going to infinity) is visible without a profiler.

using Mech.Server;
using Mech.Server.Systems;

namespace Mech.Server.Harness;

public static class Check
{
    /// <summary>The same scripted pilots `tools/profile_battle.py` flies, so the
    /// two backends are timed on the identical scenario: a slowly panning view,
    /// a walking hull, two firing windows and four smoke pulls.</summary>
    internal static void drive(World world, Player pl, int tick)
    {
        if (pl.mech < 0) return;
        pl.in_yaw = 0.4f + 0.02f * tick + (pl.faction == 1 ? 1.3f : 0f);
        pl.in_pitch = -0.06f;
        pl.in_move = (tick / 60) % 2 == 0 ? (1f, 0f) : (0f, 1f);
        pl.zoom = 4f;
        pl.zero_range = 800f;
        pl.fire = (tick >= 20 && tick < 400, tick >= 90 && tick < 260);
        if (tick is 30 or 200 or 420 or 700) pl.smoke_q = true;
    }

    /// <summary>Point a crew's aperture, its turret and its gun down +x.
    ///
    /// Every scenario in `Harness/` puts its target due east of its shooter, and a
    /// crew finds only what it is looking at (`Systems/AI/Watch.cs`, `Watch.CONE`):
    /// a setup that does not do the looking measures acquisition over twelve seconds
    /// instead of the fire control it is here for.  The angles are set together
    /// because they are four different questions - where the machine faces, where
    /// its turret points, where its gun is laid, where its eyes are.
    /// </summary>
    internal static void aim_east(World world, int eid)
    {
        var e = world.ecs;
        e.fv("yaw")[eid] = 0f;
        e.fv("leg_yaw")[eid] = 0f;
        e.fv("turret_yaw")[eid] = 0f;
        e.fv("sight_yaw")[eid] = 0f;
        e.fv("sight_pitch")[eid] = 0f;
        if (!e.has(eid, "gaze")) return;          // a pilot's hull has no aperture
        e.fv("gaze").set(eid, 0, 0f);
        e.fv("gaze_cmd").set(eid, 0, 0f);
    }

    /// <summary>Run a scripted battle as fast as the CPU allows.</summary>
    public static int battle(int minutes, int players, int seed = 11, bool perf = false)
    {
        var t0 = DateTime.UtcNow;
        var world = new World(seed, "battle");
        Console.WriteLine($"world built in {(DateTime.UtcNow - t0).TotalMilliseconds:0} ms: "
                          + $"{world.terrain.w}x{world.terrain.d} tiles, {world.towns.Count} towns, "
                          + $"{world.lanes.Count} lanes");
        var pilots = new List<Player>();
        for (int k = 0; k < players; k++) pilots.Add(world.add_player($"BOT{k}"));
        Console.WriteLine($"pipeline: {string.Join(", ", system_names(world))}");

        const float dt = 1f / 30f;
        int ticks = (int)(minutes * 60f / dt);
        var counts = new Dictionary<string, int>();
        var _view = new Netcode.SnapshotView();
        float next_report = 0f;
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int next_minute = 60;
        double last_ms = 0.0;
        int last_tick = 0;
        // the loop also pays for the wire: one snapshot every 2 ticks, one meta
        // per pilot every 3 (`SNAP_EVERY`/`META_EVERY`), timed apart from the tick
        double wireMs = 0.0;
        var wsw = new System.Diagnostics.Stopwatch();
        for (int t = 0; t < ticks; t++)
        {
            foreach (var pl in pilots) drive(world, pl, t);
            try
            {
                world.update(dt);
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"tick {world.tick} threw: {ex}");
                return 1;
            }
            if (world.tick % 2 == 0)
            {
                wsw.Restart();
                // the wire is per pilot now: one view, rebuilt every frame
                _view.at(world, pilots[0]);
                var contacts = world.tick % Netcode.CONTACT_EVERY == 0
                    ? Netcode.contacts_bytes(world) : null;
                Netcode.snapshot_bytes(world, _view, contacts);
                wsw.Stop();
                wireMs += wsw.Elapsed.TotalMilliseconds;
            }
            if (perf && world.tick % 3 == 0)
            {
                wsw.Restart();
                foreach (var pl in pilots) Netcode.meta_payload(world, pl);
                wsw.Stop();
                wireMs += wsw.Elapsed.TotalMilliseconds;
            }
            if (!perf) tally(world, counts);
            if (perf && (int)world.time >= next_minute)
            {
                next_minute += 60;
                double ms = sw.Elapsed.TotalMilliseconds - last_ms;
                int dticks = world.tick - last_tick;
                Console.WriteLine($"    min {next_minute / 60,2}:  {(ms / Math.Max(dticks, 1)),7:0.00} ms/tick  "
                                  + $"entities {world.all_units().Length,5} combat {world.combat_units().Length,4} "
                                  + $"proj {world.projectiles().Length,4}");
                last_ms = sw.Elapsed.TotalMilliseconds;
                last_tick = world.tick;
            }
            if (world.time >= next_report && !perf)
            {
                next_report += 30f;
                report(world);
            }
        }
        sw.Stop();
        double rate = ticks / sw.Elapsed.TotalSeconds;
        Console.WriteLine($"-- {minutes} min simulated in {sw.Elapsed.TotalSeconds:0.0} s "
                          + $"({rate:0} ticks/s, {1000.0 / rate:0.00} ms/tick incl. wire, "
                          + $"{wireMs / ticks:0.000} ms/tick of it the wire)");
        if (!perf) Console.WriteLine("events: " + tallyline(counts));
        world.ecs.validate();
        Console.WriteLine("ecs.validate() ok");
        census(world);
        return 0;
    }

    /// <summary>Very small probe: what a handful of AI hulls are actually doing.</summary>
    public static int diag(int minutes, int seed = 11)
    {
        var world = new World(seed, "battle");
        world.add_player("BOT0");
        const float dt = 1f / 30f;
        int ticks = (int)(minutes * 60f / dt);
        var e = world.ecs;
        for (int t = 0; t < ticks; t++)
        {
            world.update(dt);
            if (t % 300 != 299) continue;
            Console.WriteLine($"-- tick {world.tick} t={world.time:0}s");
            int shown = 0;
            foreach (var eid in world.combat_units())
            {
                if (shown++ >= 6) break;
                var a = e.arch_of(eid);
                if (a is null) continue;
                int row = e.row_of(eid);
                Console.WriteLine($"  eid={eid} et={a.get_u8("etype", row)} fac={a.get_u8("faction", row)} "
                                  + $"hp={a.get_f("hp", row):0} target={a.get_i("target", row)} "
                                  + $"trig={a.get_u8("trigger", row)} mag={a.i("mag")[row*2]}/{a.i("mag")[row*2+1]} "
                                  + $"yaw={a.get_f("yaw", row):0.00} syaw={a.get_f("sight_yaw", row):0.00} "
                                  + $"pitch={a.get_f("pitch", row):0.00} pos=({a.get_f("pos", row, 0):0},{a.get_f("pos", row, 2):0}) "
                                  + $"state={a.get_u8("ai_state", row)} mem={a.get_f("ai_tgt", row, 6):0.0} "
                                  + $"pull={MathF.Sqrt(a.get_f("ai_tacc", row, 0) * a.get_f("ai_tacc", row, 0) + a.get_f("ai_tacc", row, 1) * a.get_f("ai_tacc", row, 1)):0.0}");
            }
        }
        return 0;
    }

    /// <summary>Run the weapon range: a pilot mech, a missile at the defence post.</summary>
    public static int range(int minutes, int seed = 7)
    {
        var world = new World(seed, "range");
        Console.WriteLine($"range map: {world.terrain.w}x{world.terrain.d} tiles, "
                          + $"{world.terrain.bases.Count} bases, mode {world.mode}");
        var pl = world.add_player("PROBE");
        pl.money = 99999f;
        Console.WriteLine($"pilot mech {pl.mech}, pipeline: {string.Join(", ", system_names(world))}");

        const float dt = 1f / 30f;
        int ticks = (int)(minutes * 60f / dt);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        int fired = 0;
        for (int t = 0; t < ticks; t++)
        {
            // one top-attack every 6 s, aimed at the defence post, to exercise
            // the seeker, the flight model, the fuse and the intercept
            if (t % 180 == 60 && pl.mech >= 0 && world.ecs.alive[pl.mech])
            {
                pl.fire = (false, true);
            }
            else
            {
                pl.fire = (false, false);
            }
            world.update(dt);
            fired += count_fx(world, "shot");
        }
        sw.Stop();
        Console.WriteLine($"-- {minutes} min simulated in {sw.Elapsed.TotalSeconds:0.0} s "
                          + $"({ticks / sw.Elapsed.TotalSeconds:0} ticks/s)");
        Console.WriteLine($"shots launched: {fired}, mine alive: {pl.mech}");
        world.ecs.validate();
        Console.WriteLine("ecs.validate() ok");
        census(world);
        return 0;
    }

    // fx events are the only record of what the battle *did* (the server clears
    // them every tick after broadcasting, so a headless run must do the same)
    private static void tally(World world, Dictionary<string, int> counts)
    {
        foreach (var ev in world.events)
        {
            if (!ev.TryGetValue("k", out var k) || k is not string kind) continue;
            counts[kind] = counts.TryGetValue(kind, out int c) ? c + 1 : 1;
            // a unit's death burst is the only `boom` that names a side
            if (kind == "boom" && ev.ContainsKey("faction"))
                counts["death"] = counts.TryGetValue("death", out int d) ? d + 1 : 1;
        }
        world.events.Clear();
    }

    private static string tallyline(Dictionary<string, int> counts) =>
        string.Join(" ", counts.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));

    private static int count_fx(World world, string kind)
    {
        int n = 0;
        foreach (var ev in world.events)
            if (ev.TryGetValue("k", out var k) && (string?)k == kind) n++;
        world.events.Clear();
        return n;
    }

    private static IEnumerable<string> system_names(World world)
    {
        var names = new List<string>();
        foreach (var s in world.systems) names.Add(s.Method.DeclaringType?.Name ?? "?");
        return names;
    }

    private static void report(World world)
    {
        int units = world.ecs.count("unit");
        int proj = world.projectiles().Length;
        int owned = 0, contested = 0;
        foreach (var t in world.towns)
        {
            if (t.owner >= 0) owned++;
            if (t.contested) contested++;
        }
        string money = string.Join(" ", world.players.Values.Select(p => $"{p.name}:${p.money:0}/{p.kills}k"));
        Console.WriteLine($"t={world.time:0}s tick={world.tick} wave={world.wave} "
                          + $"units={units} proj={proj} raiders={world.raiders().Length} "
                          + $"towns={owned}/{world.towns.Count} contested={contested} "
                          + $"winner={world.winner} | {money}");
        Console.WriteLine("  tasks: " + tasks(world));
        int held = 0, armed = 0, seeing = 0;
        var ee = world.ecs;
        foreach (var eid in world.units())
        {
            if (!ee.has(eid, "target")) continue;
            if (ee.iv("target")[eid] >= 0) held++;
            if (ee.uv("trigger")[eid] != 0) armed++;
            if (ee.has(eid, "ai_tgt") && ee.fv("ai_tgt").get(eid, 6) <= 0f
                && ee.fv("ai_tgt").get(eid, 7) > 0.5f) seeing++;
        }
        int weaving = 0;
        foreach (var eid in world.units())
            if (ee.has(eid, "ai_man_on") && ee.uv("ai_man_on")[eid] != 0) weaving++;
        Console.WriteLine($"  eyes: target={held} firing={armed} seeing={seeing} weaving={weaving}");
        Console.WriteLine("  link: " + link(world));
    }

    /// <summary>What the side's own table has put on each contact, and what the rounds
    /// it has in the air are doing with it.
    ///
    /// The question this answers is "how is the munition fleet spent": the assignment
    /// caps a contact at `Targeting.PER_TARGET` rounds and gives the rest nothing to do,
    /// so a side with fifty rounds in the air and two contacts it has seen has
    /// forty-six of them searching.  One bucket per count: `0` is a contact nobody was
    /// sent after, the cap is a contact that has all it may have.  The middle buckets are
    /// where the cadence lives - a contact takes one round per `Targeting.ALLOC`, so it
    /// climbs the buckets a second at a time until it reaches the cap, or until the free
    /// rounds within reach run out.
    ///
    /// Missiles are not counted as contacts: what a side sends munitions after is a
    /// hull, and `LinkRow.is_hull` is what the assignment itself reads.</summary>
    private static string link(World world)
    {
        var parts = new List<string>();
        foreach (var (faction, name) in new[] { (Defs.FACTION_RED, "R"), (Defs.FACTION_BLUE, "B") })
        {
            var buckets = new int[Targeting.PER_TARGET + 1];
            foreach (var row in Datalink.table(world, faction).rows.Values)
            {
                if (!row.is_hull) continue;
                buckets[Math.Min(row.drones.Count, Targeting.PER_TARGET)]++;
            }
            parts.Add($"{name} 0..{Targeting.PER_TARGET}={string.Join('/', buckets)}");
        }
        int flying = 0, searching = 0;
        var e = world.ecs;
        foreach (var eid in world.projectiles())
        {
            if (e.uv("proj_kind")[eid] != Defs.PROJ_DRONE) continue;
            flying++;
            if (e.iv("target")[eid] < 0) searching++;
        }
        parts.Add($"drones {flying} up, {flying - searching} on a hull, {searching} searching");
        return string.Join(", ", parts);
    }

    /// <summary>What the mechs' missions are doing this tick, by kind and phase.
    ///
    /// One line, and the only reading that says whether the mission layer is running
    /// the battle or standing still: a hull in `PLAN` for a long time is a planner
    /// that cannot find a route, one in `SUPPLY` is a hull that is not fighting, and
    /// a great many in `ADVANCE_LEG` is a lane doing its job.
    /// </summary>
    private static string tasks(World world)
    {
        var counts = new SortedDictionary<string, int>();
        int hulls = 0, done = 0;
        foreach (var eid in world.units())
        {
            var e = world.ecs;
            if (!e.has(eid, "ai_task_kind")) continue;
            hulls++;
            int row = e.row_of(eid);
            var arch = e.arch_of(eid)!;
            byte kind = arch.get_u8("ai_task_kind", row);
            byte phase = arch.get_u8("ai_task_phase", row);
            byte flags = arch.get_u8("ai_task_flags", row);
            byte q = arch.get_u8("ai_q_count", row);
            if ((flags & Mech.Server.Systems.AI.TaskFlag.DONE) != 0) done++;
            string k = kind switch
            {
                Mech.Server.Systems.AI.TaskKind.NONE => "none",
                Mech.Server.Systems.AI.TaskKind.ADVANCE_LEG => "leg",
                Mech.Server.Systems.AI.TaskKind.CAPTURE_TOWN => "capture",
                Mech.Server.Systems.AI.TaskKind.RELEASE_LOITER_ALL => "loiter",
                Mech.Server.Systems.AI.TaskKind.SUPPLY => "supply",
                _ => "?",
            };
            string p = phase switch
            {
                Mech.Server.Systems.AI.TaskPhase.IDLE => "idle",
                Mech.Server.Systems.AI.TaskPhase.PLAN => "plan",
                Mech.Server.Systems.AI.TaskPhase.MOVE => "move",
                Mech.Server.Systems.AI.TaskPhase.CAPTURING => "ring",
                Mech.Server.Systems.AI.TaskPhase.HOLDING => "hold",
                Mech.Server.Systems.AI.TaskPhase.RELEASING => "launch",
                Mech.Server.Systems.AI.TaskPhase.SELECT => "select",
                Mech.Server.Systems.AI.TaskPhase.PLAN_RETURN => "return-plan",
                Mech.Server.Systems.AI.TaskPhase.RETURNING => "return",
                Mech.Server.Systems.AI.TaskPhase.SERVICING => "service",
                _ => "?",
            };
            string key = $"{k}/{p}" + (q > 0 ? $"+{q}" : "");
            counts[key] = counts.TryGetValue(key, out int c0) ? c0 + 1 : 1;
        }
        var supply = new List<string>();
        foreach (var eid in world.units())
        {
            var e = world.ecs;
            if (!e.has(eid, "ai_task_kind")) continue;
            int row = e.row_of(eid);
            var arch = e.arch_of(eid)!;
            if (arch.get_u8("ai_task_kind", row) != Mech.Server.Systems.AI.TaskKind.SUPPLY) continue;
            var p = e.fv("pos").get3(eid);
            float tx = arch.get_f("ai_task_x", row), tz = arch.get_f("ai_task_z", row);
            byte tw = arch.get_u8("ai_task_town", row);
            var (cx, cz) = tw == 255 || tw >= world.towns.Count
                ? world.terrain.bases[arch.get_u8("faction", row)]
                : (world.towns[tw].x, world.towns[tw].z);
            supply.Add($"{Mech.Server.Systems.AI.TaskPhaseName.of(arch.get_u8("ai_task_phase", row))}"
                       + $"@d{MathUtil.dist2d(p.x, p.z, tx, tz):0} town{tw}"
                       + $"/c{MathUtil.dist2d(p.x, p.z, cx, cz):0}"
                       + $"/r{arch.get_i("ai_route_id", row)}"
                       + $"/s{arch.get_f("nav_speed", row):0}");
        }
        return $"[{hulls} mechs, {done} finished] "
               + string.Join(" ", counts.Select(kv => $"{kv.Key}={kv.Value}"))
               + (supply.Count > 0 ? " | supply: " + string.Join(" ", supply) : "");
    }

    private static void census(World world)
    {
        var byType = new SortedDictionary<int, int>();
        foreach (var eid in world.all_units())
        {
            int et = world.ecs.uv("etype")[eid];
            byType[et] = byType.TryGetValue(et, out int c) ? c + 1 : 1;
        }
        Console.WriteLine($"supply funnel: latched={Mech.Server.Systems.AI.AiSupply.latched} "
                          + $"serving={Mech.Server.Systems.AI.AiSupply.served} "
                          + $"completed={Mech.Server.Systems.AI.AiSupply.completed}");
        Console.WriteLine("census (etype: n): " + string.Join(", ", byType.Select(kv => $"{kv.Key}:{kv.Value}")));
        // `_high` is the id the store has minted up to (ids are never reused inside a
        // round), so this is "how many entities has this round created", not "how many
        // are on the field" - the census above is the latter
        Console.WriteLine($"ids minted={world.ecs._high - 0} alive archetypes={world.ecs.archetypes.Count}");
    }

    /// <summary>A pilot with its machine, materialized on the spot: `add_player`
    /// spawns the hull, and a scene that goes on to write its columns needs the row
    /// to exist (`Unit`).</summary>
    internal static Player Pilot(World world, string name)
    {
        var pl = world.add_player(name);
        world.ecs.commit();
        return pl;
    }

    /// <summary>A hull for a scene, materialized on the spot.
    ///
    /// A scene is built outside the tick loop, so there is no tick end to queue a
    /// spawn to: `World.spawn_unit` reserves an id and the commit right here makes
    /// the entity real, which is what the scene code that follows expects.</summary>
    internal static int Unit(World world, int etype, int faction, float x, float z,
                             int owner = -1, int[]? weapons = null, float hp_scale = 1f,
                             int lane = -1, string[]? extra = null, bool crew = true,
                             float? yaw = null, Action<int>? init = null)
    {
        int eid = world.spawn_unit(etype, faction, x, z, owner, weapons, hp_scale, lane,
                                   extra, crew, yaw, init);
        world.ecs.commit();
        return eid;
    }

    /// <summary>A round for a scene, materialized on the spot (`Unit`).</summary>
    internal static int Round(World world, int src, int faction, int wid, int kind, Vec3 pos,
                              Vec3 vel, float life, int target, int beam = -1, Vec3? mem = null,
                              Vec3? memVel = null, Vec3? orbit = null)
    {
        int eid = world.spawn_round(src, faction, wid, kind, pos, vel, life, target, beam,
                                    mem, memVel, orbit);
        world.ecs.commit();
        return eid;
    }
}
