// ASP.NET Core host: static client, websocket game loop.
//
// Ported from `backend/server/main.py`.  Three pieces, the same three the Python
// file has:
//
//   * the routes      `GET /` (the built client), `/static/*` (the same
//                     `backend/assets` directory the Python server serves, so a
//                     frontend rebuild needs no restart), `GET /ws`
//   * the game loop   a hosted background service on a fixed 30 Hz step: update
//                     the world, send a snapshot every `SNAP_EVERY` ticks, the
//                     fx events every tick, a meta payload every `META_EVERY`
//   * the console     every message `ws_endpoint` in main.py answers, with the
//                     same semantics and the same `info` strings
//
// Nothing here ever blocks the tick on a socket: a connection has an outbound
// queue of 24 frames and a writer task of its own, and a client that falls
// behind simply loses frames (`Client.dropped`).
//
// One thing Python does not need and this does: `_wlock`.  asyncio runs the loop
// and the message handlers on one thread, so a message lands either before or
// after a whole tick and never inside one; here the handlers are Kestrel
// threads, so they take the same lock the tick holds.  A handler waits at most
// one tick (33 ms) and it is never the loop that waits.

using System.Diagnostics;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http.Features;

namespace Mech.Server;

/// <summary>
/// Per connection outbound queue.
///
/// Sends are decoupled from the simulation loop: a slow or half dead socket can
/// never stall the 30 Hz tick for everybody else, frames are simply dropped when
/// the socket falls behind.
/// </summary>
public sealed class Client
{
    public WebSocket ws;
    public int pid;
    public int dropped;
    // this pilot's interest sphere: the tier table is per eye, so his snapshot
    // is built for him alone (`Netcode.SnapshotView`)
    public readonly Netcode.SnapshotView view = new();
    // --- the frame clock -------------------------------------------------
    // **One binary frame every tick, always.**  A snapshot on every second
    // tick, and the 16 B clock block on all the others - so the client's sense
    // of the server's clock (and the round trip it measures on `echo`) never
    // depends on whether a snapshot happened to go out.
    //
    // While a pilot is *held* he gets the clock block only: a jammed link cannot
    // use a lower frame rate, because every frame queued in front of the
    // picture is one more it has to crawl through.  Nothing built is ever
    // discarded - a "lost" snapshot is one that was never built.
    //
    // Congestion is **queueing, not distance**: `behind` is how many ticks old
    // the newest frame this pilot has seen is, and what matters is how far that
    // is above the *floor* of the same measurement on his own path - a player
    // 200 ms away on a clean line is not congested, the same player with 400 ms
    // of queue in front of him is.  `floor` falls instantly and rises slowly,
    // so it tracks the path and forgets a bad minute.  That measurement needs a
    // report to be about, and the report is his own `st`: a pilot who has
    // stopped talking is held on the silence, and a hold that outlasts the
    // patience drops the report rather than the pilot.
    public int ack = -1;            // newest tick this pilot has *seen* (`st`)
    public int echo = -1;           // the ack to send back on the next frame
    public bool held;               // congested: clock blocks only
    public int holds;               // clock blocks sent while held
    public int behind;              // ticks between his newest seen frame and now
    public float floor_ms = 1e9f;   // the best `behind` this path has shown, ms
    public int held_ticks;          // how long he has been held: the floor's rise, the patience
    public long heard;              // Stopwatch timestamp of his last message
    public int due;                 // snapshots this second should have gone out
    public int skipped;             // ... and did not (held)
    public int loss_x10000;         // the last closed second, in 0.01 %
    private static readonly ILogger log = MechLog.get("mech.main");

    // thresholds are *times*, turned into ticks once here, so a different tick
    // rate cannot silently change what "400 ms behind" means
    public const float TARGET_HZ = 30f;
    public const float HOLD_SLACK_MS = 200f;    // loose: we have players an ocean away
    public const float HOLD_PCT = 0.75f;        // ... and three quarters above their own floor
    public const float FLOOR_RISE_MS_S = 2f;    // how fast the floor forgets a bad path
    public const float FLOOR_RISE_HELD_MS_S = 20f;  // ... and how fast it lets a held one out
    public const float HELD_PATIENCE_S = 10f;   // a hold older than this is let out
    public const float MAX_FLOOR_MS = 2000f;    // no path we serve is slower than this
    public const double HEARTBEAT_TIMEOUT = 0.4; // s of silence = congested
    public const int WINDOW = (int)TARGET_HZ;    // ticks in the loss window (1 s)

    /// <summary>Read the clock off the pilot's heartbeat: how far behind he is,
    /// what the floor of his path is, and whether he is congested.  Called for
    /// every tick (the ping is a frame too), so recovery is a tick away.</summary>
    public void observe(int tick)
    {
        double silent = System.Diagnostics.Stopwatch.GetElapsedTime(heard).TotalSeconds;
        if (ack < 0)
        {
            // he has not reported a tick yet, so there is no *distance* to judge
            // - only silence can hold him, and a client that never reports one
            // (an old client, `st` absent) is never held while it talks.  The
            // silence still has a clock: one picture per patience, so a link
            // that has stopped talking under a live socket is not frozen for
            // good either.
            behind = 0;
            if (!held)
            {
                held = silent > HEARTBEAT_TIMEOUT;
                held_ticks = 0;
                if (held)
                    log.LogDebug($"pid {pid} held: no report to read, silent {silent:0.00}s");
            }
            else if (silent <= HEARTBEAT_TIMEOUT)
            {
                resume("(talking again, nothing to judge by)");
            }
            else
            {
                held_ticks += 1;
                if (held_ticks > (int)(HELD_PATIENCE_S * TARGET_HZ) && q.Reader.Count == 0)
                    resume("(silent for the patience: one picture out)");
            }
            return;
        }
        behind = tick - ack;
        float behind_ms = behind * (1000f / TARGET_HZ);
        // the floor falls instantly (always take the better sample) and rises at
        // a crawl, so the picture of "this path" is the best it has been lately
        // rather than a standing queue being mistaken for the path
        float rise = held_ticks > (int)(HELD_PATIENCE_S * TARGET_HZ)
            ? FLOOR_RISE_HELD_MS_S : FLOOR_RISE_MS_S;
        // a floor is a path, and no path we serve is slower than this: the cap
        // keeps one bogus sample from blinding the detector
        floor_ms = MathF.Min(MathF.Min(behind_ms, MAX_FLOOR_MS), floor_ms + rise / TARGET_HZ);
        if (floor_ms < 0f) floor_ms = 0f;
        float slack = MathF.Max(HOLD_SLACK_MS, floor_ms * HOLD_PCT);
        float extra = behind_ms - floor_ms;
        bool quiet = silent > HEARTBEAT_TIMEOUT;
        if (!held && (quiet || extra >= slack))
        {
            held = true;
            held_ticks = 0;
            log.LogDebug($"pid {pid} held: {behind_ms:0} ms behind (floor {floor_ms:0}, "
                         + $"slack {slack:0}), silent {silent:0.00}s");
        }
        else if (held)
        {
            held_ticks += 1;
            // The exit reads the same two kinds of evidence the entry did.  He is
            // talking, so `st` is a fresh report of what he has seen, and that
            // report sits inside the slack with nothing queued behind the
            // picture: he has caught up.
            bool talking = !quiet && extra <= slack / 2 && q.Reader.Count == 0;
            bool spent = held_ticks > (int)(HELD_PATIENCE_S * TARGET_HZ)
                         && q.Reader.Count == 0;
            if (talking)
            {
                resume($"({behind_ms:0} ms behind, floor {floor_ms:0})");
            }
            else if (spent)
            {
                // A hold rests on the report in `st`, and a hold this old rests
                // on one this stale: `ack` is where he stopped talking, so the
                // distance counts his silence, outruns any floor, and the exit
                // test above can never come true again.  Forget the report -
                // from here he is judged like a client that has never sent one,
                // by silence alone - so a pilot whose input path died under a
                // live socket gets his picture back.  The hole is what the next
                // word he says is for.
                ack = -1;
                behind = 0;
                floor_ms = MathF.Min(behind_ms, MAX_FLOOR_MS);
                resume($"(report dropped: {behind_ms:0} ms behind)");
            }
        }
    }

