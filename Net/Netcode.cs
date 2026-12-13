// Wire protocol: compressed world init, binary snapshots, JSON meta.
//
// Ported from `backend/server/netcode.py`.  This file is the compatibility
// contract with `frontend/src/net.js`: the client reads fixed byte offsets out
// of the snapshot and fixed table names out of the init payload, so everything
// here is little-endian, row-major and named exactly like the Python side.
//
//   init       one JSON text frame, `static_payload` + who you are
//   clock      the 16 B block every binary frame opens with: magic, tick, the
//              echo of the pilot's own ack, the server's tick rate (`tps`x100)
//              and this pilot's loss over the last second (`loss`x0.01 %)
//   snapshot   that clock, then eight u16 counts (one per unit class, then
//              projectiles, smoke, contacts) - 32 B - then unit rows in five
//              widths (`ROWS`: mech 74, apc 46, base 30, wreck/bunker 25,
//              infantry 20 B), 32 B projectile rows, 32 B smoke rows, and -
//              every `CONTACT_EVERY` ticks - the minimap's 6 B contact rows.
//              It was 14 B with three counts and one 80 B row for everything
//              until the wire stopped dumping columns and started sending what
//              each kind of entity is read for.
//   ping       the clock block alone, 16 B (`MAGIC_PING`): what a congested
//              pilot gets instead of a snapshot, and what every tick between
//              two snapshots carries.  It exists so the clock - and with it the
//              ack the server judges him by - keeps moving while the pipe
//              drains.  The client leaves its whole field untouched on one.
//   fx         the round events (`shot`, `boom`) as 24 B rows under `MAGIC_FX`
//              - 6 B header + count - plus a JSON text frame for the rare ones
//              (a kill line, a capture, a seeker losing its lock), filtered per
//              ear by `hearable`
//   meta       one JSON text frame per pilot, 10 Hz
//
// The JSON tables are public *fields* on the C# side (`WeaponDef.wid`,
// `UnitDef.arms`, ...), which `System.Text.Json` skips unless `IncludeFields`
// is on - hence `Defs.WIRE_JSON` everywhere a payload is serialised.

using System.Buffers.Binary;
using System.IO.Compression;
using Mech.Server.Systems;

namespace Mech.Server;

public static class Netcode
{
    public const uint MAGIC = 0x4D454348;      // "MECH"
    public const uint MAGIC_FX = 0x4D454346;    // "MECF": the round events, as rows
    public const uint MAGIC_PING = 0x4D454350;  // "MECP"
    // Both binary frames start with the same 16 B clock block: magic, tick, the
    // echo of the pilot's own ack (what RTT is measured on), the server's tick
    // rate and this pilot's loss over the last second.  A snapshot carries the
    // clock block and then its eight counts; a hold frame *is* the block.
    public const int CLOCK = 16;
    public const int HEADER = CLOCK + 16;      // clock + eight u16 counts
    // A unit row is as wide as the *kind* of unit needs, not as wide as the
    // richest one: the five classes below are the five layouts the client
    // actually reads (see the offsets at `snapshot_bytes`).  It used to be one
    // 80 B row for everything - a numpy column dump from before the archetype
    // storage, where an infantryman paid for a mech's arms, magazines and
    // sight, 56 of his 80 bytes empty.
    // An entity id is 32 bits on the wire, exactly as wide as the store's own id
    // (`Ecs/Ecs.cs`): ids are minted by a counter and never handed out twice inside a
    // round, so a round that lives long enough is a round whose ids outgrow 65536.
    public const int ID = 4;
    public const int ROWS = 5;                 // mech, vehicle, base, structure, soft
    public const int ROW_MECH = 80;
    public const int ROW_VEHICLE = 52;
    public const int ROW_BASE = 32;
    public const int ROW_STRUCT = 27;
    public const int ROW_SOFT = 22;
    // A round's fields, in wire order, as the residual codec reads them: the id is
    // the row's key and travels on its own, `pos` and `vel` are the two columns a
    // frame carries a scale for, and `bank` is the one field only a rolling
    // airframe fills.  A *key row* is this table raw - the 33 B row the wire
    // carried before the codec existed - and a *delta row* is the id, a change
    // mask and the fields that moved (`Net/RowCodec.cs`).
    public static readonly RowCodec.Field[] ROUND_FIELDS =
    {
        new("kind", RowCodec.Ty.U8, 1, -1),
        new("wid", RowCodec.Ty.U8, 1, -1),
        new("faction", RowCodec.Ty.U8, 1, -1),
        new("flags", RowCodec.Ty.U8, 1, -1),
        new("pos", RowCodec.Ty.F32, 3, 0),
        new("vel", RowCodec.Ty.F32, 3, 1),
        new("bank", RowCodec.Ty.I8, 1, -1),
    };
    public const int ROUND_COLS = 2;
    /// <summary>The round block opens with the number of key rows and one scale per
    /// column (`RowCodec.Block.preamble`).</summary>
    public const int ROUND_PREAMBLE = 2 + ROUND_COLS * 4;
    /// <summary>A round's key row: its id plus every field of `ROUND_FIELDS` raw.</summary>
    public const int PROJ_STRIDE = 33;
    /// <summary>Steps a round's bank arrives in: a signed byte of 1.4 deg covers the
    /// full turn, which is finer than a 1.5 m airframe seen from the cockpit can show
    /// and 4 B cheaper per row than the quaternion it is read off.</summary>
    public const float BANK_STEPS = 128f / MathF.PI;
    public const int SMOKE_STRIDE = 33;
    public const int CONTACT_STRIDE = 6;       // minimap point: x, z, faction, etype
    /// <summary>`etype`'s top bit on a minimap point: the side is remembering where this
    /// one was, not looking at it (`Systems/Datalink.cs`, `MEMORY`).</summary>
    public const byte CONTACT_STALE = 0x80;
    // a round leaving / a round landing: kind, wid, id, x, y, z, r, flags.  The
    // position and the radius stay **float32** - they are floats in the world
    // and the wire is not the place to start rounding them; what this row saves
    // is JSON's key names, not the precision of the data.
    public const int FX_STRIDE = 24;
    public const int CONTACT_EVERY = 8;        // ticks: 3.75 Hz, and that is smooth
    public const float CONTACT_QUANT = 8f;     // metres per unit of the u16 (16 km -> 2000, 524 km full)
    /// <summary>Metres per unit of a heightfield vertex on the wire.  A face of
    /// the ground is 16 m across, so 5 cm is far finer than anything the mesh can
    /// show - what the unit buys is that a slope is a slope and not a terrace.</summary>
    public const float H_UNIT = 0.05f;

    // ------------------------------------------------------------------
    // init
    // ------------------------------------------------------------------
    /// <summary>`base64(zlib(bytes))` - exactly the Python `_b64`, because the
    /// client inflates it with its own JS zlib: a raw deflate stream has no
    /// header for it to sniff, so the zlib wrapper is mandatory.</summary>
    public static string _b64(byte[] raw) => Convert.ToBase64String(_zlib(raw));

    public static byte[] _zlib(byte[] raw)
    {
        // `CompressionLevel.SmallestSize` is a dynamic-Huffman deflate, which is
        // what zlib level 6 does for this kind of data (a heightfield and three
        // tile planes); the client does not care which level produced the frame
        using var ms = new MemoryStream(raw.Length / 3 + 64);
        using (var z = new ZLibStream(ms, CompressionLevel.SmallestSize, leaveOpen: true))
            z.Write(raw, 0, raw.Length);
        return ms.ToArray();
    }

