// Dev entry point: dotnet run -- [--host 0.0.0.0] [--port 8000] [--range]
//
// Ported from `backend/run.py`.  `--range` sets `MECH_RANGE` *before* the world
// is built (the world is created in `Server.init`, which reads the mode off the
// environment, exactly like `server.main` does at import time).
//
// Ports: `--port`, else `MECH_PORT`, else 8000 (`dev.sh` uses 8010 for the
// battle and 8011 for the range).

using Mech.Server;

string host = "0.0.0.0";
int port = 0;
bool range = false;
string? check = null;
int minutes = 3;
int players = 4;
float fromMin = 8f;      // --check net: the minute the meter starts
string? dump = null;     // --check wire: the file the captured frames go to

for (int k = 0; k < args.Length; k++)
{
    switch (args[k])
    {
        case "--host" when k + 1 < args.Length:
            host = args[++k];
            break;
        case "--port" when k + 1 < args.Length:
            port = int.Parse(args[++k]);
            break;
        case "--range":
            range = true;
            break;
        // headless harnesses (Tools/Check.cs): no socket, no client
        case "--check" when k + 1 < args.Length:
            check = args[++k];
            break;
        case "--minutes" when k + 1 < args.Length:
            minutes = int.Parse(args[++k]);
            break;
        case "--players" when k + 1 < args.Length:
            players = int.Parse(args[++k]);
            break;
        case "--from" when k + 1 < args.Length:
            fromMin = float.Parse(args[++k]);
            break;
        // --check wire: where the captured frames and their truth are written
        case "--dump" when k + 1 < args.Length:
            dump = args[++k];
            break;
        default:
            Console.Error.WriteLine($"mech: unknown argument '{args[k]}'" +
                                    " (usage: --host H --port N [--range] | --check terrain|nav|drive|stuck|supply|beam|airframe|aero|drone|battle|range|hit|intercept|diag|net|tiers|fcs|gaze|datalink|hold [--minutes N] | --check wire --dump PATH)");
            return 1;
    }
}
if (check is not null)
{
    // A check writes the world's log lines to stdout when `MECH_LOG_LEVEL` names a level,
    // the same way a server writes them to its log: a round that keeps diving on a hull it
    // cannot hit leaves no trace in a counter, only in its own DEBUG line
    var level = Environment.GetEnvironmentVariable("MECH_LOG_LEVEL");
    if (level is not null)
        MechLog.factory = LoggerFactory.Create(b =>
        {
            b.ClearProviders();
            b.SetMinimumLevel(LogLevel.Trace);
            b.AddProvider(new LineLoggerProvider(Server.parse_level(level)));
        });
    return check switch
    {
        "terrain" => Mech.Server.Harness.TerrainCheck.run(),
        "nav" => Mech.Server.Harness.NavCheck.run(),
        "drive" => Mech.Server.Harness.DriveCheck.run(),
        "battle" => Mech.Server.Harness.Check.battle(minutes, players, perf: Environment.GetEnvironmentVariable("MECH_PERF") == "1"),
        "range" => Mech.Server.Harness.Check.range(minutes),
        "fcs" => Mech.Server.Harness.FcsCheck.run(),
        "gaze" => Mech.Server.Harness.GazeCheck.run(),
        "datalink" => Mech.Server.Harness.DatalinkCheck.run(),
        "hold" => Mech.Server.Harness.HoldCheck.run(),
        "diag" => Mech.Server.Harness.Check.diag(minutes),
        "stuck" => Mech.Server.Harness.StuckCheck.run(minutes),
        "supply" => Mech.Server.Harness.SupplyCheck.run(),
        "beam" => Mech.Server.Harness.BeamCheck.run(),
        "airframe" => Mech.Server.Harness.AirframeCheck.run(),
        "aero" => Mech.Server.Harness.AeroCheck.run(),
        "drone" => Mech.Server.Harness.DroneCheck.run(),
        "hit" => Mech.Server.Harness.InterceptCheck.hits(),
        "intercept" => Mech.Server.Harness.InterceptCheck.run(Environment.GetEnvironmentVariable("MECH_IC_ONLY")),
        "net" => Mech.Server.Harness.NetCheck.bandwidth(minutes, fromMin),
        "wire" => dump is null
            ? fail("mech: --check wire needs --dump PATH")
            : Mech.Server.Harness.WireCheck.run(minutes, dump),
        "tiers" => Mech.Server.Harness.Tiers.run(minutes, fromMin),
        _ => fail($"mech: unknown check '{check}' (see the usage line above)"),
    };
}
if (range) Environment.SetEnvironmentVariable("MECH_RANGE", "1");
if (port == 0)
{
    var env = Environment.GetEnvironmentVariable("MECH_PORT");
    port = int.TryParse(env, out int p) ? p : 8000;
}

await Server.run(host, port);
return 0;

static int fail(string msg)
{
    Console.Error.WriteLine(msg);
    return 2;
}
