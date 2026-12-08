// End to end: the frame the server writes, read back by the client's own decoder.
//
//   ./dotnet.sh run -- --check wire --minutes 1 --dump tests/cases/wire.json
//
// A snapshot is priced by `--check net` and justified by reading it; neither says
// whether the *numbers* that come out the far end are the numbers that went in.
// So this check captures one pilot's frames and, beside each one, the truth every
// row was written from: the same `Block.gather` the encoder calls, read again out
// of the world after the frame is built.  `tests/frontend/net/wire.test.mjs`
// decodes the bytes with `frontend/src/net/view.js` - the code the game ships -
// and compares field by field, in each class's own table order.
//
// The capture window is deliberately the worst one the wire has: the pilot holds
// his trigger while a flight of loitering munitions circles beside him.  A
// 1080 m/s bullet crosses 72 m between two snapshots and a 41.7 m/s munition
// crosses 2.8 m, and both rows are in one block, behind one scale per column.

using Mech.Server;

namespace Mech.Server.Harness;

public static class WireCheck
{
    /// <summary>Snapshot frames written to the dump: the first one is all key
    /// rows by construction, so a few are enough to exercise both row shapes and
    /// the residual chain between them (errors that would accumulate show up in
    /// the last frames, not the first).</summary>
    private const int CAPTURE_FRAMES = 8;