    /// <summary>Everything the client needs once (map, definitions).</summary>
    public static Dictionary<string, object?> static_payload(World world)
    {
        var t = world.terrain;
        // heights travel as u16 `H_UNIT` steps: the biggest plane in the init
        // frame before zlib, and the one the client's own prediction reads
        ushort hq(float v) => (ushort)Math.Clamp((int)MathF.Round(v / H_UNIT), 0, 65535);
        var hb = new byte[t.h.Length * 2];
        for (int k = 0; k < t.h.Length; k++)
            BinaryPrimitives.WriteUInt16LittleEndian(hb.AsSpan(k * 2), hq(t.h[k]));

        // the towns with the Python dict's keys, not the C# `Town`'s (which
        // also carries the capture timers only the server ever reads)
        var towns = new List<object?>(t.towns.Count);
        foreach (var tn in t.towns)
            towns.Add(new Dictionary<string, object?>
            {
                ["x"] = tn.x, ["z"] = tn.z,
                ["tile_x"] = tn.tile_x, ["tile_y"] = tn.tile_y,
                ["owner"] = tn.owner, ["progress"] = tn.progress, ["name"] = tn.name,
            });

        // a base is a 2-array of metres on the wire, never an object
        var bases = new Dictionary<int, object?>();
        foreach (var (fac, b) in t.bases) bases[fac] = new[] { b.x, b.z };

        var lanes = new List<object?>(t.lanes.Count);
        foreach (var lane in t.lanes)
        {
            var pts = new List<object?>(lane.Count);
            foreach (var (x, z) in lane) pts.Add(new[] { x, z });
            lanes.Add(pts);
        }

        var colors = new Dictionary<int, object?>();
        foreach (var (fac, c) in Defs.FACTION_COLORS) colors[fac] = c;
        var names = new Dictionary<int, object?>();
        foreach (var (fac, n) in Defs.FACTION_NAMES) names[fac] = n;
        var units = new Dictionary<int, object?>();
        foreach (var (etype, def) in Defs.UNIT_DEFS) units[etype] = def;
        var muzzles = new Dictionary<int, object?>();
        foreach (var (arm, m) in Defs.MECH_ARM_MUZZLE) muzzles[arm] = m;
        var reach = new Dictionary<string, object?>();
        foreach (var (kind, r) in Defs.MECH_ARM_REACH) reach[kind] = r;

        // the largest cross-section in the game: the outer ring of the RWR dial
        float rcs = 0f;
        foreach (var w in Defs.WEAPONS) rcs = MathF.Max(rcs, w.rcs);

        return new Dictionary<string, object?>
        {
            ["map"] = new Dictionary<string, object?>
            {
                ["w"] = t.w, ["h"] = t.d, ["tile"] = Terrain.TILE,
                ["hunit"] = H_UNIT,
                ["heights"] = _b64(hb),
                ["tiles"] = _b64(t.tiles),
                ["roads"] = _b64(t.roads),
                ["walls"] = _b64(t.walls),
            },
            ["weapons"] = Defs.WEAPONS,
            ["units"] = units,
            ["factions"] = new Dictionary<string, object?>
            {
                ["colors"] = colors, ["names"] = names,
            },
            ["bases"] = bases,
            ["lanes"] = lanes,
            ["towns"] = towns,
            ["mech"] = new Dictionary<string, object?>
            {
                ["hp"] = mech_hp_slots(),
                ["hitspheres"] = Defs.MECH_HITSPHERES,
                ["eye"] = Defs.MECH_EYE,
                ["sight_z"] = Defs.MECH_SIGHT_Z,
                // the arms' mechanical stops: the client clamps the sight it aims
                // into the envelope the mount can actually deliver, so the lead ring
                // is never an angle the gun cannot be laid at
                ["pitch_min"] = Defs.MECH_PITCH_MIN,
                ["pitch_max"] = Defs.MECH_PITCH_MAX,
                ["muzzles"] = muzzles,
                ["reach"] = reach,
                ["modules"] = Defs.MODULE_NAMES,
            },
            ["buyable"] = Defs.BUYABLE,
            ["rearm"] = new Dictionary<string, object?>
            {
                ["smoke_cost"] = Defs.SMOKE_LOAD_COST,
                ["smoke_charges"] = Defs.SMOKE_CHARGES,
                ["smoke_load_s"] = Defs.SMOKE_LOAD_S,
                ["sell_refund"] = Defs.SELL_REFUND,
                ["repair_cost"] = Defs.REPAIR_COST_PER_HP,
                ["swap_s"] = Defs.REARM_SWAP_S,
                ["ammo_s"] = Defs.REARM_AMMO_S,
                ["repair_s"] = Defs.REARM_REPAIR_PER_100HP_S,
            },
            ["debug"] = Environment.GetEnvironmentVariable("MECH_DEBUG") == "1",
            ["datalink"] = 1,
            ["mode"] = world.mode,
            // the radar equation's constants (`Defs.radar_k`): the client solves
            // the very same `d^2 <= K * v_closing` for the RWR
            ["radar"] = new Dictionary<string, object?>
            {
                ["v_ref"] = Defs.RADAR_V_REF, ["rcs"] = rcs,
            },
            ["lock"] = new Dictionary<string, object?>
            {
                ["frac"] = Defs.LOCK_FRAC,
            },
            ["zero"] = new Dictionary<string, object?>
            {
                ["range"] = Defs.ZERO_RANGE, ["max_elev"] = Defs.ZERO_MAX_ELEV,
                ["steps"] = Defs.ZERO_STEPS, ["default"] = Defs.ZERO_DEFAULT,
            },
        };
    }

    /// <summary>The mech's four hp columns as the client indexes them (`MOD_*`).</summary>
    public static int[] mech_hp_slots()
    {
        var d = Defs.UNIT_DEFS[Defs.ETYPE_MECH];
        var slots = new int[4];
        slots[Defs.MOD_CHASSIS] = (int)d.hp;
        if (d.arms is { Length: > 0 })
            for (int a = 0; a < 2 && a < d.arms.Length; a++)
                slots[Defs.MOD_LEFT + a] = (int)d.arms[a];
        return slots;
    }

    // ------------------------------------------------------------------
    // snapshot
    // ------------------------------------------------------------------
    /// <summary>(n * 4) uint16 - the hull pool in column 0, the arm pools in 2
    /// and 3.  Column 1 (`MOD_TORSO`) is always zero: the torso is hit geometry,
    /// not a health bar.  The layout is the client's (`net.js` reads four u16
    /// per unit), so it is built here rather than stored per entity.</summary>
    public static ushort[] hp_columns(World world, int[] eids)
    {
        var e = world.ecs;
        var outv = new ushort[eids.Length * 4];
        for (int k = 0; k < eids.Length; k++)
        {
            var s = e.slot(eids[k]);
            if (!s.ok) continue;
            var a = s.a;
            int row = s.row;
            outv[k * 4 + Defs.MOD_CHASSIS] = _u16(a.get_f("hp", row));
            if (a.has("arm_hp"))
            {
                outv[k * 4 + Defs.MOD_LEFT] = _u16(a.get_f("arm_hp", row, 0));
                outv[k * 4 + Defs.MOD_RIGHT] = _u16(a.get_f("arm_hp", row, 1));
            }
        }
        return outv;
    }