    /// <summary>Out of the hold: back to a snapshot every second tick, and the
    /// patience counts from here again.</summary>
    private void resume(string why)
    {
        held = false;
        held_ticks = 0;
        log.LogDebug($"pid {pid} resumed after {holds} clock blocks {why}");
    }

    /// <summary>Close the one-second loss window: what should have been sent
    /// against what was.  A held pilot reads 100 %.</summary>
    public void close_window()
    {
        loss_x10000 = due > 0 ? Math.Min(10000, 10000 * skipped / due) : 0;
        due = 0;
        skipped = 0;
    }

    // 24 frames is under a second of snapshots+meta: a client that cannot take
    // that many has a socket that is not coming back
    private readonly Channel<(string kind, byte[] data)> q;

    public readonly int born_tick;   // the world clock when he connected
    /// <summary>What has already been put in this pilot's meta frames (the towns).</summary>
    public readonly Netcode.MetaMemo meta = new();

    public Client(WebSocket ws, int pid, int born_tick)
    {
        this.ws = ws;
        this.pid = pid;
        this.born_tick = born_tick;
        heard = System.Diagnostics.Stopwatch.GetTimestamp();
        // `FullMode.Wait` + `TryWrite` is Python's `put_nowait`: a full queue
        // refuses the frame (-> `dropped`) instead of blocking the caller
        q = Channel.CreateBounded<(string kind, byte[] data)>(new BoundedChannelOptions(24)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false,
        });
    }

    /// <summary>Queue a frame for the writer thread.  A full queue refuses it - the
    /// tick goes on for everybody else - and says so, which is how a snapshot the
    /// pilot never saw is kept out of his baseline (`View.rounds.resync`).</summary>
    public bool offer(string kind, byte[] data)
    {
        if (q.Writer.TryWrite((kind, data))) return true;
        dropped += 1;
        return false;
    }

    public async Task writer(CancellationToken ct)
    {
        try
        {
            while (await q.Reader.WaitToReadAsync(ct))
                while (q.Reader.TryRead(out var item))
                    await ws.SendAsync(item.data,
                        item.kind == "b" ? WebSocketMessageType.Binary : WebSocketMessageType.Text,
                        true, ct);
        }
        catch
        {
            // a dead socket: the reader loop notices and tears the connection down
        }
    }
}

/// <summary>The tick loop, hosted so ASP.NET Core owns its lifetime.</summary>
public sealed class GameLoop : BackgroundService
{
    protected override Task ExecuteAsync(CancellationToken stoppingToken) =>
        Server.game_loop(stoppingToken);
}

/// <summary>A console logger in Python's shape:
/// `2026-01-01 12:00:00,123 INFO mech.smoke: re-locked on hull 42` - so a
/// `tail -f` on the log file reads the same as it does for the Python server.</summary>
public sealed class LineLoggerProvider : ILoggerProvider
{
    private readonly LogLevel min;
    public LineLoggerProvider(LogLevel min) { this.min = min; }

    public ILogger CreateLogger(string category) => new LineLogger(category, min);
    public void Dispose() { }

    private sealed class LineLogger : ILogger
    {
        private readonly string category;
        private readonly LogLevel min;

        public LineLogger(string category, LogLevel min)
        {
            this.category = category;
            this.min = min;
        }

        // uvicorn's own lines have no equivalent here, and Kestrel's are noise
        public bool IsEnabled(LogLevel level) =>
            level >= min && level != LogLevel.None
            && !category.StartsWith("Microsoft", StringComparison.Ordinal);

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex,
                               Func<TState, Exception?, string> fmt)
        {
            if (!IsEnabled(level)) return;
            var msg = fmt(state, ex);
            if (ex is not null) msg += Environment.NewLine + ex;
            Console.Out.WriteLine(
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss,fff} {name(level)} {category}: {msg}");
        }

        private static string name(LogLevel l) => l switch
        {
            LogLevel.Trace or LogLevel.Debug => "DEBUG",
            LogLevel.Information => "INFO",
            LogLevel.Warning => "WARNING",
            _ => "ERROR",
        };
    }
}

public static class Server
{
    public static string MODE = "battle";
    public static World world = null!;
    public static readonly Dictionary<int, Client> CONNECTIONS = new();
    public static Dictionary<string, object?> STATIC = null!;
    public static string ASSETS = "";

    public const float TICK_DT = 1f / 30f;
    public const int SNAP_EVERY = 2;        // 15 Hz snapshots
    public const int META_EVERY = 3;        // 10 Hz meta
    public const int IDLE_SLEEP_MS = 100;   // how often an empty server looks for a connection
    // how long `GET /events/kills` stays quiet before it says it is alive: a kill
    // is minutes apart on a quiet field, and a proxy drops an idle connection
    public const int HEARTBEAT_S = 15;
    // how often the loop writes its throughput and census line (`perf_stats`)
    public const int PERF_S = 60;
    // the tick rate the loop actually achieves, averaged over the last second:
    // what the HUD's `TPS` reads.  `TPS_X100` is the wire's form (3000 = 30.00)
    public static float TPS = 30f;
    public static int TPS_X100 = 3000;

    /// <summary>This minute's tick overruns: how many ticks took longer than the
    /// 1/30 s they had, and the longest one.  `TPS` is a one-second average and hides
    /// both - a second of twenty-eight ticks and a single 300 ms stall read the same
    /// on it, and they are different problems (GC or a burst of work against a client
    /// that cannot take what is being sent).  With the tick lock held.</summary>
    private static int _late;
    private static double _worstMs;
    /// <summary>Frames the clients' queues refused this minute: a socket that is not
    /// draining, which costs that client's picture and no one else's tick.</summary>
    private static int _droppedLast;

