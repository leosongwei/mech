// `--check supplytrace`: dump every supply trip of a battle, plus the map it happened on.
//
// A temporary tool for reading the mission layer off a real battle: it runs the same
// scripted fight as `--check battle`, watches every AI mech whose current task becomes
// `SUPPLY`, and writes two JSON files into a directory:
//
//   map.json     the ground (tile classes at 32 m), the lanes, the bases and the towns
//   traces.json  one record per supply trip: who, which mission, which arms, why it
//                latched, where it drove (5 Hz), when it served, and how it ended
//
// Nothing here is part of the game: this file is the collection half of
// `docs/plans/AI-rework-effect/` and is deleted with the branch that carries it.

using System.Text.Json;
using Mech.Server.Systems.AI;

namespace Mech.Server.Harness;

public static class SupplyTrace
{
    private const float DT = 1f / 30f;
    private static readonly List<Trip> all = new();
    /// <summary>Ticks between two samples of a hull's position (5 Hz).</summary>
    private const int SAMPLE = 6;

    private sealed class Trip
    {
        public int id;
        public int eid;
        public int faction;
        public string etype = "";
        public string mission = "";
        public string[] arms = Array.Empty<string>();
        public int[] mag = Array.Empty<int>();
        public int[] ammo = Array.Empty<int>();
        public float hp, hpmax;
        public float[] arm_frac = Array.Empty<float>();
        public string reason = "";
        public byte town;
        public string town_name = "";
        public float px, pz, tx, tz;
        public float t_start;
        public float t_service = -1f;
        public float t_end = -1f;
        public string outcome = "running";
        public byte flags;
        public bool fallen;
        public Archetype? arch;
        public float phase_return = -1f, phase_service = -1f;
        public readonly List<float[]> pts = new();
        public readonly List<float[]> phases = new();
    }

    public static int run(int minutes, int seed, string dir)
    {
        Directory.CreateDirectory(dir);
        var t0 = DateTime.UtcNow;
        var world = new World(seed, "battle");
        Console.WriteLine($"trace: seed {seed}, {world.terrain.w}x{world.terrain.d} tiles, "
                          + $"{world.towns.Count} towns, {world.lanes.Count} lanes, built in "
                          + $"{(DateTime.UtcNow - t0).TotalMilliseconds:0} ms");
        var pilots = new List<Player>();
        for (int k = 0; k < 4; k++) pilots.Add(world.add_player($"BOT{k}"));
        var e = world.ecs;

        var live = new Dictionary<int, Trip>();     // eid -> the trip it is on
        all.Clear();
        int next_id = 0;
        int ticks = (int)(minutes * 60f / DT);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        for (int t = 0; t < ticks; t++)
        {
            foreach (var pl in pilots) Check.drive(world, pl, t);
            world.update(DT);
            if (t % SAMPLE != 0) continue;
            // the trips already running: a dead hull is *not* in `world.units()` any
            // more, so the open trips are walked first and the dead are recognised here
            foreach (int eid in live.Keys.ToList())
            {
                var trip = live[eid];
                // a hull that died hands its id to a reinforcement: `is_alive` says yes
                // and the archetype is what says it is not the same machine any more
                if (!e.is_alive(eid) || e.arch_of(eid) != trip.arch)
                {
                    close(world, trip, "died");
                    live.Remove(eid);
                    continue;
                }
                if (e.uv("ai_task_kind")[eid] != TaskKind.SUPPLY)
                {
                    close(world, trip, "aborted");
                    live.Remove(eid);
                    continue;
                }
                sample(world, trip, eid);
            }
            foreach (var eid in world.units())
            {
                if (!e.has(eid, "ai_task_kind")) continue;
                if (e.uv("ai_task_kind")[eid] != TaskKind.SUPPLY) continue;
                if (live.ContainsKey(eid)) continue;
                var trip = open_trip(world, eid, ref next_id);
                live[eid] = trip;
                sample(world, trip, eid);
            }
        }
        foreach (var trip in live.Values) close(world, trip, "running");
        sw.Stop();
        Console.WriteLine($"trace: {all.Count} supply trips in {minutes} min "
                          + $"({sw.Elapsed.TotalSeconds:0.0} s cpu)");
        var byOutcome = new SortedDictionary<string, int>();
        foreach (var trip in all)
            byOutcome[trip.outcome] = byOutcome.TryGetValue(trip.outcome, out int n) ? n + 1 : 1;
        Console.WriteLine("  outcomes: " + string.Join(" ",
            byOutcome.Select(kv => $"{kv.Key}={kv.Value}")));
        write_map(world, Path.Combine(dir, "map.json"));
        write_traces(all, Path.Combine(dir, "traces.json"));
        Console.WriteLine($"  written to {dir}");
        return 0;
    }