    /// <summary>The two fx events that fire dozens of times a second, as rows:
    /// a round leaving and a round landing.  Eight gatlings are 240 rounds a
    /// second and every one of them bursts where it lands, so this is 480
    /// events: as JSON each paid ~68 B, of which ~40 was its own key names
    /// (`"t":"fx","k":"boom","x":…`).  A row is 24 B: three ids, four floats
    /// exactly as the world carries them, one flags byte and three zero pad
    /// bytes.  Nothing about the data is rounded to get here - a float is a
    /// float.
    /// Everything else in `fx` is rare - a kill line, a capture, a seeker losing
    /// its lock - and stays a dictionary (`words`), because words are read by
    /// people and scripts and there is no rate to save on.</summary>
    public static byte[]? fx_bytes(List<Dictionary<string, object?>> evs,
                                   out List<Dictionary<string, object?>> words)
    {
        words = new List<Dictionary<string, object?>>();
        int n = 0;
        foreach (var ev in evs)
        {
            if (ev.GetValueOrDefault("k") is string k && (k == "shot" || k == "boom")) n++;
            else words.Add(ev);
        }
        if (n == 0) return null;
        var buf = GC.AllocateUninitializedArray<byte>(6 + n * FX_STRIDE);
        var s = buf.AsSpan();
        _w32(s, 0, MAGIC_FX);
        _w16(s, 4, n);
        int off = 6;
        foreach (var ev in evs)
        {
            if (ev.GetValueOrDefault("k") is not string k) continue;
            bool shot = k == "shot";
            if (!shot && k != "boom") continue;
            s[off + 0] = (byte)(shot ? 1 : 2);          // 1 shot, 2 boom
            s[off + 1] = (byte)_num(ev.GetValueOrDefault("wid"));
            // `eid` for a shot (whose muzzle to flash), `proj` for a boom
            _w32(s, off + 2, (uint)(int)_num(ev.GetValueOrDefault(shot ? "eid" : "proj")));
            _wf(s, off + 6, _num(ev.GetValueOrDefault("x")));
            _wf(s, off + 10, _num(ev.GetValueOrDefault("y")));
            _wf(s, off + 14, _num(ev.GetValueOrDefault("z")));
            _wf(s, off + 18, _num(ev.GetValueOrDefault("r")));
            s[off + 22] = (byte)((_truthy(ev, "big") ? 1 : 0)
                                 | (_truthy(ev, "blast") ? 2 : 0)
                                 | (_truthy(ev, "small") ? 4 : 0)
                                 | (((int)_num(ev.GetValueOrDefault("arm")) & 3) << 3));
            s[off + 23] = 0;                    // pad, written - never heap bytes
            off += FX_STRIDE;
        }
        return buf;
    }

    /// <summary>The clock block, written at the front of both binary frames:
    /// magic, tick, `echo` (the pilot's newest ack, sent back so he can time a
    /// round trip without a synchronised clock), `tps` and `loss` in hundredths
    /// of a percent.  `loss` is per pilot - it is *his* skipped snapshots.</summary>
    private static void _clock(Span<byte> s, uint magic, int tick, int echo,
                               int tps_x100, int loss_x10000)
    {
        _w32(s, 0, magic);
        _w32(s, 4, (uint)tick);
        _w32(s, 8, (uint)echo);
        _w16(s, 12, tps_x100);
        _w16(s, 14, loss_x10000);
    }

    /// <summary>The clock block on its own: what a congested pilot gets instead
    /// of a snapshot, and what makes a healthy link's frame rate 30/s.</summary>
    public static byte[] ping_bytes(int tick, int echo, int tps_x100, int loss_x10000)
    {
        var buf = GC.AllocateUninitializedArray<byte>(CLOCK);
        _clock(buf.AsSpan(), MAGIC_PING, tick, echo, tps_x100, loss_x10000);
        return buf;
    }

    /// <summary>`np.clip(x, 0, 65535).astype(uint16)`: clamp, then truncate.</summary>
    private static ushort _u16(float v) =>
        v <= 0f ? (ushort)0 : v >= 65535f ? (ushort)65535 : (ushort)v;
    private static ushort _u16(int v) =>
        v <= 0 ? (ushort)0 : v >= 65535 ? (ushort)65535 : (ushort)v;

    /// <summary>A bearing as two bytes over the full turn, 0.0055 deg of it: the
    /// resolution a turret is read at, against the 12 bits a metre-scale float would
    /// spend on 4.3e-7 rad nobody can see.  `-pi..pi` maps to `0..65535`.</summary>
    public static ushort _angle(float rad) =>
        (ushort)((int)(((MathUtil.wrap_pi(rad) + MathF.PI) / MathUtil.TAU) * 65536f) & 0xFFFF);

    // A component a wreck, a corpse or a round need not own: these answer the
    // registered default instead of throwing on the archetype that lacks it.
    private static float _f(Archetype a, int row, string name, int c = 0) =>
        a.has(name) ? a.get_f(name, row, c) : 0f;
    private static int _i(Archetype a, int row, string name) =>
        a.has(name) ? a.get_i(name, row) : 0;
    private static byte _b(Archetype a, int row, string name) =>
        a.has(name) ? a.get_u8(name, row) : (byte)0;

    /// <summary>`-1` -> 255 ("nobody"), anything else capped at 254.</summary>
    private static byte owner_of(Archetype a, int row)
    {
        int owner = _i(a, row, "owner");
        return (byte)(owner < 0 ? 255 : Math.Min(owner, 254));
    }

    /// <summary>bit0/1 the triggers, bit2/3 a reload in progress, bit4-5 what a
    /// wreck used to be (0 infantry, 1 apc, 2 mech).</summary>
    private static byte flags_of(Archetype a, int row, bool link = false)
    {
        byte trig = _b(a, row, "trigger");
        byte flags = (byte)(trig & 1);
        flags |= (byte)(((trig >> 1) & 1) << 1);
        if (_f(a, row, "reload_t", 0) > 0f) flags |= 1 << 2;
        if (_f(a, row, "reload_t", 1) > 0f) flags |= 1 << 3;
        flags |= (byte)((_b(a, row, "wreck_kind") & 3) << 4);
        if (link) flags |= 1 << 6;
        return flags;
    }

    private static void _w16(Span<byte> s, int o, int v) =>
        BinaryPrimitives.WriteUInt16LittleEndian(s[o..], (ushort)(v & 0xFFFF));
    private static void _w32(Span<byte> s, int o, uint v) =>
        BinaryPrimitives.WriteUInt32LittleEndian(s[o..], v);
    private static void _wf(Span<byte> s, int o, float v) =>
        BinaryPrimitives.WriteSingleLittleEndian(s[o..], v);
    /// <summary>An entity id on the wire, or the no-target sentinel: an id is a
    /// 32-bit number and `-1` is how the store says "nothing" (`Defs`).</summary>
    private static uint _tid(int eid) => eid < 0 ? uint.MaxValue : (uint)eid;

