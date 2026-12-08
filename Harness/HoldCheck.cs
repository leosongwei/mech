// The frame clock: when a pilot is held, and what lets him out.
//
//   ./dotnet.sh run -- --check hold
//
// `Server.Client.observe` is a function of four facts about a link - the tick,
// the newest tick he has reported (`st`), how long he has been silent, and
// whether anything is still queued for his socket - so it is driven here with
// no socket, no wall clock and no world.  Silence is written into `heard` as an
// age, so a minute of a dead link costs nothing, and a stuck socket is the
// queue with 24 frames in it and no reader.
//
// Every row is one rule of `docs/product/systems/net.md` §1.4.  The
// `released` ticks are the ticks the picture went out on: `Server.broadcast`
// builds a snapshot on exactly the ticks `observe` leaves `held` false.

using Mech.Server;

namespace Mech.Server.Harness;

public static class HoldCheck
{
    private const int HZ = (int)Client.TARGET_HZ;
    private static readonly double FREQ = System.Diagnostics.Stopwatch.Frequency;

    /// <summary>What one link does, tick by tick: the `st` he reports (`null`
    /// for a client that never sends one) and how long he has been silent.</summary>
    private sealed record Plan(Func<int, int?> St, Func<int, double> Silent);

    public static int run()
    {
        Console.WriteLine("frame clock: 30 Hz server, one pilot per row, `st` as the client sends it");
        Console.WriteLine();
        int bad = 0;

        // a healthy link: every frame reports the tick before it, and he talks
        var clean = Link(new Client(null!, 1, 0), 0, 30 * HZ,
                         new Plan(t => t - 1, _ => 0.0));
        Line("clean", $"30 s talking, ack 1 tick old: held {clean.held} ticks",
             clean.held == 0 && clean.released.Count == 0, ref bad);

        // ...and one an ocean away: 666 ms behind on every frame is the floor of
        // that path, not a queue on it
        var far = Link(new Client(null!, 1, 0), 0, 30 * HZ,
                       new Plan(t => t - 20, _ => 0.0));
        Line("far", $"30 s talking, ack 20 ticks (666 ms) old: held {far.held} ticks",
             far.held == 0 && far.released.Count == 0, ref bad);

        // the hidden tab: ten seconds of input, six of nothing - under the
        // ten-second patience, so the hold is the silence and nothing else -
        // then the first frame after the tab comes back
        var back = Link(new Client(null!, 1, 0), 0, 20 * HZ, new Plan(
            t => t < 10 * HZ ? t - 1 : t >= 16 * HZ ? t - 1 : null,
            t => t < 10 * HZ || t >= 16 * HZ ? 0.0 : 0.5));
        bool released = back.released.Count == 1 && back.released[0] == 16 * HZ;
        Line("quiet-6s", $"10 s input, 6 s quiet, input again: held {back.held} ticks,"
                         + $" released {Tick(back.released)}", released, ref bad);

        // the same tab, never coming back - an input path that died under a live
        // socket.  The report he left behind is stale, so it is dropped at the
        // patience and the picture goes out once per patience from then on
        // instead of never again
        var gone = new Client(null!, 1, 0) { ack = 100 };
        var dead = Link(gone, 100, 60 * HZ, new Plan(_ => null, _ => 99.0));
        bool pulses = dead.released.Count >= 5 && dead.released[0] <= 100 + 10 * HZ + 2;
        Line("quiet-60s", $"60 s quiet, ack frozen at 100: held {dead.held} ticks,"
                          + $" {dead.released.Count} pictures at {Tick(dead.released, 3)}",
             pulses, ref bad);

        // a talking client that never reports a tick again (an old client with
        // no `st`): the distance counts its silence out to the cap and no floor
        // can reach it, so the report is dropped at the patience - once
        var stale = new Client(null!, 1, 0) { ack = 100 };
        var old = Link(stale, 100, 60 * HZ, new Plan(_ => null, _ => 0.0));
        bool recovered = old.released.Count == 1 && !stale.held
                         && old.released[0] <= 100 + 10 * HZ + 10;
        Line("stale-st", $"60 s talking, no `st`, ack frozen at 100: held {old.held} ticks,"
                         + $" released {Tick(old.released)}", recovered, ref bad);

        // a jammed socket: he talks, but his report is frozen because the
        // downlink is not, and the queue behind the picture is full - the one
        // case where a hold is backed by evidence that outlives the patience
        var jammed = new Client(null!, 2, 0) { ack = 100 };
        for (int k = 0; k < 30; k++) jammed.offer("b", new byte[16]);
        var jam = Link(jammed, 100, 60 * HZ, new Plan(_ => null, _ => 0.0));
        Line("jam", $"60 s talking, 24 frames still queued: held {jam.held} ticks,"
                    + $" released {Tick(jam.released)}",
             jam.held > 55 * HZ && jam.released.Count == 0, ref bad);

        Console.WriteLine(bad == 0 ? "\nall rows ok" : $"\n{bad} row(s) FAIL");
        return bad == 0 ? 0 : 1;
    }

    /// <summary>Drive one link for `ticks` from `from`: report, be silent, look
    /// at the clock - and count the ticks the picture went out on.</summary>
    private static (int held, List<int> released) Link(
        Client c, int from, int ticks, Plan plan)
    {
        int held = 0;
        var released = new List<int>();
        for (int t = from; t < from + ticks; t++)
        {
            // the wire: `handle` copies `st` into the clock when it is there, and
            // a message without one leaves it where it was
            if (plan.St(t) is int st) c.ack = st;
            c.heard = System.Diagnostics.Stopwatch.GetTimestamp()
                      - (long)(plan.Silent(t) * FREQ);
            bool was = c.held;
            c.observe(t);
            if (c.held) held += 1;
            if (was && !c.held) released.Add(t);
        }
        return (held, released);
    }

    private static string Tick(List<int> at, int limit = 1) =>
        at.Count == 0 ? "never" : string.Join(",", at.Take(limit));

    private static void Line(string name, string detail, bool ok, ref int bad)
    {
        if (!ok) bad += 1;
        Console.WriteLine($"{name,-10} {detail}  {(ok ? "ok" : "FAIL")}");
    }
}