    // ---- per-system cost, for `MECH_PROF=1` ---------------------------------
    // The tick's own total says it is too slow; it cannot say where.  Every entry
    // of `world.systems` is a delegate, so turning one into a timed one is a wrap
    // and nothing else: the measured cost is the real one, and with the switch off
    // this whole block is dead (`world.systems` keeps its own list).
    private static readonly bool PROF =
        Environment.GetEnvironmentVariable("MECH_PROF") == "1";
    private static string[] _sysNames = Array.Empty<string>();
    private static double[] _sysMs = Array.Empty<double>();
    private static long[] _sysN = Array.Empty<long>();

    /// <summary>Wrap every system with a timer, once, before the loop starts.</summary>
    private static void prof_wrap()
    {
        if (!PROF) return;
        var inner = world.systems;
        var names = new List<string>(inner.Count);
        var ms = new double[inner.Count];
        var n = new long[inner.Count];
        var wrapped = new List<Action<World, float>>(inner.Count);
        for (int k = 0; k < inner.Count; k++)
        {
            int slot = k;
            var f = inner[k];
            names.Add(f.Method.DeclaringType?.Name + "." + f.Method.Name);
            wrapped.Add((w, dt) =>
            {
                long t0 = Stopwatch.GetTimestamp();
                f(w, dt);
                ms[slot] += (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                n[slot] += 1;
            });
        }
        world.systems = wrapped;
        _sysNames = names.ToArray();
        _sysMs = ms;
        _sysN = n;
    }

    /// <summary>The eight systems that cost the most this minute, ms per tick.
    /// Printed under the `Perf stats` line and then reset.</summary>
    private static void prof_report()
    {
        if (!PROF || _sysNames.Length == 0) return;
        long ticks = Math.Max(_sysN.Max(), 1);
        var order = Enumerable.Range(0, _sysNames.Length)
                              .OrderByDescending(i => _sysMs[i]).Take(8);
        var parts = new List<string>();
        foreach (int i in order)
            parts.Add($"{_sysNames[i]} {_sysMs[i] / ticks:0.00}");
        log.LogInformation("  cost ms/tick: " + string.Join(", ", parts));
        Array.Clear(_sysMs);
        Array.Clear(_sysN);
    }

    public static readonly bool DEBUG = Environment.GetEnvironmentVariable("MECH_DEBUG") == "1";
    // An empty server is a paused server: with nobody on the wire there is
    // nothing to simulate and no one to simulate it for.  `MECH_DEBUG=1` keeps
    // the loop running with no connections, because that is the run a script or
    // a console session inspects from the outside.
    public static readonly bool PAUSE_WHEN_EMPTY = !DEBUG;

    private static ILogger? _log;
    private static ILogger log => _log ??= MechLog.get("mech.main");

    // the tick, the world and the connection table: see the header comment
    private static readonly object _wlock = new();

    // ------------------------------------------------------------------
    // startup
    // ------------------------------------------------------------------
    /// <summary>Build the world and the payload everybody gets once.
    ///
    /// Python does this at import time, before uvicorn opens the socket, which
    /// is why `Program.cs` calls it before `app.Run()` - a joining browser must
    /// never see a half-built world.</summary>
    public static void init()
    {
        var env_mode = Environment.GetEnvironmentVariable("MECH_MODE");
        MODE = !string.IsNullOrEmpty(env_mode) ? env_mode
             : Environment.GetEnvironmentVariable("MECH_RANGE") == "1" ? "range" : "battle";
        var t0 = Stopwatch.GetTimestamp();
        world = new World(mode: MODE);
        prof_wrap();
        log.LogInformation($"world built: {MODE} map {world.terrain.w}x{world.terrain.d} tiles, " +
                           $"{world.towns.Count} towns, {world.lanes.Count} lanes");
        STATIC = Netcode.static_payload(world);
        log.LogInformation($"init payload {JsonSerializer.SerializeToUtf8Bytes(STATIC, Defs.WIRE_JSON).Length} B " +
                           $"in {Stopwatch.GetElapsedTime(t0).TotalMilliseconds:0} ms");
    }

    /// <summary>The client build: `<root>/assets`, filled by `npm run build`
    /// (`./dev.sh build`).  The server is started from the repo root or from
    /// `bin/...`, so the directory is found by walking up to it.</summary>
    public static string find_assets()
    {
        var env = Environment.GetEnvironmentVariable("MECH_ASSETS");
        if (!string.IsNullOrEmpty(env) && Directory.Exists(env)) return Path.GetFullPath(env);
        // the build output lives under `bin/<cfg>/<tfm>/`, so the repo root is a
        // few parents up whichever way the project was built
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var cand = Path.Combine(dir.FullName, "assets");
            if (Directory.Exists(cand)) return cand;
        }
        return Path.GetFullPath(Path.Combine(Directory.GetCurrentDirectory(), "assets"));
    }