    // ------------------------------------------------------------------
    // interest: one frame per pilot, not one per tick
    // ------------------------------------------------------------------
    // A snapshot used to be the whole field for everybody, and with 300-400
    // hulls on it that was 468 kB/s per pilot (94 % of the download, measured
    // with `--check net`).  It is now a **tier sphere around the pilot's own
    // eye**: the rows he can still use, and not one more.  Every radius below
    // is a client constant read the other way round, so the table is not a
    // taste - it is the answer to "where does the HUD stop reading this row".
    //
    //   6 km  mechs, APCs, the range's bunkers   fire control reaches 4 km
    //                                            (`Defs.ZERO_RANGE`: the centre
    //                                            cross and the impact marker
    //                                            solve against these rows) and
    //                                            the laser warning 4 km
    //         smoke, canisters and puffs         `map.js sightBlocked` reads
    //                                            puffs out to the same 4 km
    //   4.5 km guided rounds (rocket/SACLOS/top) the receiver's own gate is
    //                                            `RWR_RANGE` 3 km and it reads
    //                                            *these* rows, so 3 km is the
    //                                            floor; 4.5 km carries a launch
    //                                            made at the top of the guided
    //                                            arms' own reach (a 4 km lock,
    //                                            and the round leaving from
    //                                            behind the sight it was taken on)
    //   4 km  wrecks, shells                     a hulk and a tracer are still
    //                                            in the picture at the range a
    //                                            hull is
    //         infantry, civilians
    //   2 km  corpses, anything else
    //   always  the pilot's own hull, both command bases
    //
    // The bases are exempt because the HUD's base-integrity bars scan the
    // entity table for `type === 5` (`hud.js`): a base dropped at 2 km would
    // blink out of the top bar for most of a match.  Two rows are 2.4 kB/s.
    //
    // **Enter at R, leave at 1.15 R.**  `net.js` deletes every entity the
    // newest frame does not mention, so a hull parked on a circle would be
    // re-created (position snap, `mvx` smoothing reset) on every crossing -
    // the dead band is what turns that flicker into a single late departure.
    public const float TIER_HULL = 6000f;
    public const float TIER_WRECK = 4000f;
    public const float TIER_SHELL = 4000f;
    public const float TIER_ROUND = 4500f;
    public const float TIER_INF = 3000f;
    public const float TIER_SMOKE = 6000f;
    public const float TIER_DEFAULT = 2000f;
    public const float TIER_DEAD_BAND = 1.15f;

    /// <summary>rad, 50 deg: the cone the *pilot's own eye* is answered with, ten degrees
    /// wider than the side's sensor cone (`Datalink.CONE`).  The sight is drawn 80 degrees
    /// across at 1x (`Defs.HALF_FOV_H`), so a hull reaches the edge of the glass exactly
    /// when it leaves the sensor cone - and the row would be gone while the machine was
    /// still half on screen.  The wire answers the pilot's own eye to this angle instead:
    /// the same 4 km and the same line-of-sight cast, ten degrees of margin at the edge of
    /// the picture.</summary>
    public const float WIRE_CONE = 0.87266f;

    /// <summary>One pilot's interest sphere: where his eye is, the hull that
    /// must never be dropped, and the ids the last frame carried (the dead
    /// band).  Owned by the connection, reused every frame.</summary>
    public sealed class SnapshotView
    {
        public float x, z;
        public int faction = -1;
        public int mech = -1;
        // the pilot's own number, so the frame can carry every round he fired
        // whatever the interest sphere says about where it has flown to
        public int pid = -1;
        // the clock block's per-pilot fields, filled by `Client` before a frame
        // is built: the ack to echo back, and this pilot's loss last second
        public int echo = -1;
        public int loss_x10000;
        // the whole field, tiers off: the baseline a harness prices the
        // filtered frame against (nothing on the live server sets it)
        public bool all;
        public readonly HashSet<int> keep = new();
        // What this connection has been told about, class by class, as the residual
        // codec holds it: the values the next frame measures its residuals against.
        // One set per pilot, because it is one per pilot that is decoded.
        public readonly RowCodec.Block[] units =
        {
            new(MECH_FIELDS, MECH_COLS, _gather_mech),
            new(VEHICLE_FIELDS, VEHICLE_COLS, _gather_vehicle),
            new(BASE_FIELDS, BASE_COLS, _gather_base),
            new(STRUCT_FIELDS, STRUCT_COLS, _gather_struct),
            new(SOFT_FIELDS, SOFT_COLS, _gather_soft),
        };
        public readonly RowCodec.Block rounds = new(ROUND_FIELDS, ROUND_COLS, _gather_round);

        /// <summary>Forget every row this pilot has been shown: the next frame is all
        /// key rows.  A frame that never reached him (a full send queue) leaves his
        /// rows one frame behind, and a delta against a frame he never saw would put
        /// every row of it in the wrong place for good.</summary>
        public void resync()
        {
            foreach (var b in units) b.resync();
            rounds.resync();
        }

        public void at(World world, Player pl)
        {
            faction = pl.faction;
            pid = pl.pid;
            mech = world.ecs.is_alive(pl.mech) ? pl.mech : -1;
            if (mech >= 0)
            {
                var p = world.ecs.fv("pos").get3(mech);
                x = p.x;
                z = p.z;
                return;
            }
            // no hull: the client's camera sits in the base orbit and shows the
            // same field the base can see
            var (bx, bz) = world.terrain.bases[pl.faction];
            x = bx;
            z = bz;
        }
    }

    /// <summary>Which row layout a unit travels in.  The class is the shape of
    /// what the client reads off that kind of thing, not the type: a wreck and a
    /// bunker are both a body with a heading, an infantryman and a corpse are a
    /// point with a heading.</summary>
    public static int class_of(int etype) => etype switch
    {
        Defs.ETYPE_MECH => 0,
        Defs.ETYPE_APC => 1,
        Defs.ETYPE_BASE => 2,
        Defs.ETYPE_DEBRIS or Defs.ETYPE_BUNKER => 3,
        _ => 4,                 // rifleman, AT rifleman, civilian, corpse
    };

    /// <summary>Bytes one unit of this type costs on the wire.</summary>
    public static int row_bytes(int etype) => stride_of(class_of(etype));

    public static int stride_of(int cls) => cls switch
    {
        0 => ROW_MECH,
        1 => ROW_VEHICLE,
        2 => ROW_BASE,
        3 => ROW_STRUCT,
        _ => ROW_SOFT,
    };

    public static float tier_of_unit(int etype) => etype switch
    {
        Defs.ETYPE_MECH or Defs.ETYPE_APC or Defs.ETYPE_BUNKER => TIER_HULL,
        Defs.ETYPE_DEBRIS => TIER_WRECK,
        Defs.ETYPE_INF_RIFLE or Defs.ETYPE_INF_ROCKET or Defs.ETYPE_CIV => TIER_INF,
        Defs.ETYPE_BASE => float.PositiveInfinity,
        _ => TIER_DEFAULT,
    };

    public static float tier_of_round(int kind) => kind == 0 ? TIER_SHELL : TIER_ROUND;

    /// <summary>Is this row inside the pilot's sphere?  A row the last frame
    /// carried keeps its place out to `TIER_DEAD_BAND` further - enter at R,
    /// leave at 1.15 R.</summary>
    private static bool inside(Archetype a, int row, in SnapshotView v, float tier, int eid)
    {
        if (v.all || tier == float.PositiveInfinity) return true;
        if (eid == v.mech) return true;
        float dx = a.get_f("pos", row, 0) - v.x;
        float dz = a.get_f("pos", row, 2) - v.z;
        float r = v.keep.Contains(eid) ? tier * TIER_DEAD_BAND : tier;
        return dx * dx + dz * dz <= r * r;
    }

    /// <summary>How much of this hull the receiving side has: nothing, a current look at it,
    /// or the memory of where it was last seen (`Datalink.MEMORY`, 30 s).</summary>
    private enum Shared { none, current, remembered }

    private static Shared shared(World world, int faction, Archetype a, int row, int eid)
    {
        if (faction < 0 || !a.has("datalink")) return Shared.current;
        if (a.get_u8("faction", row) == faction) return Shared.current;
        if (Systems.Datalink.known(world, faction, eid)) return Shared.current;
        return Systems.Datalink.remember(world, faction, eid) is null
            ? Shared.none : Shared.remembered;
    }

