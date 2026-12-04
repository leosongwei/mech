// Record what a top-attack round actually did, and what it was chasing.
//
// Tuning the dive is a question about a whole pursuit, not about the last frame:
// a proportional-navigation law is judged on how far the round is led astray by a
// hull that stops, turns or fakes a turn, and on where it is when the target does
// it.  None of that survives in the log - the per-weapon lines are DEBUG, they
// carry no track, and the file they land in is thrown away every run.  So the
// range records the simulation itself instead: one JSONL line a tick while a
// top-attack round is in the air, the round's own state plus the true state of
// every hull it could be after.
//
//     {"time":12.43,"tick":373,"missiles":[...],"units":[...],"events":[...]}
//
// The missile rows are the seeker's state, under the component names it lives in -
// `tgt_mem` is the stare *point* (the memory, deck height), `tgt_vel` the velocity
// that memory is drifting at and `target` the hull it holds, so `target == -1` is
// a blinded round flying its memory.  The unit rows are ground truth, which is the
// half the round cannot see.  With both, a flight can be replayed through
// `flight.step` off the recorded state and compared with what the real one did.
//
// **A tick with no top-attack round on it is not recorded.**  The dive is the only
// thing the numbers are for, so a 30 mm burst or a SACLOS on its way to the
// defence post leaves nothing behind, and the file stays a few hundred kB for an
// evening of flying instead of a few hundred MB.
//
// Enabled by `MECH_RECORD` (`dev.sh range` passes 1; `MECH_RECORD=0` turns it
// off), path `MECH_RECORD_PATH` (default `/tmp/mech-range-trace.jsonl`).
//
// Ported from `backend/server/modes/range/record.py`.

using System.Runtime.CompilerServices;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Mech.Server.Modes.Range;

/// <summary>A JSONL trace of the range's top-attack rounds and the hulls they chase.</summary>
public sealed class Record
{
    public const string DEFAULT_PATH = "/tmp/mech-range-trace.jsonl";
    public const string KIND = "top";               // the round this file exists for
    public static readonly string[] KEEP_EVENTS = { "boom", "seeker", "intercept" };
    private static readonly HashSet<string> OFF = new() { "", "0", "off", "no", "false" };
    private static readonly HashSet<string> ON = new() { "1", "on", "yes", "true" };
    // what travels with the round: enough to re-fly it, nothing about its hp pool
    public static readonly string[] ROUND_KEYS =
    {
        "kind", "loft", "apex", "turn_r", "pn_n", "pn_r", "pn_v",
        "mass", "dia", "cl_max", "cl_alpha", "cd0", "k_cl", "maxvel",
        "thrust", "burn", "ignite", "life", "range", "ed", "er",
    };

    private static readonly ILogger log = MechLog.get("mech.record");

    // Python hangs the open trace off `world.record`; the world has no such slot
    // here, so the traces are kept in a table keyed by the world they belong to.
    private static readonly ConditionalWeakTable<World, Record> _open = new();

    public string path;
    public HashSet<int> recent = new();    // rounds on the previous line
    private readonly StreamWriter fh;

    /// <summary>Open a trace when `MECH_RECORD` asks for one, else null.</summary>
    public static Record? start(World world)
    {
        string flag = (Environment.GetEnvironmentVariable("MECH_RECORD") ?? "").Trim();
        if (flag.Length == 0 || OFF.Contains(flag.ToLowerInvariant())) return null;
        string path = (Environment.GetEnvironmentVariable("MECH_RECORD_PATH") ?? "").Trim();
        if (!ON.Contains(flag.ToLowerInvariant()))
            path = path.Length > 0 ? path : flag;   // MECH_RECORD=/tmp/x.jsonl works too
        return new Record(path.Length > 0 ? path : DEFAULT_PATH, world);
    }

    /// <summary>`if getattr(world, "record", None) is None: world.record = start(world)`
    /// - a restart keeps writing to the same file.</summary>
    public static void attach(World world)
    {
        if (_open.TryGetValue(world, out _)) return;
        var rec = start(world);
        if (rec is not null) _open.Add(world, rec);
    }

    /// <summary>The mode's post system: sample the tick, if a trace is open.</summary>
    public static void run(World world, float dt)
    {
        if (_open.TryGetValue(world, out var rec)) rec.sample(world, dt);
    }

    public Record(string path, World world)
    {
        this.path = path;
        // Python opens the file "w" - a run starts a fresh trace, it does not grow
        // one run's file into the next - and line buffered, which `AutoFlush` is:
        // a tool tails this file while the range is flying.
        fh = new StreamWriter(new FileStream(path, FileMode.Create, FileAccess.Write,
                                            FileShare.ReadWrite))
        {
            AutoFlush = true,
        };
        _line(_header(world));
    }

    // -- writing ------------------------------------------------------
    private void _line(Dictionary<string, object?> row) =>
        fh.WriteLine(JsonSerializer.Serialize(row));