    /// <summary>Close a trip with its last sample: a hull killed on the way home is the
    /// normal end of a mission (`fallen = true`), and its path is the one that ends
    /// nowhere.</summary>
    private static void close(World world, Trip trip, string why)
    {
        trip.t_end = world.time;
        trip.fallen = why == "died";
        trip.outcome = why switch
        {
            "died" => "died",
            "running" => "running",
            _ => (trip.flags & TaskFlag.SUCCEEDED) != 0 || trip.t_service >= 0f
                ? "completed" : "aborted",
        };
        all.Add(trip);
    }

    /// <summary>Just the map of one seed, with nothing fought on it: the picture side
    /// of the tool reads this, so the terrain can be redrawn without a battle.</summary>
    public static int dump_map(int seed, string dir)
    {
        Directory.CreateDirectory(dir);
        var world = new World(seed, "battle");
        write_map(world, Path.Combine(dir, "map.json"));
        Console.WriteLine($"map: seed {seed} -> {Path.Combine(dir, "map.json")}");
        return 0;
    }

    // ------------------------------------------------------------------
    // one trip
    // ------------------------------------------------------------------
    private static Trip open_trip(World world, int eid, ref int next_id)
    {
        var e = world.ecs;
        var pos = e.fv("pos").get3(eid);
        var trip = new Trip
        {
            id = next_id++,
            eid = eid,
            faction = e.uv("faction")[eid],
            etype = Defs.UNIT_DEFS[e.uv("etype")[eid]].name,
            // a mission tag is a *component*, not a value: presence is the question
            mission = e.has(eid, "raider") ? "raid"
                    : e.has(eid, "front_mission") ? "front" : "other",
            arch = e.arch_of(eid),
            hp = e.fv("hp")[eid],
            hpmax = e.fv("hpmax")[eid],
            px = pos.x, pz = pos.z,
            t_start = world.time,
            town = e.uv("ai_task_town")[eid],
            tx = e.fv("ai_task_x")[eid],
            tz = e.fv("ai_task_z")[eid],
        };
        var arms = new List<string>();
        var mag = new List<int>();
        var ammo = new List<int>();
        var frac = new List<float>();
        for (int arm = 0; arm < 2; arm++)
        {
            int wid = e.uv("weapon").get(eid, arm);
            var wd = Defs.WEAPONS[wid];
            arms.Add(wid == Defs.WID_NONE ? "none" : wd.key);
            mag.Add(e.iv("mag").get(eid, arm));
            ammo.Add(e.iv("ammo").get(eid, arm));
            int full = wd.mag + wd.reserve;
            frac.Add(full > 0 ? (mag[^1] + ammo[^1]) / (float)full : 1f);
        }
        trip.arms = arms.ToArray();
        trip.mag = mag.ToArray();
        trip.ammo = ammo.ToArray();
        trip.arm_frac = frac.ToArray();
        float hp_frac = trip.hpmax > 0f ? trip.hp / trip.hpmax : 1f;
        float arm0 = e.has(eid, "arm_hp") && e.fv("arm_hpmax").get(eid, 0) > 0f
            ? e.fv("arm_hp").get(eid, 0) / e.fv("arm_hpmax").get(eid, 0) : 1f;
        float arm1 = e.has(eid, "arm_hp") && e.fv("arm_hpmax").get(eid, 1) > 0f
            ? e.fv("arm_hp").get(eid, 1) / e.fv("arm_hpmax").get(eid, 1) : 1f;
        var why = new List<string>();
        if (hp_frac < 0.6f) why.Add($"hull {hp_frac * 100:0}%");
        if (arm0 < 0.6f) why.Add($"L arm {arm0 * 100:0}%");
        if (arm1 < 0.6f) why.Add($"R arm {arm1 * 100:0}%");
        for (int arm = 0; arm < 2; arm++)
            if (frac[arm] < 0.2f && arms[arm] != "none")
                why.Add($"{(arm == 0 ? "L" : "R")} ammo {frac[arm] * 100:0}%");
        trip.reason = string.Join(", ", why);
        trip.town_name = trip.town < world.towns.Count ? world.towns[trip.town].name : "BASE";
        return trip;
    }

    private static void sample(World world, Trip trip, int eid)
    {
        var e = world.ecs;
        var p = e.fv("pos").get3(eid);
        trip.pts.Add(new[] { p.x, p.z, world.time });
        byte phase = e.uv("ai_task_phase")[eid];
        trip.phases.Add(new[] { (float)phase, world.time });
        if ((phase == TaskPhase.SERVICING) && trip.t_service < 0f)
        {
            trip.t_service = world.time;
            trip.tx = e.fv("ai_task_x")[eid];
            trip.tz = e.fv("ai_task_z")[eid];
        }
        trip.flags = e.uv("ai_task_flags")[eid];
    }