    /// <summary>The snapshot sends a hull only while it is being looked at: those rows
    /// carry the entity's live position, so a remembered one would be an eye nobody has.
    /// The memory travels on the minimap instead, at the place it was last seen
    /// (`contacts_bytes`).
    ///
    /// Two looks answer for a hull: the side's shared picture (`shared_unit`, the 40-degree
    /// sensor cone) and - for the pilot whose frame this is - his own eye at `WIRE_CONE`,
    /// wide enough to reach the edge of the glass.  Only the second one is his alone: it
    /// puts no row in the side's table, so nothing about what an AI crew may react to
    /// changes with the shape of a window.</summary>
    private static bool wire_carries(World world, in SnapshotView v, Archetype a, int row, int eid)
        => shared(world, v.faction, a, row, eid) == Shared.current
           || (v.mech >= 0 && Systems.Datalink.sees(world, v.mech, eid, WIRE_CONE));

    /// <summary>...and whether the *side* has a current look at it.</summary>
    private static bool shared_unit(World world, int faction, Archetype a, int row, int eid)
        => shared(world, faction, a, row, eid) == Shared.current;

    /// <summary>The minimap's faction-filtered contact list.  Armour is shared only
    /// while a vehicle of the receiving faction observes it; people never travel on
    /// the datalink.  `faction < 0` is the unfiltered harness baseline.</summary>
    public static byte[] contacts_bytes(World world, int faction = -1)
    {
        var e = world.ecs;
        int[] uids = world.all_units();
        var buf = GC.AllocateUninitializedArray<byte>(uids.Length * CONTACT_STRIDE);
        var s = buf.AsSpan();
        int off = 0;
        foreach (int eid in uids)
        {
            var slot = e.slot(eid);
            if (!slot.ok || !slot.a.has("pos")) continue;
            var a = slot.a;
            int r = slot.row;
            int et = a.has("etype") ? a.get_u8("etype", r) : 0;
            if (et == Defs.ETYPE_CIV || et == Defs.ETYPE_CORPSE || a.has("person")) continue;
            var how = shared(world, faction, a, r, eid);
            if (how == Shared.none) continue;
            float x = a.get_f("pos", r, 0), z = a.get_f("pos", r, 2);
            byte flags = 0;
            if (how == Shared.remembered)
            {
                // the place it was last seen, never where it is now: what is remembered is a
                // memory, and a hull nobody can see must not report its live position
                var row = Systems.Datalink.remember(world, faction, eid)!;
                x = row.pos.x;
                z = row.pos.z;
                flags = CONTACT_STALE;
            }
            _w16(s, off + 0, (int)(x / CONTACT_QUANT));
            _w16(s, off + 2, (int)(z / CONTACT_QUANT));
            s[off + 4] = _b(a, r, "faction");
            s[off + 5] = (byte)(et | flags);
            off += CONTACT_STRIDE;
        }
        return off == buf.Length ? buf : buf[..off];
    }

    public static byte[] snapshot_bytes(World world, SnapshotView v, byte[]? contacts = null)
    {
        var e = world.ecs;
        int[] uids = world.all_units();        // hulls, wrecks, corpses - by id
        int[] pids = world.projectiles();
        int[] sids = e.query("smoke_r");       // canisters and puffs alike
        // Pass one: which rows this pilot's sphere carries, bucketed by the row
        // layout each of them travels in.  The counts are in the header, so they
        // have to be known before the first row is written.
        v.keep.Clear();
        var ku = new List<int>[ROWS];
        for (int c = 0; c < ROWS; c++) ku[c] = new List<int>(uids.Length / 4 + 4);
        foreach (int eid in uids)
        {
            var slot = e.slot(eid);
            if (!slot.ok || !slot.a.has("pos")) continue;
            int et = slot.a.has("etype") ? slot.a.get_u8("etype", slot.row) : 0;
            if (!v.all && !wire_carries(world, v, slot.a, slot.row, eid)) continue;
            if (!inside(slot.a, slot.row, v, tier_of_unit(et), eid)) continue;
            ku[class_of(et)].Add(eid);
        }
        var kp = new List<int>(pids.Length);
        foreach (int eid in pids)
        {
            var slot = e.slot(eid);
            if (!slot.ok || !slot.a.has("pos")) continue;
            int kind = slot.a.has("proj_kind") ? slot.a.get_u8("proj_kind", slot.row) : 0;
            // a pilot's own rounds ride his frame wherever they fly to: a munition
            // that circles a town 4 km out for five minutes is still his, and losing
            // sight of the one he just fired is not a fog-of-war rule
            bool mine = v.pid >= 0 && slot.a.has("proj_pid")
                        && slot.a.get_i("proj_pid", slot.row) == v.pid;
            if (!mine && !inside(slot.a, slot.row, v, tier_of_round(kind), eid)) continue;
            kp.Add(eid);
        }
        var ks = new List<int>(sids.Length);
        foreach (int eid in sids)
        {
            var slot = e.slot(eid);
            if (!slot.ok || !slot.a.has("pos")) continue;
            if (!inside(slot.a, slot.row, v, TIER_SMOKE, eid)) continue;
            ks.Add(eid);
        }
        for (int c = 0; c < ROWS; c++)
            foreach (int eid in ku[c]) v.keep.Add(eid);
        foreach (int eid in kp) v.keep.Add(eid);
        foreach (int eid in ks) v.keep.Add(eid);

        // Allocated whole and never pooled: a buffer cannot be returned until
        // the client's writer task has flushed its copy out.
        int nc = contacts is null ? 0 : contacts.Length / CONTACT_STRIDE;
        int total = HEADER + v.rounds.bound(kp.Count) + ks.Count * SMOKE_STRIDE
                    + nc * CONTACT_STRIDE;
        for (int c = 0; c < ROWS; c++)
            if (ku[c].Count > 0) total += v.units[c].bound(ku[c].Count);
        var buf = GC.AllocateUninitializedArray<byte>(total);
        var s = buf.AsSpan();
        _clock(s, MAGIC, world.tick, v.echo, Server.TPS_X100, v.loss_x10000);
        for (int c = 0; c < ROWS; c++) _w16(s, CLOCK + c * 2, ku[c].Count);
        _w16(s, CLOCK + 10, kp.Count);
        _w16(s, CLOCK + 12, ks.Count);
        _w16(s, CLOCK + 14, nc);

        int off = HEADER;

        // --- the five unit classes, each through the same codec --------------
        // A class block is its preamble (key count and one scale per column), the
        // rows this pilot already holds, then a whole row for each entity entering
        // his tier - so a hull is 80 B on the frame it appears and a few bytes on
        // every frame after that.
        for (int c = 0; c < ROWS; c++)
        {
            if (ku[c].Count > 0) v.units[c].encode(world, v.faction, ku[c], buf, ref off);
            else v.units[c].empty();
        }

        // --- rounds: the residual codec's own block --------------------------
        // The preamble (key count and one scale per column), then a delta row for
        // every round this pilot has already been shown, then a key row for each
        // one he has not.  A round that leaves the frame leaves the baseline with
        // it, on both sides, so a re-entering one is a key row again.
        if (kp.Count > 0) v.rounds.encode(world, v.faction, kp, buf, ref off);
        else v.rounds.empty();

        foreach (int eid in ks)
        {
            var slot = e.slot(eid);
            if (!slot.ok) continue;
            var a = slot.a;
            int r = slot.row;
            _w32(s, off + 0, (uint)eid);
            _wf(s, off + 4, _f(a, r, "pos", 0));
            _wf(s, off + 8, _f(a, r, "pos", 1));
            _wf(s, off + 12, _f(a, r, "pos", 2));
            _wf(s, off + 16, _f(a, r, "smoke_r", 0));
            _wf(s, off + 20, _f(a, r, "smoke_r", 1));
            _wf(s, off + 24, _f(a, r, "smoke_r", 2));
            _wf(s, off + 28, _f(a, r, "smoke_t"));
            // bit0: still a canister on its way, i.e. not a deployed puff
            s[off + 32] = (byte)(a.has("canister") ? 1 : 0);
            off += SMOKE_STRIDE;
        }
        if (nc > 0) { contacts!.CopyTo(s[off..]); off += nc * CONTACT_STRIDE; }
        // the buffer was sized for the worst case - every round as a key row - and
        // a frame of deltas is a fraction of that
        return off == buf.Length ? buf : buf[..off];
    }