    public static int run(int minutes, string dump, int seed = 11)
    {
        const float dt = 1f / 30f;
        var world = new World(seed, "battle");
        var pl = Check.Pilot(world, "PILOT");
        var view = new Netcode.SnapshotView();
        int ticks = (int)(minutes * 60f / dt);
        for (int t = 0; t < ticks; t++)
        {
            Check.drive(world, pl, t);
            world.update(dt);
            world.events.Clear();
        }
        Console.WriteLine($"world: {world.terrain.w}x{world.terrain.d} tiles, "
                          + $"{world.towns.Count} towns, pilot {pl.name} "
                          + $"({(pl.mech >= 0 ? "alive" : "no hull")})");
        _launch_drones(world, pl);
        _launch_bullets(world, pl);

        var frames = new List<object?>(CAPTURE_FRAMES);
        for (int t = 0; t < CAPTURE_FRAMES * Server.SNAP_EVERY * 2; t++)
        {
            Check.drive(world, pl, ticks + t);
            world.update(dt);
            world.events.Clear();
            if (world.tick % Server.SNAP_EVERY != 0) continue;
            view.at(world, pl);
            byte[]? contacts = world.tick % Netcode.CONTACT_EVERY == 0
                ? Netcode.contacts_bytes(world) : null;
            var snap = Netcode.snapshot_bytes(world, view, contacts);
            frames.Add(_frame(world, view, snap));
            Console.WriteLine($"tick {world.tick,6}  frame {snap.Length,5} B  "
                              + $"pos scale: rounds {view.rounds.scale[0]:0.00000} m/step, "
                              + $"mechs {view.units[0].scale[0]:0.00000} m/step, "
                              + $"apcs {view.units[1].scale[0]:0.00000} m/step");
            if (frames.Count == CAPTURE_FRAMES) break;
        }

        var payload = new Dictionary<string, object?>
        {
            ["note"] = "One pilot's snapshots and the world values behind every row "
                       + "(`Harness/WireCheck.cs`).  Regenerate with "
                       + "`./dotnet.sh run -- --check wire --minutes N --dump tests/cases/wire.json`.",
            ["seed"] = seed,
            ["tick_hz"] = Server.TPS,
            ["snap_every"] = Server.SNAP_EVERY,
            ["classes"] = _tables(),
            ["rounds"] = _table("round", Netcode.ROUND_FIELDS),
            ["frames"] = frames,
        };
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(dump))!);
        File.WriteAllBytes(dump, Server.json(payload));
        Console.WriteLine($"{frames.Count} frames -> {dump} "
                          + $"({new FileInfo(dump).Length / 1024} kB)");
        world.ecs.validate();
        return 0;
    }

    /// <summary>A burst of tracers in the air beside the pilot: the fast end of the
    /// round block's speed range, 1080 m/s, i.e. 72 m between two snapshots.  They
    /// are spawned here rather than fired by the pilot because a gun fired from
    /// inside the spawn area bursts on the infantry standing under it (the
    /// autocannon's proximity fuse) within a tick of leaving the muzzle.</summary>
    private static void _launch_bullets(World world, Player pl)
    {
        var wd = Defs.WEAPONS[Defs.WID_AC30];
        float hx, hz;
        if (pl.mech >= 0)
        {
            var p = world.ecs.fv("pos").get3(pl.mech);
            hx = p.x; hz = p.z;
        }
        else
        {
            (hx, hz) = world.terrain.bases[pl.faction];
        }
        for (int k = 0; k < 6; k++)
        {
            float ax = hx + 300f + k * 60f, az = hz + 300f;
            var at = new Vec3(ax, world.terrain.height_at(ax, az) + 40f, az);
            Check.Round(world, -1, pl.faction, Defs.WID_AC30, Defs.PROJ_BULLET, at,
                        new Vec3(wd.vel, 0f, 0f), 3f, -1);
        }
    }

    /// <summary>A flight of loitering munitions near the pilot: the slow end of
    /// the round block's speed range, and the one a pilot actually watches.</summary>
    private static void _launch_drones(World world, Player pl)
    {
        var wd = Defs.WEAPONS[Defs.WID_LOITER];
        float hx, hz;
        if (pl.mech >= 0)
        {
            var p = world.ecs.fv("pos").get3(pl.mech);
            hx = p.x; hz = p.z;
        }
        else
        {
            (hx, hz) = world.terrain.bases[pl.faction];
        }
        for (int k = 0; k < 3; k++)
        {
            float ax = hx + 250f, az = hz + (k - 1) * 180f;
            var at = new Vec3(ax, world.terrain.height_at(ax, az) + Defs.DRONE_AGL, az);
            var orbit = new Vec3(hx + 900f, 0f, hz);
            Check.Round(world, -1, pl.faction, Defs.WID_LOITER, Defs.PROJ_DRONE, at,
                        new Vec3(Defs.DRONE_CRUISE, 0f, 0f), wd.life, -1, orbit: orbit);
        }
    }

    private static object _frame(World world, Netcode.SnapshotView view, byte[] snap)
    {
        int at = Netcode.HEADER;
        var units = new List<object?>(Netcode.ROWS);
        var ids = new List<int>();
        for (int c = 0; c < Netcode.ROWS; c++)
        {
            int n = BitConverter.ToUInt16(snap, Netcode.CLOCK + c * 2);
            ids.Clear();
            at = view.units[c].walk(snap, at, n, ids);
            units.Add(_truth(world, view, view.units[c], ids));
        }
        int npr = BitConverter.ToUInt16(snap, Netcode.CLOCK + 10);
        ids.Clear();
        at = view.rounds.walk(snap, at, npr, ids);
        var rounds = _truth(world, view, view.rounds, ids);
        return new Dictionary<string, object?>
        {
            ["tick"] = world.tick,
            ["snap"] = Convert.ToBase64String(snap),
            ["units"] = units,
            ["rounds"] = rounds,
        };
    }

    /// <summary>The world's own values for the rows a frame just carried, gathered
    /// through the same delegate the encoder read them with - so the dump says what
    /// the frame was *made of*, not what the client is expected to reconstruct.</summary>
    private static List<object?> _truth(World world, Netcode.SnapshotView view,
                                        RowCodec.Block block, List<int> ids)
    {
        var f = new float[block.fslots];
        var u = new uint[block.uslots];
        var rows = new List<object?>(ids.Count);
        foreach (int eid in ids)
        {
            block.gather(world, eid, view.faction, f, u);
            rows.Add(new Dictionary<string, object?>
            {
                ["id"] = eid,
                ["f"] = (float[])f.Clone(),
                ["u"] = (uint[])u.Clone(),
            });
        }
        return rows;
    }

    private static object _table(string name, RowCodec.Field[] t) =>
        new Dictionary<string, object?>
        {
            ["name"] = name,
            ["fields"] = t.Select(f => new object?[] { f.name, _ty(f.ty), f.n }).ToList(),
        };

    /// <summary>The five unit blocks and the round block, named as the client's
    /// tables name them (`frontend/src/net/rows.js`).</summary>
    private static List<object?> _tables() => new()
    {
        _table("mech", Netcode.MECH_FIELDS),
        _table("apc", Netcode.VEHICLE_FIELDS),
        _table("base", Netcode.BASE_FIELDS),
        _table("wreck", Netcode.STRUCT_FIELDS),
        _table("infantry", Netcode.SOFT_FIELDS),
    };

    /// <summary>The wire types as the client's tables spell them
    /// (`frontend/src/net/rows.js`).</summary>
    private static string _ty(RowCodec.Ty t) => t switch
    {
        RowCodec.Ty.F32 => "f32",
        RowCodec.Ty.U8 => "u8",
        RowCodec.Ty.I8 => "i8",
        RowCodec.Ty.U16 => "u16",
        _ => "u32",
    };
}