    public static async Task run(string host, int port)
    {
        // The named loggers (`mech.prox`, `mech.smoke`, ...) are resolved through
        // one factory, and `MECH_LOG_LEVEL` (default INFO) is the one knob that
        // turns the per-round DEBUG lines on - `MECH_DEBUG` is unrelated, it
        // unlocks the development websocket messages.
        var factory = LoggerFactory.Create(b =>
        {
            b.ClearProviders();
            b.SetMinimumLevel(LogLevel.Trace);      // the provider does the gating
            b.AddProvider(new LineLoggerProvider(parse_level(
                Environment.GetEnvironmentVariable("MECH_LOG_LEVEL"))));
        });
        MechLog.factory = factory;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = Array.Empty<string>(),           // our own flags are parsed by Program.cs
        });
        builder.Services.AddSingleton<ILoggerFactory>(factory);   // last registration wins
        builder.WebHost.UseUrls($"http://{host}:{port}");
        builder.Services.AddHostedService<GameLoop>();

        ASSETS = find_assets();
        init();

        var app = builder.Build();
        configure(app);
        Console.Out.WriteLine(
            $"{DateTime.Now:yyyy-MM-dd HH:mm:ss,fff} INFO mech.main: " +
            $"{MODE} mode listening on http://{host}:{port} (assets {ASSETS})");
        await app.RunAsync();
    }

    /// <summary>What `MECH_LOG_LEVEL` asks for.  The checks read the same variable so that a
    /// headless run shows the lines a server would have written to its log.</summary>
    public static LogLevel parse_level(string? s) => (s ?? "INFO").ToUpperInvariant() switch
    {
        "DEBUG" => LogLevel.Debug,
        "WARNING" or "WARN" => LogLevel.Warning,
        "ERROR" or "CRITICAL" => LogLevel.Error,
        _ => LogLevel.Information,
    };

    private static void configure(WebApplication app)
    {
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(30) });

        // Make the browser revalidate the bundle instead of heuristically
        // caching it: a rebuild changes the file but not its URL, and a stale
        // bundle with its own snapshot layout is a broken game.  `no-cache`
        // still allows a 304, so it costs one round trip per file.
        app.Use(async (ctx, next) =>
        {
            var path = ctx.Request.Path.Value ?? "";
            if (path == "/" || path.StartsWith("/static", StringComparison.Ordinal))
                ctx.Response.Headers.CacheControl = "no-cache";
            await next();
        });

        if (Directory.Exists(ASSETS))
            app.UseStaticFiles(new StaticFileOptions
            {
                FileProvider = new PhysicalFileProvider(ASSETS),
                RequestPath = "/static",
                // `.glb` is not in the default table, and an unknown extension
                // is a 404 rather than a download: the client's models are the
                // two lines below (`frontend/models/*.sculta` -> `assets/models`)
                ContentTypeProvider = new Microsoft.AspNetCore.StaticFiles.FileExtensionContentTypeProvider
                {
                    Mappings = { [".glb"] = "model/gltf-binary" },
                },
            });

        app.MapGet("/", () =>
        {
            var f = Path.Combine(ASSETS, "index.html");
            IResult r = File.Exists(f)
                ? Results.File(f, "text/html")
                : Results.Redirect("/static/index.html");
            return r;
        });

        // NOTE: the websocket route stays below the static mount, as in main.py
        app.Map("/ws", (RequestDelegate)ws_endpoint);

        // every kill, for a reader with no browser in it.  The simulation hands the
        // record over through one hook (`KillFeed.publish`), which is the only place
        // this file touches the kill path; the same record is already a line in this
        // terminal, written where it is composed (`KillFeed.line`)
        Systems.KillFeed.on_kill = KillStream.publish;
        app.MapGet("/events/kills", (RequestDelegate)kill_stream_endpoint);
    }

    // ------------------------------------------------------------------
    // the tick
    // ------------------------------------------------------------------
    /// <summary>Where a pilot's ear is, or null while he has no hull to sit in.</summary>
    private static (float x, float y, float z)? _ear(Player? pl)
    {
        if (pl is null || !world.ecs.is_alive(pl.mech)) return null;
        var p = world.ecs.fv("pos").get3(pl.mech);
        return (p.x, p.y, p.z);
    }

    public static void broadcast(int tick)
    {
        if (CONNECTIONS.Count == 0) return;
        bool snap_tick = tick % SNAP_EVERY == 0;
        // The minimap is shared knowledge, so there is one contact list per faction.
        bool contact_tick = tick % Netcode.CONTACT_EVERY == 0;
        byte[]? contacts_red = contact_tick ? Netcode.contacts_bytes(world, Defs.FACTION_RED) : null;
        byte[]? contacts_blue = contact_tick ? Netcode.contacts_bytes(world, Defs.FACTION_BLUE) : null;
        List<Dictionary<string, object?>>? fx = null;
        if (world.events.Count > 0)
        {
            fx = new List<Dictionary<string, object?>>(world.events);
            world.events.Clear();
        }
        // the loss window: one second of "should have / did"
        bool window = tick % Client.WINDOW == 0;
        foreach (var (pid, client) in CONNECTIONS.ToArray())
        {
            if (!world.players.TryGetValue(pid, out var pl)) continue;
            client.observe(tick);
            if (window) client.close_window();
            client.view.echo = client.ack;
            client.view.loss_x10000 = client.loss_x10000;
            // one snapshot per pilot on every second tick - the rows outside his
            // tier are not built at all (measured: 468 -> ~100 kB/s per pilot) -
            // and the 16 B clock block on every other tick
            if (snap_tick)
            {
                client.due += 1;
                if (!client.held)
                {
                    client.view.at(world, pl);
                    byte[]? contacts = pl.faction == Defs.FACTION_RED ? contacts_red : contacts_blue;
                    // a frame that never left the queue was never decoded, so the
                    // rows it was measured against must not become the baseline:
                    // the next frame he does get is all key rows (~`resync`)
                    if (!client.offer("b", Netcode.snapshot_bytes(world, client.view, contacts)))
                        client.view.rounds.resync();
                }
                else
                {
                    client.holds += 1;
                    client.skipped += 1;
                    client.offer("b", Netcode.ping_bytes(tick, client.ack,
                                                        TPS_X100, client.loss_x10000));
                }
            }
            else
            {
                client.offer("b", Netcode.ping_bytes(tick, client.ack,
                                                    TPS_X100, client.loss_x10000));
            }
            // a held pilot gets no sound and no panel either: the whole point is
            // to leave the pipe empty until his heartbeat catches up
            if (client.held) continue;
            if (fx is not null)
            {
                // sound is per ear: a bang nobody could hear is not put on the wire
                var mine = Netcode.hearable(fx, _ear(pl));
                if (mine.Count > 0)
                {
                    // rounds ride as 24 B rows, words as a dictionary
                    byte[]? bin = Netcode.fx_bytes(mine, out var words);
                    if (bin is not null) client.offer("b", bin);
                    if (words.Count > 0)
                        client.offer("t", json(new Dictionary<string, object?>
                        {
                            ["t"] = "fx", ["events"] = words,
                        }));
                }
            }
            if (tick % META_EVERY == 0)
                client.offer("t", json(Netcode.meta_payload(world, pl, client.meta)));
        }
    }

    private static double _tps_t;
    private static int _tps_n;
    private static double _perf_t;

    public static async Task game_loop(CancellationToken ct)
    {
        try
        {
            await Task.Delay(200, ct);
            var sw = Stopwatch.StartNew();
            double next_t = sw.Elapsed.TotalSeconds;
            while (!ct.IsCancellationRequested)
            {
                if (PAUSE_WHEN_EMPTY && CONNECTIONS.Count == 0)
                {
                    // nobody is connected: no tick, no snapshot, no wall clock to
                    // keep.  `next_t` is re-based on the way out, so the world
                    // resumes on a clean tick instead of catching up on the time it
                    // stood still.  A reader on `GET /events/kills` is not a pilot:
                    // it gets its heartbeat and nothing more, so the war is exactly
                    // where the last pilot left it when the next one arrives.
                    await Task.Delay(IDLE_SLEEP_MS, ct);
                    next_t = sw.Elapsed.TotalSeconds;
                    _perf_t = next_t;
                    continue;
                }
                try
                {
                    lock (_wlock)
                    {
                        int tick = world.tick + 1;
                        long t0 = Stopwatch.GetTimestamp();
                        world.update(TICK_DT);
                        broadcast(tick);
                        double ms = (Stopwatch.GetTimestamp() - t0) * 1000.0
                                    / Stopwatch.Frequency;
                        if (ms > TICK_DT * 1000.0) _late += 1;
                        if (ms > _worstMs) _worstMs = ms;
                    }
                }
                catch (Exception ex)
                {
                    log.LogError(ex, "tick");
                    lock (_wlock) world.events.Clear();
                }
                // the honest tick rate: ticks per wall-clock second, closed once
                // a second (a server that cannot keep up reports < 30)
                _tps_n += 1;
                double now = sw.Elapsed.TotalSeconds;
                if (now - _tps_t >= 1.0)
                {
                    TPS = (float)(_tps_n / (now - _tps_t));
                    TPS_X100 = Math.Clamp((int)MathF.Round(TPS * 100f), 0, 65535);
                    _tps_t = now;
                    _tps_n = 0;
                }
                // once a minute, the rate the loop actually keeps plus what is alive
                // in the world it keeps it for: the one line a long run is read on
                if (now - _perf_t >= PERF_S)
                {
                    _perf_t = now;
                    lock (_wlock) perf_stats();
                }
                next_t += TICK_DT;
                double delay = next_t - sw.Elapsed.TotalSeconds;
                if (delay < 0)
                {
                    next_t = sw.Elapsed.TotalSeconds;
                    delay = 0;
                }
                if (delay > 0) await Task.Delay(TimeSpan.FromSeconds(delay), ct);
            }
        }
        catch (OperationCanceledException)
        {
            // shutting down
        }
    }

    /// <summary>One line a minute: the tick rate the loop is keeping and the census
    /// of what it is keeping it for.
    ///
    /// The four counts are the things a battle is made of - the two armoured hulls,
    /// the infantry that fills the lanes, and the loitering rounds in the air - read
    /// off the components they already carry: `world.units()` is every hull that is
    /// still a unit (a wreck drops the tag, so the dead are not counted), and
    /// `drone` is the tag only a loitering munition carries.  Called with the tick
    /// lock held, between ticks.</summary>
    private static void perf_stats()
    {
        int mech = 0, apc = 0, rifleman = 0;
        var e = world.ecs;
        var etype = e.uv("etype");
        foreach (var eid in world.units())
        {
            switch (etype[eid])
            {
                case Defs.ETYPE_MECH: mech += 1; break;
                case Defs.ETYPE_APC: apc += 1; break;
                case Defs.ETYPE_INF_RIFLE: rifleman += 1; break;
            }
        }
        int loiter = e.count("drone");
        int dropped = 0;
        foreach (var client in CONNECTIONS.Values) dropped += client.dropped;
        log.LogInformation(
            "Perf stats: TPS: {tps:0.00} Unit count: Mech: {mech}, APC: {apc}, " +
            "Rifleman: {rifleman}, Loitering munition: {loiter} | " +
            "overruns: {late} ticks over {budget:0.#} ms, worst {worst:0.0} ms, " +
            "dropped frames: {dropped}",
            TPS, mech, apc, rifleman, loiter, _late, TICK_DT * 1000.0, _worstMs,
            dropped - _droppedLast);
        prof_report();
        _late = 0;
        _worstMs = 0.0;
        _droppedLast = dropped;
    }

    // ------------------------------------------------------------------
    // the kill stream (`GET /events/kills`)
    // ------------------------------------------------------------------
    /// <summary>Every kill with a pilot on one end, as a server-sent event, and no
    /// history.
    ///
    /// A viewer outside the game reads one JSON record per kill
    /// (`{"killed":{"name","is_player"},"by":{...},"weapon","distance"}`) on a
    /// stream that owes it nothing: a dropped frame is a dropped kill, a subscriber
    /// that connects now starts with the next one, and a reader that stops reading
    /// loses its queue rather than slowing the tick (`Net/KillStream.cs`).  Crew
    /// against crew is not on it - the set is the message stack's.
    ///
    /// A kill is minutes apart on a quiet field, so the stream says it is alive
    /// every `HEARTBEAT_S` with an SSE comment carrying the tick (`: tick 4210`): a
    /// comment is ignored by `EventSource`, keeps a proxy from seeing an idle
    /// connection, and lets a script tell "nothing is dying" from "nothing is
    /// running" - an empty server is paused (`PAUSE_WHEN_EMPTY`), so a reader here
    /// sees the same tick over and over and nothing else.</summary>
    public static async Task kill_stream_endpoint(HttpContext ctx)
    {
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";     // a proxy must not batch it
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();
        using var sub = KillStream.subscribe();
        try
        {
            // an SSE comment, so a viewer knows the stream is open before the first
            // kill rather than after the first minute of quiet
            await ctx.Response.WriteAsync(": mech kills\n\n", ctx.RequestAborted);
            await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            while (true)
            {
                string frame;
                using var quiet = CancellationTokenSource.CreateLinkedTokenSource(
                    ctx.RequestAborted);
                quiet.CancelAfter(HEARTBEAT_S * 1000);
                try
                {
                    frame = await sub.reader.ReadAsync(quiet.Token);
                }
                catch (OperationCanceledException) when (!ctx.RequestAborted.IsCancellationRequested)
                {
                    frame = $": tick {world.tick}\n\n";     // nothing died; we are here
                }
                catch (Exception ex) when (ex is OperationCanceledException
                                              or ChannelClosedException)
                {
                    // the client went away, or this subscription was completed:
                    // the frame loop has nothing left to say
                    break;
                }
                await ctx.Response.WriteAsync(frame, ctx.RequestAborted);
                await ctx.Response.Body.FlushAsync(ctx.RequestAborted);
            }
        }
        catch (OperationCanceledException)
        {
            // a disconnected viewer: nothing to clean up beyond `using`
        }
    }

    // ------------------------------------------------------------------
    // websocket
    // ------------------------------------------------------------------
    public static async Task ws_endpoint(HttpContext ctx)
    {
        if (!ctx.WebSockets.IsWebSocketRequest)
        {
            ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }
        var ws = await ctx.WebSockets.AcceptWebSocketAsync();
        Player pl;
        Client client;
        lock (_wlock)
        {
            pl = world.add_player("PILOT");
            client = new Client(ws, pl.pid, world.tick);
            CONNECTIONS[pl.pid] = client;
        }
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
        var writer = client.writer(cts.Token);
        try
        {
            var init = new Dictionary<string, object?>(STATIC)
            {
                ["t"] = "init",
                ["pid"] = pl.pid,
                ["faction"] = pl.faction,
                ["loadout"] = pl.loadout,
                ["name"] = pl.name,
            };
            client.offer("t", json(init));

            var buf = new byte[1 << 15];
            using var ms = new MemoryStream(1 << 14);
            while (ws.State == WebSocketState.Open && !cts.IsCancellationRequested)
            {
                ms.SetLength(0);
                WebSocketReceiveResult res;
                do
                {
                    res = await ws.ReceiveAsync(new ArraySegment<byte>(buf), cts.Token);
                    if (res.MessageType == WebSocketMessageType.Close)
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null,
                                                  CancellationToken.None);
                        return;
                    }
                    ms.Write(buf, 0, res.Count);
                }
                while (!res.EndOfMessage);
                if (res.MessageType != WebSocketMessageType.Text) continue;
                var text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                using var doc = JsonDocument.Parse(text);
                lock (_wlock) handle(pl, client, doc.RootElement);
            }
        }
        catch (Exception)
        {
            // a dropped socket, a malformed frame: the connection is over either
            // way, and the pilot is cleaned up below like any other
        }
        finally
        {
            lock (_wlock) CONNECTIONS.Remove(pl.pid);
            cts.Cancel();
            try { await writer; } catch { /* the socket is gone */ }
            lock (_wlock) world.remove_player(pl.pid);
            ws.Dispose();
        }
    }

    // ------------------------------------------------------------------
    // the console
    // ------------------------------------------------------------------
    private static void handle(Player pl, Client client, JsonElement msg)
    {
        // anything he says is a heartbeat: the frame clock reads this
        client.heard = System.Diagnostics.Stopwatch.GetTimestamp();
        switch (str(msg, "t", ""))
        {
            case "in":
            {
                pl.in_yaw = f32(msg, "yaw", 0f);
                pl.in_pitch = f32(msg, "pitch", 0f);
                pl.in_move = (f32(msg, "mx", 0f), f32(msg, "mz", 0f));
                pl.fire = (flag(msg, "fl", false), flag(msg, "fr", false));
                // the magnification drives the IR lock circle, and the circle is a
                // slice of the view's width, so the viewport's shape is not asked for
                pl.zoom = Math.Clamp(f32(msg, "z", pl.zoom), 1f, 20f);
                // sight setting: a fixed range (CTRL+wheel), not a solved zero
                float zr = f32(msg, "zr", pl.zero_range);
                pl.zero_range = Math.Clamp(zr, Defs.ZERO_STEPS[0], Defs.ZERO_STEPS[^1]);
                // Q: one-shot hot smoke, latched until Systems/Smoke.cs eats it
                if (flag(msg, "q", false)) pl.smoke_q = true;
                // the pilot's belief about the hull his cross has named
                // (`systems/belief.js`): [id, x, y, z, vx, vy, vz].  A seeker round is
                // launched at what its shooter *knows*, so the machine that knows hands
                // it over with his own input - the round's seeker takes it from there
                _belief(msg, pl, world);
                // the ground under his centre cross: [x, z], planar metres, for the
                // loitering round a pull with no lock launches
                _aim_ground(msg, pl, world);
                // the newest tick this client has *seen* (a snapshot or a clock
                // block): the frame clock reads it, and every binary frame
                // echoes it back so the client can time a round trip.  A report
                // from before he connected (a fresh client says `st: 0` while the
                // match is at tick 4000) is not a distance, so it is ignored -
                // otherwise it would poison the path's floor for ten seconds.
                int st = inum(msg, "st", client.ack);
                if (st >= client.born_tick) client.ack = st;
                pl.name = trunc(str(msg, "name", pl.name), 16);
                break;
            }
            case "join":
            {
                // lobby: callsign and side.  The machine always comes out on the
                // default pair - a loadout is bought at the wrench, not picked in
                // a menu, and `spawn_mech` hands out the standard one anyway
                int fac = inum(msg, "faction", -1);
                if (fac == Defs.FACTION_RED || fac == Defs.FACTION_BLUE) pl.faction = fac;
                if (world.mode_mod.fixed_faction is int fixed_fac) pl.faction = fixed_fac;
                var name = str(msg, "name", pl.name).Trim();
                if (name.Length > 0) pl.name = trunc(name, 16);
                if (world.ecs.is_alive(pl.mech)) world.ecs.mark_deleted(pl.mech);
                pl.mech = -1;
                pl.respawn = 0f;
                pl.death_pos = null;
                world.spawn_mech(pl);
                client.offer("t", json(new Dictionary<string, object?>
                {
                    ["t"] = "joined", ["pid"] = pl.pid, ["faction"] = pl.faction,
                    ["name"] = pl.name, ["loadout"] = pl.loadout,
                }));
                break;
            }
            case "shop":
            {
                // the rearm panel: price the whole draft, buy it or refuse it
                if (!at_base(pl))
                {
                    info(client, "SHOP DENIED - BE AT BASE / TOWN");
                    break;
                }
                var req = Shop.parse_request(to_dict(msg));
                var (ok, note, _) = Shop.deal(world, pl, req);
                info(client, ok ? note : $"SHOP DENIED - {note}");
                if (ok)
                    client.offer("t", json(new Dictionary<string, object?>
                    {
                        ["t"] = "shop", ["loadout"] = pl.loadout,
                    }));
                break;
            }
            case "debug_spawn" when DEBUG:
            {
                // development helper: drop a target in front of the player
                if (!world.ecs.is_alive(pl.mech)) break;
                int etype = inum(msg, "etype", Defs.ETYPE_APC);
                float dist = f32(msg, "dist", 800f);
                float ang = f32(msg, "angle", 0f) + pl.in_yaw;
                var pos = world.ecs.fv("pos").get3(pl.mech);
                float x = pos.x + MathF.Cos(ang) * dist;
                float z = pos.z + MathF.Sin(ang) * dist;
                int faction = inum(msg, "faction", 1 - pl.faction);
                // the range has no lanes at all: a spawned hull just stands where
                // it was dropped
                world.spawn_unit(etype, faction, x, z,
                                 weapons: int_arr(msg, "weapons"),
                                 lane: world.lanes.Count > 0 ? 0 : -1,
                                 extra: world.mode_mod.console_spawn_extra);
                info(client, $"DEBUG SPAWN {etype}");
                break;
            }
            case "debug_missile" when DEBUG:
            {
                // development helper: put a round in the air on a course for this
                // hull.  `dist` / `angle` place it (angle relative to the pilot's
                // own yaw), it flies at the weapon's cruise speed straight at the
                // sight eye, and the launcher is nobody (`src = -1`): a SACLOS
                // then coasts on its heading instead of riding a crew's beam,
                // which is exactly what a receiver test wants - one round, one
                // closing speed, no AI in the loop.
                //   wid   weapon id (`Defs.WID_*`, default SACLOS)
                //   dist  m from this hull (default 2000)
                //   angle rad, relative to the pilot's yaw (default 0, ahead)
                //   alt   m above this hull's own ground (default 2)
                //   speed m/s, overriding the weapon's own cruise speed
                //   miss  m of lateral offset, so the course passes this hull by
                //         that much instead of through it (the "passing by" case
                //         the receiver has to stay quiet on)
                // A top attack gets `target = me`, so its seeker has something to
                // lock; every other kind flies ballistic or on its heading.
                if (!world.ecs.is_alive(pl.mech)) break;
                int wid = inum(msg, "wid", Defs.WID_SACLOS);
                if (wid <= 0 || wid >= Defs.WEAPONS.Length) break;
                var wd = Defs.WEAPONS[wid];
                float mdist = MathF.Max(30f, f32(msg, "dist", 2000f));
                float mang = f32(msg, "angle", 0f) + pl.in_yaw;
                var mp = world.ecs.fv("pos").get3(pl.mech);
                float fx = mp.x + MathF.Cos(mang) * mdist;
                float fz = mp.z + MathF.Sin(mang) * mdist;
                float fy = MathF.Max(1.5f, mp.y + f32(msg, "alt", 2f));
                // the sight eye, not the feet: that is what every gate on the
                // other end solves from (`MathUtil.sight_eye`)
                float ex = mp.x, ey = mp.y + 5f, ez = mp.z;
                // the aim point, slid sideways by `miss`: the course then passes
                // this hull at that lateral distance, which is the case the
                // receiver's `warn` has to call "not for me"
                float miss = f32(msg, "miss", 0f);
                if (miss != 0f)
                {
                    float hx = ex - fx, hz = ez - fz;
                    float hl = MathF.Sqrt(hx * hx + hz * hz);
                    if (hl > 1e-3f)
                    {
                        ex += -hz / hl * miss;
                        ez += hx / hl * miss;
                    }
                }
                float dx = ex - fx, dy = ey - fy, dz = ez - fz;
                float len = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                if (len < 1f) break;
                float spd = f32(msg, "speed", 0f);
                if (spd <= 0f) spd = wd.maxvel > 0f ? wd.maxvel : wd.vel;
                int kind = Systems.Weapons.kind_id(wd.kind);
                int tgt = kind == 3 ? pl.mech : -1;      // only the seeker wants one
                world.spawn_round(-1, 1 - pl.faction, wid, kind,
                                  new Vec3(fx, fy, fz),
                                  new Vec3(dx / len * spd, dy / len * spd, dz / len * spd),
                                  wd.life, tgt);
                info(client, $"DEBUG MISSILE {wd.key} {mdist:0} m out");
                break;
            }
            case "debug_swarm" when DEBUG:
            {
                // development helper, and the heaviest one: put a cloud of loitering
                // munitions over a point in front of this hull, already at cruise and
                // already told which ring each one holds, so the load is the flight
                // model's and not the climbing-out's.
                //   n      how many (default 100, capped at 1000)
                //   dist   m ahead of this hull for the cloud's centre (default 1200)
                //   spread m radius the rings are seeded over (default 400)
                //   alt    m above each one's own ground (default 200)
                //   faction 默认是调用者本方：敌方的 400 发会被 CPU 的 30 mm 一挺挺打掉，
                //          而这一条要量的是"它们都在"的那一帧
                if (!world.ecs.is_alive(pl.mech)) break;
                int n = Math.Clamp(inum(msg, "n", 100), 1, 1000);
                float sdist = MathF.Max(120f, f32(msg, "dist", 1200f));
                float spread = MathF.Max(20f, f32(msg, "spread", 400f));
                float alt = MathF.Max(20f, f32(msg, "alt", Defs.DRONE_AGL));
                int sfac = inum(msg, "faction", pl.faction);
                var sp = world.ecs.fv("pos").get3(pl.mech);
                float cx = sp.x + MathF.Cos(pl.in_yaw) * sdist;
                float cz = sp.z + MathF.Sin(pl.in_yaw) * sdist;
                int swid = Defs.WID_LOITER;
                var swd = Defs.WEAPONS[swid];
                int skind = Systems.Weapons.kind_id(swd.kind);
                // the golden angle: deterministic, and no two rings land on one spot
                const float GOLDEN = 2.399963f;
                for (int k = 0; k < n; k++)
                {
                    float ang = k * GOLDEN;
                    float rad = spread * MathF.Sqrt((k + 0.5f) / n);
                    float x = cx + MathF.Cos(ang) * rad;
                    float z = cz + MathF.Sin(ang) * rad;
                    float y = world.terrain.height_at(x, z) + alt;
                    // the tangent, at cruise: each arrives already flying its ring
                    var vel = new Vec3(-MathF.Sin(ang), 0f, MathF.Cos(ang)) * Defs.DRONE_CRUISE;
                    world.spawn_round(-1, sfac, swid, skind, new Vec3(x, y, z), vel,
                                      swd.life, -1, -1, null, null, new Vec3(x, y, z));
                }
                info(client, $"DEBUG SWARM {n} loitering munitions");
                break;
            }
            case "debug_trees" when DEBUG:
            {
                // development helper: grow a tree stand in front of the player.
                // A tree hides what stands behind it but stops no round, so the
                // sight rules are tested by putting one between the sights and a
                // target - and the client has to draw the same stand it is hiding
                // behind, hence the painted rectangle goes out with it.
                if (!world.ecs.is_alive(pl.mech)) break;
                float dist = f32(msg, "dist", 200f);
                float ang = f32(msg, "angle", 0f) + pl.in_yaw;
                var pos = world.ecs.fv("pos").get3(pl.mech);
                float x = pos.x + MathF.Cos(ang) * dist;
                float z = pos.z + MathF.Sin(ang) * dist;
                var (i0, j0, rows, cols, patch) = world.terrain.plant(
                    x, z, inum(msg, "radius", 2), flag(msg, "forest", true));
                // the client reads `data` as a JSON array of tile ids, so a byte
                // plane has to travel as numbers (a byte[] would be base64)
                var data = new int[patch.Length];
                for (int k = 0; k < patch.Length; k++) data[k] = patch[k];
                world.emit("tiles", ("i0", i0), ("j0", j0), ("rows", rows), ("cols", cols),
                           ("data", data));
                info(client, "DEBUG TREES");
                break;
            }
            case "debug_tp" when DEBUG:
            {
                // development helper: teleport the mech along its yaw
                if (!world.ecs.is_alive(pl.mech)) break;
                float dist = f32(msg, "dist", 300f);
                float ang = f32(msg, "angle", 0f) + pl.in_yaw;
                var pos = world.ecs.fv("pos").get3(pl.mech);
                float x = pos.x + MathF.Cos(ang) * dist;
                float z = pos.z + MathF.Sin(ang) * dist;
                var p = world.ecs.fv("pos");
                p.set(pl.mech, 0, x);
                p.set(pl.mech, 2, z);
                p.set(pl.mech, 1, world.terrain.height_at(x, z));
                // a teleport is not motion: a hull that arrived with its old
                // velocity would carry a phantom stride into the sweep
                world.ecs.fv("vel").set3(pl.mech, 0f, 0f, 0f);
                break;
            }
            case "debug_hurt" when DEBUG:
            {
                // development helper: wound the player or the enemy base
                if (world.ecs.is_alive(pl.mech))
                    Combat.apply(world, pl.mech, inum(msg, "module", 1),
                                 f32(msg, "amount", 100f), HitAttributions.none, "debug");
                if (truthy(msg, "base"))
                {
                    int base_fac = 1 - pl.faction;
                    if (world.base_entity.TryGetValue(base_fac, out int base_eid)
                        && world.ecs.is_alive(base_eid))
                        Combat.apply(world, base_eid, Defs.MOD_CHASSIS,
                                     f32(msg, "base", 5000f), HitAttributions.none, "debug");
                }
                break;
            }
            case "debug_god" when DEBUG:
            {
                // development helper: stop the AI from interrupting a test
                pl.god = flag(msg, "on", true);
                info(client, "GOD MODE " + (pl.god ? "ON" : "OFF"));
                break;
            }
            case "respawn":
                // always allowed: it skips the death timer
                if (pl.mech < 0) pl.respawn = MathF.Min(pl.respawn, 0.05f);
                break;
            case "debug_restart" when DEBUG:
            {
                // development helper: wipe the field and start a fresh round
                world.reset_match();
                info(client, "MATCH RESTARTED");
                break;
            }
        }
    }

    private static bool at_base(Player pl)
    {
        if (world.mode_mod.rearm_anywhere) return true;      // range mode: rearm anywhere
        if (!world.ecs.is_alive(pl.mech)) return false;
        var p = world.ecs.fv("pos").get3(pl.mech);
        var (bx, bz) = world.terrain.bases[pl.faction];
        if (MathF.Sqrt((p.x - bx) * (p.x - bx) + (p.z - bz) * (p.z - bz)) < 220f) return true;
        foreach (var t in world.towns)
            if (t.owner == pl.faction
                && MathF.Sqrt((p.x - t.x) * (p.x - t.x) + (p.z - t.z) * (p.z - t.z)) < 220f)
                return true;
        return false;
    }

    // ------------------------------------------------------------------
    // JSON doors
    // ------------------------------------------------------------------
    // `Defs.WIRE_JSON` has `IncludeFields`, without which every definition table
    // would serialise as an empty object and the client would draw nothing
    public static byte[] json(object? payload) =>
        JsonSerializer.SerializeToUtf8Bytes(payload, Defs.WIRE_JSON);

    private static void info(Client client, string msg) =>
        client.offer("t", json(new Dictionary<string, object?> { ["t"] = "info", ["msg"] = msg }));

    private static string trunc(string s, int n) => s.Length <= n ? s : s[..n];

    /// <summary>Read the pilot's belief about the hull he is aiming at off his own
    /// input message (`in.lb`), and keep it on the `Player`: `Systems/Weapons.cs`
    /// seeds a seeker round with it.  A message from outside the map, a velocity no
    /// machine can make, or a malformed array is dropped - the belief the shot is
    /// fired on is always one this machine could have held.</summary>
    private static void _belief(JsonElement msg, Player pl, World world)
    {
        if (!has(msg, "lb", out var lb) || lb.ValueKind != JsonValueKind.Array
            || lb.GetArrayLength() < 7) return;
        for (int k = 0; k < 7; k++)
            if (lb[k].ValueKind != JsonValueKind.Number) return;
        int id = (int)lb[0].GetDouble();
        float x = (float)lb[1].GetDouble(), y = (float)lb[2].GetDouble();
        float z = (float)lb[3].GetDouble();
        float vx = (float)lb[4].GetDouble(), vy = (float)lb[5].GetDouble();
        float vz = (float)lb[6].GetDouble();
        float size = world.terrain.w * Terrain.TILE;
        if (!(x >= 0f && z >= 0f && x <= size && z <= size)) return;
        if (!(y > -200f && y < 2000f)) return;
        if (vx * vx + vy * vy + vz * vz > 40000f) return;    // 200 m/s, well past a mech
        pl.belief_id = id;
        pl.belief_pos = new Vec3(x, y, z);
        pl.belief_vel = new Vec3(vx, vy, vz);
        pl.belief_tick = world.tick;
    }

    /// <summary>Read the point the pilot's centre cross is standing on off his own
    /// input message (`in.dg`): the two planar metres a loitering round circles when
    /// the shot carries no lock.  The client is the only place the cross's ray exists
    /// - the message's own `yaw` / `pitch` are the guns', which trail the view - so
    /// this is a report and not a solution.  A message without the field clears the
    /// point: "the cross is in the sky" is an answer the client gives by leaving it
    /// out.  A point outside the field is dropped, as in `_belief`; how far the round
    /// may be sent is the round's own business, checked where the round is made.</summary>
    private static void _aim_ground(JsonElement msg, Player pl, World world)
    {
        pl.aim_ground = null;
        if (!has(msg, "dg", out var dg) || dg.ValueKind != JsonValueKind.Array
            || dg.GetArrayLength() < 2) return;
        if (dg[0].ValueKind != JsonValueKind.Number || dg[1].ValueKind != JsonValueKind.Number)
            return;
        float x = (float)dg[0].GetDouble(), z = (float)dg[1].GetDouble();
        float size = world.terrain.w * Terrain.TILE;
        if (!(x >= 0f && z >= 0f && x <= size && z <= size)) return;
        pl.aim_ground = (x, z);
    }

    private static bool has(JsonElement o, string key, out JsonElement v)
    {
        if (o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out v)) return true;
        v = default;
        return false;
    }

    private static string str(JsonElement o, string key, string dflt) =>
        has(o, key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : dflt;

    private static float f32(JsonElement o, string key, float dflt) =>
        has(o, key, out var v) && v.ValueKind == JsonValueKind.Number
            ? (float)v.GetDouble() : dflt;

    private static int inum(JsonElement o, string key, int dflt) =>
        has(o, key, out var v) && v.ValueKind == JsonValueKind.Number
            ? (v.TryGetInt64(out long l) ? (int)l : (int)v.GetDouble()) : dflt;

    /// <summary>`bool(msg.get(key, dflt))` - a number is true when it is not 0.</summary>
    private static bool flag(JsonElement o, string key, bool dflt)
    {
        if (!has(o, key, out var v)) return dflt;
        return v.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.Number => v.GetDouble() != 0,
            JsonValueKind.Null or JsonValueKind.Undefined => dflt,
            _ => true,
        };
    }

    /// <summary>Python truthiness of whatever the client sent under `key`.</summary>
    private static bool truthy(JsonElement o, string key)
    {
        if (!has(o, key, out var v)) return false;
        return v.ValueKind switch
        {
            JsonValueKind.Null or JsonValueKind.Undefined or JsonValueKind.False => false,
            JsonValueKind.Number => v.GetDouble() != 0,
            JsonValueKind.String => v.GetString()!.Length > 0,
            _ => true,
        };
    }

    private static int[]? int_arr(JsonElement o, string key)
    {
        if (!has(o, key, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var a = new int[v.GetArrayLength()];
        int k = 0;
        foreach (var item in v.EnumerateArray())
            a[k++] = item.ValueKind == JsonValueKind.Number ? (int)item.GetDouble() : 0;
        return a;
    }

    /// <summary>The message as the plain `dict` Python's handlers index: a
    /// non-integer number becomes a `float`, an integer a `long`, so `Shop`'s
    /// `int(...)` casts and truthiness tests behave exactly as they do there.</summary>
    private static Dictionary<string, object?> to_dict(JsonElement e)
    {
        var d = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (e.ValueKind != JsonValueKind.Object) return d;
        foreach (var p in e.EnumerateObject()) d[p.Name] = to_obj(p.Value);
        return d;
    }

    private static object? to_obj(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.Object => to_dict(v),
        JsonValueKind.Array => to_list(v),
        JsonValueKind.String => v.GetString(),
        JsonValueKind.Number => v.TryGetInt64(out long l) ? l : (float)v.GetDouble(),
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null,
    };

    private static List<object?> to_list(JsonElement v)
    {
        var l = new List<object?>(v.GetArrayLength());
        foreach (var item in v.EnumerateArray()) l.Add(to_obj(item));
        return l;
    }
}