    /// <summary>One round's values, as `ROUND_FIELDS` declares them: the four
    /// integer columns (the shared bit is decided here, for the pilot the frame is
    /// being written for), then `pos`, `vel` and the bank a rolling airframe leans
    /// with.  This is the whole of what the codec is told about a round.</summary>
    private static void _gather_round(World world, int eid, int viewer,
                                      float[] f, uint[] u)
    {
        var slot = world.ecs.slot(eid);
        if (!slot.ok) { Array.Clear(f); Array.Clear(u); return; }
        var a = slot.a;
        int r = slot.row;
        int kind = _b(a, r, "proj_kind");
        int faction = _b(a, r, "faction");
        // bit0 asks one question of every round with an airframe: is this one ours,
        // or has a receiver on our side placed it
        bool shared = faction == viewer
                      || (kind != Defs.PROJ_BULLET
                          && Systems.Datalink.missile_known(world, viewer, eid));
        u[0] = (uint)kind;
        u[1] = _b(a, r, "proj_wid");
        u[2] = (uint)faction;
        u[3] = shared ? 1u : 0u;
        u[4] = kind == Defs.PROJ_DRONE ? _bank_byte(a, r) : 0u;
        // the loitering munition is the one round whose wing leans - everything else
        // flies with its wings where the demand puts them and is drawn so
        f[0] = _f(a, r, "pos", 0);
        f[1] = _f(a, r, "pos", 1);
        f[2] = _f(a, r, "pos", 2);
        f[3] = _f(a, r, "vel", 0);
        f[4] = _f(a, r, "vel", 1);
        f[5] = _f(a, r, "vel", 2);
    }


    // The five unit classes as tables: a row is these fields in this order, and the
    // fourth element of a float picks the scale column it is quantised with - the
    // position, the velocity, the hull's own angles and (on a mech) the sight's.
    // The order is the row that class has always travelled in, so a key row is the
    // row `snapshot_bytes` wrote before the codec existed.
    public static readonly RowCodec.Field[] MECH_FIELDS =
    {
        new("etype", RowCodec.Ty.U8, 1, -1),
        new("faction", RowCodec.Ty.U8, 1, -1),
        new("owner", RowCodec.Ty.U8, 1, -1),
        new("flags", RowCodec.Ty.U8, 1, -1),
        new("target", RowCodec.Ty.U32, 1, -1),
        new("pos", RowCodec.Ty.F32, 3, 0),
        new("yaw", RowCodec.Ty.F32, 1, 2),
        new("pitch", RowCodec.Ty.F32, 1, 2),
        new("turret_yaw", RowCodec.Ty.F32, 1, 2),
        new("leg_yaw", RowCodec.Ty.F32, 1, 2),
        new("vel", RowCodec.Ty.F32, 3, 1),
        new("hp", RowCodec.Ty.U16, 1, -1),
        new("arm_hp", RowCodec.Ty.U16, 2, -1),
        new("ammo", RowCodec.Ty.U16, 2, -1),
        new("mag", RowCodec.Ty.U16, 2, -1),
        new("weapon", RowCodec.Ty.U16, 2, -1),
        new("sight_yaw", RowCodec.Ty.F32, 1, 3),
        new("sight_pitch", RowCodec.Ty.F32, 1, 3),
        new("gaze", RowCodec.Ty.U16, 1, -1),
    };
    public const int MECH_COLS = 4;

    public static readonly RowCodec.Field[] VEHICLE_FIELDS =
    {
        new("etype", RowCodec.Ty.U8, 1, -1),
        new("faction", RowCodec.Ty.U8, 1, -1),
        new("owner", RowCodec.Ty.U8, 1, -1),
        new("flags", RowCodec.Ty.U8, 1, -1),
        new("target", RowCodec.Ty.U32, 1, -1),
        new("pos", RowCodec.Ty.F32, 3, 0),
        new("yaw", RowCodec.Ty.F32, 1, 2),
        new("pitch", RowCodec.Ty.F32, 1, 2),
        new("turret_yaw", RowCodec.Ty.F32, 1, 2),
        new("vel", RowCodec.Ty.F32, 3, 1),
        new("hp", RowCodec.Ty.U16, 1, -1),
        new("gaze", RowCodec.Ty.U16, 1, -1),
    };
    public const int VEHICLE_COLS = 3;

    public static readonly RowCodec.Field[] BASE_FIELDS =
    {
        new("etype", RowCodec.Ty.U8, 1, -1),
        new("faction", RowCodec.Ty.U8, 1, -1),
        new("pos", RowCodec.Ty.F32, 3, 0),
        new("yaw", RowCodec.Ty.F32, 1, 1),
        new("pitch", RowCodec.Ty.F32, 1, 1),
        new("turret_yaw", RowCodec.Ty.F32, 1, 1),
        new("hp", RowCodec.Ty.U16, 1, -1),
    };
    public const int BASE_COLS = 2;

    public static readonly RowCodec.Field[] STRUCT_FIELDS =
    {
        new("etype", RowCodec.Ty.U8, 1, -1),
        new("faction", RowCodec.Ty.U8, 1, -1),
        new("flags", RowCodec.Ty.U8, 1, -1),
        new("pos", RowCodec.Ty.F32, 3, 0),
        new("yaw", RowCodec.Ty.F32, 1, 1),
        new("leg_yaw", RowCodec.Ty.F32, 1, 1),
    };
    public const int STRUCT_COLS = 2;

    public static readonly RowCodec.Field[] SOFT_FIELDS =
    {
        new("etype", RowCodec.Ty.U8, 1, -1),
        new("faction", RowCodec.Ty.U8, 1, -1),
        new("pos", RowCodec.Ty.F32, 3, 0),
        new("yaw", RowCodec.Ty.F32, 1, 1),
    };
    public const int SOFT_COLS = 2;