    public static void write_map(World world, string path)
    {
        var terrain = world.terrain;
        const int K = 2;                                  // 2 tiles = 32 m per cell
        int cw = terrain.w / K, cd = terrain.d / K;
        var rows = new List<string>(cd);
        for (int j = 0; j < cd; j++)
        {
            var chars = new char[cw];
            for (int i = 0; i < cw; i++)
            {
                // the class of the cell: a wall or a roof wins over the ground under it
                byte cls = Terrain.TILE_GRASS;
                for (int jj = 0; jj < K; jj++)
                    for (int ii = 0; ii < K; ii++)
                    {
                        byte t = terrain.tiles[(j * K + jj) * terrain.w + i * K + ii];
                        if (t == Terrain.TILE_BUILDING || t == Terrain.TILE_SOLID
                            || t == Terrain.TILE_BASE || t == Terrain.TILE_ROCK)
                            cls = t;
                        else if (cls == Terrain.TILE_GRASS && t != Terrain.TILE_GRASS)
                            cls = t;
                    }
                chars[i] = cls switch
                {
                    Terrain.TILE_ROAD => 'r',
                    Terrain.TILE_BUILDING => 'b',
                    Terrain.TILE_TREE => 't',
                    Terrain.TILE_FOREST => 'f',
                    Terrain.TILE_ROCK => '#',
                    Terrain.TILE_BASE => 'B',
                    Terrain.TILE_SOLID => 'W',
                    _ => '.',
                };
            }
            rows.Add(new string(chars));
        }
        var towns = new List<Dictionary<string, object?>>();
        foreach (var town in world.towns)
            towns.Add(new Dictionary<string, object?>
            {
                ["index"] = town.index, ["name"] = town.name,
                ["x"] = town.x, ["z"] = town.z, ["owner"] = town.owner,
                ["lane"] = town.lane, ["radius"] = town.radius,
            });
        var lanes = new List<List<float>>();
        foreach (var lane in world.lanes)
        {
            var flat = new List<float>();
            foreach (var (x, z) in lane) { flat.Add(x); flat.Add(z); }
            lanes.Add(flat);
        }
        var bases = new List<Dictionary<string, object?>>();
        foreach (var (faction, at) in world.terrain.bases)
            bases.Add(new Dictionary<string, object?>
            {
                ["faction"] = faction, ["x"] = at.Item1, ["z"] = at.Item2,
            });
        // the relief, for the picture: heights at 64 m, one flat list of metres
        const int R = 4;
        int rw = terrain.w / R, rd = terrain.d / R;
        var relief = new List<int>(rd * rw);
        for (int j = 0; j < rd; j++)
            for (int i = 0; i < rw; i++)
                relief.Add((int)terrain.h[(j * R) * terrain.w + i * R]);
        var map = new Dictionary<string, object?>
        {
            ["cell_m"] = K * Terrain.TILE,
            ["w"] = cw, ["d"] = cd,
            ["base_m"] = Terrain.TILE,
            ["bases"] = bases, ["towns"] = towns, ["lanes"] = lanes,
            ["rows"] = rows,
            ["relief_m"] = R * Terrain.TILE, ["relief_w"] = rw, ["relief_d"] = rd,
            ["relief"] = relief,
        };
        File.WriteAllText(path, JsonSerializer.Serialize(map));
    }

    private static void write_traces(List<Trip> all, string path)
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (var t in all)
        {
            var pts = new List<float[]>(t.pts.Count);
            foreach (var p in t.pts) pts.Add(p);
            list.Add(new Dictionary<string, object?>
            {
                ["id"] = t.id, ["eid"] = t.eid, ["faction"] = t.faction,
                ["etype"] = t.etype, ["mission"] = t.mission,
                ["arms"] = t.arms, ["mag"] = t.mag, ["ammo"] = t.ammo,
                ["arm_frac"] = t.arm_frac,
                ["hp_frac"] = t.hpmax > 0f ? t.hp / t.hpmax : 1f,
                ["reason"] = t.reason, ["town"] = t.town, ["town_name"] = t.town_name,
                ["start"] = new[] { t.px, t.pz }, ["depot"] = new[] { t.tx, t.tz },
                ["t_start"] = t.t_start, ["t_service"] = t.t_service, ["t_end"] = t.t_end,
                ["outcome"] = t.outcome, ["fallen"] = t.fallen, ["flags"] = t.flags, ["points"] = pts,
                ["phases"] = t.phases,
            });
        }
        File.WriteAllText(path, JsonSerializer.Serialize(list));
    }
}