    private Dictionary<string, object?> _header(World world)
    {
        var wd = _top();                    // the round this file is about
        float dt = world.dt > 0f ? world.dt : 1f / 30f;
        log.LogInformation("range trace -> {path}", path);
        return new Dictionary<string, object?>
        {
            ["kind"] = "header",
            ["when"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["mode"] = world.mode,
            ["tick_hz"] = MathF.Round(1f / dt, 3),
            ["round"] = wd.key,
            ["params"] = _params(wd),
        };
    }

    /// <summary>The top-attack round's defs - the one thing this file is about.</summary>
    private static WeaponDef _top()
    {
        foreach (var wd in Defs.WEAPONS)
            if (wd.kind == KIND) return wd;
        throw new InvalidOperationException($"no weapon of kind '{KIND}'");
    }

    /// <summary>`{k: wd[k] for k in ROUND_KEYS if k in wd}` - every key of the
    /// Python table is a field here, so the filter is the table itself.</summary>
    private static Dictionary<string, object?> _params(WeaponDef wd) => new()
    {
        ["kind"] = wd.kind, ["loft"] = wd.loft, ["apex"] = wd.apex, ["turn_r"] = wd.turn_r,
        ["pn_n"] = wd.pn_n, ["pn_r"] = wd.pn_r, ["pn_v"] = wd.pn_v,
        ["mass"] = wd.mass, ["dia"] = wd.dia, ["cl_max"] = wd.cl_max,
        ["cl_alpha"] = wd.cl_alpha, ["cd0"] = wd.cd0, ["k_cl"] = wd.k_cl,
        ["maxvel"] = wd.maxvel, ["thrust"] = wd.thrust, ["burn"] = wd.burn,
        ["ignite"] = wd.ignite, ["life"] = wd.life, ["range"] = wd.range,
        ["ed"] = wd.ed, ["er"] = wd.er,
    };

    // -- sampling -----------------------------------------------------
    /// <summary>Python's `Record.run`; renamed because `run(world, dt)` is already
    /// the static system this mode registers.</summary>
    public void sample(World world, float dt)
    {
        var e = world.ecs;
        var missiles = new List<Dictionary<string, object?>>();
        foreach (var g in e.groups(TraceRoundColumns.names))
        {
            var c = new TraceRoundColumns(g);
            foreach (var r in c)
            {
                var w = Defs.WEAPONS[r.wid];
                if (w.kind != KIND) continue;   // not the round this file is about: no track
                missiles.Add(new Dictionary<string, object?>
                {
                    ["id"] = r.eid,
                    ["pos"] = _p(r.pos),
                    ["vel"] = _p(r.vel),
                    ["proj_age"] = MathF.Round(r.age, 3),
                    ["proj_trav"] = MathF.Round(r.trav, 2),
                    ["target"] = r.target,
                    ["tgt_mem"] = _p(r.mem),
                    ["tgt_vel"] = _p(r.mvel, 3),
                    ["hp"] = MathF.Round(r.hp, 2),
                    ["proj_src"] = r.src,
                    ["proj_pid"] = r.pid,
                });
            }
        }
        // the tick's own events about these rounds: where one went off, a seeker
        // losing or retaking a lock, a round shot down.  Read against the rounds
        // written on the previous line as well, because a round that goes off is
        // destroyed inside `projectiles` - its burst is the one tick on which it has
        // no row of its own, and that burst is the impact point
        var watch = new HashSet<int>();
        foreach (var m in missiles) watch.Add((int)m["id"]!);
        watch.UnionWith(recent);
        var events = new List<Dictionary<string, object?>>();
        foreach (var ev in world.events)
        {
            if (!ev.TryGetValue("k", out var k) || k is not string kind) continue;
            if (Array.IndexOf(KEEP_EVENTS, kind) < 0) continue;
            int proj = ev.TryGetValue("proj", out var pv) ? _int_of(pv) : -1;
            if (watch.Contains(proj)) events.Add(ev);
        }
        if (missiles.Count > 0)
        {
            recent = new HashSet<int>();
            foreach (var m in missiles) recent.Add((int)m["id"]!);
        }
        else if (events.Count > 0) recent.Clear();   // that was the end of the round
        else return;                                // nothing diving: this tick is not worth a line

        // the hulls: everything a seeker could hold (a round that loses one lock may
        // take another), not just the one it is holding
        var units = new List<Dictionary<string, object?>>();
        foreach (var g in e.groups(TraceUnitColumns.names))
        {
            var c = new TraceUnitColumns(g);
            foreach (var r in c)
            {
                units.Add(new Dictionary<string, object?>
                {
                    ["id"] = r.eid,
                    ["etype"] = (int)r.etype,
                    ["faction"] = (int)r.faction,
                    ["pos"] = _p(r.pos),
                    ["vel"] = _p(r.vel),
                    ["hp"] = MathF.Round(r.hp, 1),
                });
            }
        }
        _line(new Dictionary<string, object?>
        {
            ["time"] = MathF.Round(world.time, 3),
            ["tick"] = world.tick,
            ["missiles"] = missiles,
            ["units"] = units,
            ["events"] = events,
        });
    }

    public void close()
    {
        fh.Flush();
        fh.Dispose();
    }

    // -- helpers ------------------------------------------------------
    /// <summary>`[round(float(x), n) for x in a]`: a 3-vector, rounded for the file.</summary>
    private static float[] _p(Vec3 v, int n = 2) => new[]
    {
        MathF.Round(v.x, n), MathF.Round(v.y, n), MathF.Round(v.z, n),
    };

    /// <summary>`int(ev["proj"])`: the event table carries boxed numbers.</summary>
    private static int _int_of(object? v) => v switch
    {
        int i => i,
        long l => (int)l,
        float f => (int)f,
        double d => (int)d,
        _ => -1,
    };
}

/// <summary>The round rows a trace writes: the seeker's state under the component names
/// it lives in, plus the two words that say which round it is.  A round without a
/// seeker has no `tgt_mem` and is out of this schema - it is out of the file too.
/// </summary>
public sealed class TraceRoundColumns : Columns<TraceRoundRow>
{
    public float[] pos = null!, vel = null!, mem = null!, mvel = null!;
    public float[] age = null!, trav = null!, hp = null!;
    public int[] target = null!, src = null!, pid = null!;
    public byte[] wid = null!;