    /// <summary>One class's values, as `MECH_FIELDS` and its siblings declare them:
    /// the row a client decodes, and the baseline the next frame is measured against.</summary>
    private static void _gather_unit(World world, int eid, int viewer, int cls,
                                     float[] f, uint[] u)
    {
        var slot = world.ecs.slot(eid);
        if (!slot.ok) { Array.Clear(f); Array.Clear(u); return; }
        var a = slot.a;
        int r = slot.row;
        var e = world.ecs;
        int fi = 0;
        void F(float x) => f[fi++] = x;
        switch (cls)
        {
            case 0:
                {
                    u[0] = _b(a, r, "etype");
                    u[1] = _b(a, r, "faction");
                    u[2] = owner_of(a, r);
                    u[3] = flags_of(a, r, shared_unit(world, viewer, a, r, eid));
                    u[4] = _tid(_i(a, r, "target"));
                    F(_f(a, r, "pos", 0)); F(_f(a, r, "pos", 1)); F(_f(a, r, "pos", 2));
                    F(_f(a, r, "yaw")); F(_f(a, r, "pitch"));
                    F(_f(a, r, "turret_yaw")); F(_f(a, r, "leg_yaw"));
                    // the velocity the hull is *actually* moving at (`vel`, not
                    // `vel_cmd`): a hull following a slope has a vy
                    F(_f(a, r, "vel", 0)); F(_f(a, r, "vel", 1)); F(_f(a, r, "vel", 2));
                    int hp = _u16(_f(a, r, "hp"));
                    u[5] = (uint)hp;
                    u[6] = (uint)_u16(_f(a, r, "arm_hp", 0));
                    u[7] = (uint)_u16(_f(a, r, "arm_hp", 1));
                    // the two-slot counters go through the views, which answer the
                    // default for a hull that has no arms
                    var ammo = e.iv("ammo");
                    var mag = e.iv("mag");
                    var wpn = e.uv("weapon");
                    u[8] = (uint)_u16(ammo.get(eid, 0));
                    u[9] = (uint)_u16(ammo.get(eid, 1));
                    u[10] = (uint)_u16(mag.get(eid, 0));
                    u[11] = (uint)_u16(mag.get(eid, 1));
                    u[12] = wpn.get(eid, 0);
                    u[13] = wpn.get(eid, 1);
                    // where the crew is looking; `yaw` / `pitch` above are the laid gun
                    F(_f(a, r, "sight_yaw")); F(_f(a, r, "sight_pitch"));
                    // where the crew's *aperture* points, which for a crew is a
                    // different bearing from the gun's head (`Systems/AI/Watch.cs`).
                    // A hull with no crew has no aperture: its eyes are its sight
                    u[14] = (uint)_angle(a.has("gaze") ? _f(a, r, "gaze")
                                                       : _f(a, r, "sight_yaw"));
                }
                break;
            case 1:
                {
                    u[0] = _b(a, r, "etype");
                    u[1] = _b(a, r, "faction");
                    u[2] = owner_of(a, r);
                    u[3] = flags_of(a, r, shared_unit(world, viewer, a, r, eid));
                    u[4] = _tid(_i(a, r, "target"));
                    F(_f(a, r, "pos", 0)); F(_f(a, r, "pos", 1)); F(_f(a, r, "pos", 2));
                    F(_f(a, r, "yaw")); F(_f(a, r, "pitch")); F(_f(a, r, "turret_yaw"));
                    F(_f(a, r, "vel", 0)); F(_f(a, r, "vel", 1)); F(_f(a, r, "vel", 2));
                    u[5] = (uint)_u16(_f(a, r, "hp"));
                    u[6] = (uint)_angle(a.has("gaze") ? _f(a, r, "gaze")
                                                      : _f(a, r, "turret_yaw"));
                }
                break;
            case 2:
                {
                    u[0] = _b(a, r, "etype");
                    u[1] = _b(a, r, "faction");
                    F(_f(a, r, "pos", 0)); F(_f(a, r, "pos", 1)); F(_f(a, r, "pos", 2));
                    F(_f(a, r, "yaw")); F(_f(a, r, "pitch")); F(_f(a, r, "turret_yaw"));
                    u[2] = (uint)_u16(_f(a, r, "hp"));
                }
                break;
            case 3:
                {
                    u[0] = _b(a, r, "etype");
                    u[1] = _b(a, r, "faction");
                    u[2] = flags_of(a, r);          // bits 4-5: what the hulk was
                    F(_f(a, r, "pos", 0)); F(_f(a, r, "pos", 1)); F(_f(a, r, "pos", 2));
                    F(_f(a, r, "yaw")); F(_f(a, r, "leg_yaw"));   // a mech hulk keeps its feet
                }
                break;
            default:
                {
                    u[0] = _b(a, r, "etype");
                    u[1] = _b(a, r, "faction");
                    F(_f(a, r, "pos", 0)); F(_f(a, r, "pos", 1)); F(_f(a, r, "pos", 2));
                    F(_f(a, r, "yaw"));
                }
                break;
        }
    }
    private static void _gather_mech(World w, int eid, int viewer, float[] f, uint[] u)
        => _gather_unit(w, eid, viewer, 0, f, u);
    private static void _gather_vehicle(World w, int eid, int viewer, float[] f, uint[] u)
        => _gather_unit(w, eid, viewer, 1, f, u);
    private static void _gather_base(World w, int eid, int viewer, float[] f, uint[] u)
        => _gather_unit(w, eid, viewer, 2, f, u);
    private static void _gather_struct(World w, int eid, int viewer, float[] f, uint[] u)
        => _gather_unit(w, eid, viewer, 3, f, u);
    private static void _gather_soft(World w, int eid, int viewer, float[] f, uint[] u)
        => _gather_unit(w, eid, viewer, 4, f, u);

    // ------------------------------------------------------------------
    // meta
    // ------------------------------------------------------------------
    /// <summary>`round(x, n)` - banker's rounding, which is what Python's
    /// `round` does for a float, so a value that lands on a .5 down the last
    /// digit rounds the same way on both servers.</summary>
    /// <summary>One round's bank in a signed byte, from its attitude and the direction
    /// it is flying (`Systems/Flights/Body.cs::bank_of`).</summary>
    private static byte _bank_byte(Archetype a, int r)
    {
        var vhat = new Vec3(_f(a, r, "vel", 0), _f(a, r, "vel", 1), _f(a, r, "vel", 2)).unit;
        int steps = (int)MathF.Round(Flights.bank_of(Quat.at(a.f("attitude"), r), vhat)
                                     * BANK_STEPS);
        return (byte)(sbyte)Math.Clamp(steps, -127, 127);
    }

    private static float _r(float v, int digits) => MathF.Round(v, digits);
    private static int _iround(float v) => (int)MathF.Round(v);
    private static float _num(object? v) => v switch
    {
        float f => f,
        int i => i,
        long l => l,
        double d => (float)d,
        _ => 0f,
    };

    /// <summary>One arm as the rearm panel needs it: hardware, rounds, and its hp.</summary>
    public static Dictionary<string, object?> _arm_meta(World world, Player pl, int arm)
    {
        var s = Shop.arm_state(world, pl, arm);
        return new Dictionary<string, object?>
        {
            ["wid"] = s["wid"],
            ["hp"] = _iround(_num(s["hp"])),
            ["hpmax"] = _iround(_num(s["hpmax"])),
            ["mag"] = s["mag"],
            ["reserve"] = s["reserve"],
        };
    }

    /// <summary>What the last meta frame told this pilot about the towns.  The bar
    /// of a town under attack is the list's only moving part; the places, the names
    /// and (most frames) the owners are still.</summary>
    public sealed class MetaMemo
    {
        public bool primed;
        public int[] owner = Array.Empty<int>();
        public float[] progress = Array.Empty<float>();
    }

    public static Dictionary<string, object?> meta_payload(World world, Player pl,
                                                           MetaMemo? memo = null)
    {
        var e = world.ecs;
        bool mech_ok = e.is_alive(pl.mech);
        int[] hp = { 0, 0, 0, 0 };
        if (mech_ok)
        {
            var cols = hp_columns(world, new[] { pl.mech });
            for (int c = 0; c < 4; c++) hp[c] = cols[c];
        }
        // the job at the wrench, for the progress bar at the bottom of the screen
        object? work = null;
        if (mech_ok && pl.work is not null)
        {
            work = new Dictionary<string, object?>
            {
                ["t"] = _r(MathF.Max(0f, e.fv("work_remaining_time")[pl.mech]), 2),
                ["total"] = _r(pl.work_total, 2),
                ["label"] = Shop.work_label(pl.work),
            };
        }
        var players = new List<object?>(world.players.Count);
        foreach (var p in world.players.Values)
            players.Add(new Dictionary<string, object?>
            {
                ["id"] = p.pid, ["name"] = p.name, ["faction"] = p.faction,
                ["kills"] = p.kills, ["deaths"] = p.deaths,
                ["money"] = _iround(p.money), ["alive"] = p.mech >= 0,
            });
        // the designator's channels: every lock the machine is holding, which is
        // what the reticle marks one by one (`Systems/Locking.cs`)
        var locks = new List<object?>(Defs.BEAM_CHANNELS);
        if (mech_ok && e.has(pl.mech, "beam_tgt"))
        {
            var tgt = e.iv("beam_tgt");
            for (int ch = 0; ch < Defs.BEAM_CHANNELS; ch++)
            {
                int tid = tgt.get(pl.mech, ch);
                if (tid < 0 || !e.is_alive(tid)) continue;
                locks.Add(new Dictionary<string, object?>
                {
                    ["id"] = tid,
                    ["ch"] = ch,
                });
            }
        }
        // who has a laser on this hull: one question, asked of every laser an enemy
        // machine emits - the four it steers at the hulls it holds and the one down
        // its sight - in `Systems/Beams.cs::painting`.  A laser is light, so a beam a
        // ridge, a stand of trees or a screen has cut says nothing, and a machine is
        // one mark however many of its lines are on this hull.
        var lasers = new List<object?>(Defs.BEAM_CHANNELS);
        if (mech_ok)
        {
            var ids = new List<int>(Defs.BEAM_CHANNELS);
            Beams.painting(world, pl.mech, ids);
            Beams.hull_sphere(world, pl.mech, out var at, out _);
            foreach (int did in ids)
            {
                // the laser's aperture is the sight head it comes out of
                var from = Weapons.aim_of(world, did).origin;
                lasers.Add(new Dictionary<string, object?>
                {
                    ["id"] = did,
                    ["x"] = _r(from.x, 1), ["z"] = _r(from.z, 1),
                    ["dist"] = _r(MathUtil.dist(from, at), 1),
                });
            }
        }
        // The town list is the largest thing in a meta frame and almost the stillest:
        // a place and a name never change, an owner changes when a town falls, and
        // only a town being fought over moves its bar.  So the frame carries the
        // changes, indexed by the town's place in the init payload's own list, and
        // the client merges them into what it already has.
        var towns = new List<object?>();
        memo ??= new MetaMemo();
        if (memo.owner.Length != world.towns.Count)
        {
            memo.owner = new int[world.towns.Count];
            memo.progress = new float[world.towns.Count];
            memo.primed = false;
        }
        for (int i = 0; i < world.towns.Count; i++)
        {
            var t = world.towns[i];
            float prog = _r(t.progress, 2);
            if (memo.primed && memo.owner[i] == t.owner && memo.progress[i] == prog) continue;
            memo.owner[i] = t.owner;
            memo.progress[i] = prog;
            towns.Add(new Dictionary<string, object?>
            {
                ["i"] = i, ["owner"] = t.owner, ["progress"] = prog,
            });
        }
        memo.primed = true;
        return new Dictionary<string, object?>
        {
            ["t"] = "meta",
            ["pid"] = pl.pid,
            ["mech"] = mech_ok ? pl.mech : -1,
            ["faction"] = pl.faction,
            ["money"] = _iround(pl.money),
            ["kills"] = pl.kills,
            ["deaths"] = pl.deaths,
            ["score"] = pl.score,
            ["respawn"] = _r(MathF.Max(0f, pl.respawn), 2),
            ["god"] = pl.god,
            ["hp"] = hp,
            // the lock a trigger pull would take, and the whole set behind it
            ["lock_target"] = pl.lock_target,
            ["locks"] = locks,
            // the machines whose laser is on this hull, and where each one is
            ["lasers"] = lasers,
            ["smoke"] = pl.smoke_charges,
            ["arms"] = new object?[] { _arm_meta(world, pl, 0), _arm_meta(world, pl, 1) },
            ["work"] = work,
            ["smoke_cd"] = _r(MathF.Max(0f, pl.smoke_cd), 1),
            ["wave"] = world.wave,
            ["time"] = _r(world.time, 1),
            ["winner"] = world.winner,
            ["end_timer"] = _r(MathF.Max(0f, world.end_timer), 1),
            ["players"] = players,
            ["towns"] = towns,
        };
    }

    // ------------------------------------------------------------------
    // sound: the events whose wavefront still arrives loud enough to be heard
    // ------------------------------------------------------------------
    // The cues that are carried by the air.  Everything else on the event list
    // is a message or a light (a kill, a capture, the rearm label, new tiles)
    // and is not gated by distance.
    public static readonly string[] SOUND_KINDS = { "shot", "boom" };

    /// <summary>How loud this event is at its own muzzle, or null if it makes
    /// no sound at all.</summary>
    public static float? _source_level(Dictionary<string, object?> ev)
    {
        if (!ev.TryGetValue("k", out var kv) || kv is not string k) return null;
        if (k != "shot" && k != "boom") return null;
        if (k == "shot") return Defs.SOUND_LEVEL["shot"];
        if (_truthy(ev, "blast")) return Defs.SOUND_LEVEL["blast"];
        return _truthy(ev, "big") ? Defs.SOUND_LEVEL["big"] : Defs.SOUND_LEVEL["boom"];
    }

    /// <summary>Python's truthiness for a value that came out of an event dict
    /// (`blast=1`, `big=0`, an absent key).</summary>
    private static bool _truthy(Dictionary<string, object?> ev, string key)
    {
        if (!ev.TryGetValue(key, out var v) || v is null) return false;
        return v switch
        {
            bool b => b,
            int i => i != 0,
            long l => l != 0,
            float f => f != 0f,
            double d => d != 0d,
            string s => s.Length > 0,
            _ => true,
        };
    }

    /// <summary>The events whose wavefront still arrives loud enough to be heard.
    ///
    /// `ear` is the pilot's mech *now*, not where it will be when the wavefront
    /// gets there: at 8 km the curve is nearly flat (~3 % per km), so a hull
    /// that covered another 300 m in the meantime hears a level within a few
    /// per cent.  `null` (no mech, no ear) drops every sound but keeps every
    /// message.</summary>
    public static List<Dictionary<string, object?>> hearable(
        List<Dictionary<string, object?>> events, (float x, float y, float z)? ear)
    {
        if (events.Count == 0) return events;
        float reach = Defs.SOUND_SPEED * Defs.SOUND_TTL;    // nobody could still hear it
        var outv = new List<Dictionary<string, object?>>(events.Count);
        foreach (var ev in events)
        {
            float? level = _source_level(ev);
            if (level is null)
            {
                outv.Add(ev);
                continue;
            }
            if (ear is null) continue;
            float dx = _num(ev.GetValueOrDefault("x")) - ear.Value.x;
            float dy = _num(ev.GetValueOrDefault("y")) - ear.Value.y;
            float dz = _num(ev.GetValueOrDefault("z")) - ear.Value.z;
            float dist = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
            if (dist <= reach && Defs.sound_gain(dist, level.Value) > Defs.SOUND_FLOOR)
                outv.Add(ev);
        }
        return outv;
    }
}