    public static readonly string[] names =
    {
        "proj_kind", "proj_wid", "pos", "vel", "proj_age", "proj_trav", "target",
        "tgt_mem", "tgt_vel", "hp", "proj_src", "proj_pid",
    };

    public TraceRoundColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        pos = g.f("pos"); vel = g.f("vel");
        mem = g.f("tgt_mem"); mvel = g.f("tgt_vel");
        age = g.f("proj_age"); trav = g.f("proj_trav"); hp = g.f("hp");
        target = g.i("target"); src = g.i("proj_src"); pid = g.i("proj_pid");
        wid = g.u8("proj_wid");
    }

    public override TraceRoundRow row(int i) => new TraceRoundRow(this, i);
}

/// <summary>One round's seeker state, under the component names it lives in:
/// `tgt_mem` is the stare *point*, `tgt_vel` the velocity that point is drifting at,
/// and `target` the hull it holds - so -1 is a blinded round flying its memory.</summary>
public readonly struct TraceRoundRow : IRow<TraceRoundColumns>
{
    private readonly TraceRoundColumns _c;
    public readonly int i;

    public TraceRoundRow(TraceRoundColumns c, int i) { _c = c; this.i = i; }

    public TraceRoundColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public Vec3 pos => new(_c.pos[i * 3], _c.pos[i * 3 + 1], _c.pos[i * 3 + 2]);
    public Vec3 vel => new(_c.vel[i * 3], _c.vel[i * 3 + 1], _c.vel[i * 3 + 2]);
    public Vec3 mem => new(_c.mem[i * 3], _c.mem[i * 3 + 1], _c.mem[i * 3 + 2]);
    public Vec3 mvel => new(_c.mvel[i * 3], _c.mvel[i * 3 + 1], _c.mvel[i * 3 + 2]);

    public float age => _c.age[i];
    public float trav => _c.trav[i];
    public float hp => _c.hp[i];
    public int target => _c.target[i];
    public int src => _c.src[i];
    public int pid => _c.pid[i];
    public byte wid => _c.wid[i];
}

/// <summary>The hull rows: everything a seeker could hold, which is what a blinded
/// round may take next.  Ground truth, the half the round cannot see.</summary>
public sealed class TraceUnitColumns : Columns<TraceUnitRow>
{
    public float[] pos = null!, vel = null!, hp = null!;
    public byte[] etype = null!, faction = null!;

    public static readonly string[] names = { "lockable", "etype", "faction", "pos", "vel", "hp" };

    public TraceUnitColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        etype = g.u8("etype"); faction = g.u8("faction");
        pos = g.f("pos"); vel = g.f("vel"); hp = g.f("hp");
    }

    public override TraceUnitRow row(int i) => new TraceUnitRow(this, i);
}

/// <summary>One hull on the trace's ground-truth side: the half the round cannot see.</summary>
public readonly struct TraceUnitRow : IRow<TraceUnitColumns>
{
    private readonly TraceUnitColumns _c;
    public readonly int i;

    public TraceUnitRow(TraceUnitColumns c, int i) { _c = c; this.i = i; }

    public TraceUnitColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public byte etype => _c.etype[i];
    public byte faction => _c.faction[i];
    public float hp => _c.hp[i];
    public Vec3 pos => new(_c.pos[i * 3], _c.pos[i * 3 + 1], _c.pos[i * 3 + 2]);
    public Vec3 vel => new(_c.vel[i * 3], _c.vel[i * 3 + 1], _c.vel[i * 3 + 2]);
}
