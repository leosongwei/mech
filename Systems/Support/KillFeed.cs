// The kill line: who killed whom, with what, and from how far.
//
// Not a system - a library the death judgement calls, which is why it sits in
// `Systems/Support/` beside the other libraries a system reaches for
// (`AI/Support/`, `Movement/Support/`): `Core/Combat.cs` and `Core/Shop.cs` are
// the same kind of module one level down.  "Does this death get a line" is a
// rule about a kill, not a pass over the field, so it is asked at the one moment a
// kill exists: `Systems/Mortality.cs::_kill`, before the hull is destroyed and the
// attribution frozen on it goes with it.
//
// Everything printed here comes off that hull's `last_*` columns
// (`Combat.HitAttributions.from_victim`): the round that delivered the killing
// blow was destroyed a stage earlier, and its id can already belong to the burst
// it left.  The client paints the words (`fx/dispatch.js` -> `game.killfeed`),
// and it is the one that decides how a range is written.

using Microsoft.Extensions.Logging;

namespace Mech.Server.Systems;

public static class KillFeed
{
    // every kill on the feed is one line in the server's log, at `INFO`: it is the
    // one record of what the sentence says and where the shot was measured from,
    // and a puzzle about a feed is read out of it instead of the browser.  Resolved
    // lazily, like the server's own (`Net/Server.cs`): the host installs the factory
    // after the world exists, and a field captured at class load could outlive that.
    private static ILogger? _log;
    private static ILogger log => _log ??= MechLog.get("mech.feed");

    /// <summary>Announce a kill on the wire: who killed whom, with what, at what range.
    ///
    /// A line is for what a pilot has a stake in, and nothing else.  Infantry stay
    /// off it - a battle kills them by the dozen and the line would bury everything
    /// else - and so does AI fighting AI, which is most of the war and none of a
    /// pilot's business.  All that is left is a kill with a pilot on one end of it:
    /// his own, or the one that took his hull away from him.
    ///
    /// "A pilot on one end" is read off two columns, because the two ends are asked
    /// of different things: the victim's own `owner`, and the pilot of the round
    /// that delivered the *killing blow* (`last_pid`, -1 for a crew's round).  The
    /// pilot a hull is still paid to (`last_hit`) was the last pilot to take a point
    /// off it, which may have been minutes before a crew finished the job.
    ///
    /// `dist` is the killing blow's own range - metres from the muzzle it left to
    /// the point it went off at - and is -1 when there is no muzzle to measure
    /// from (a debug knob's raw number, a burst nobody fired).</summary>
    public static void announce(World world, int eid)
    {
        var e = world.ecs;
        if (e.has(eid, "person") || !e.has(eid, "last_name")) return;
        int owner = e.has(eid, "owner") ? e.iv("owner")[eid] : -1;
        var kill = HitAttributions.from_victim(world, eid);
        if (kill.pid < 0 && owner < 0) return;          // two crews, no pilot anywhere in it
        int faction = e.uv("faction")[eid];
        // `by` is null for an uncrewed burst (nobody to name) and for a side that
        // is neither red nor blue; the second half here is an accident inside the
        // family, which is nobody's kill either
        if (kill.by is null) return;
        var (kname, kfac, ketype) = kill.by.Value;
        if (kfac == faction) return;
        int wid = kill.wid;
        var wd = wid >= 0 && wid < Defs.WEAPONS.Length ? Defs.WEAPONS[wid] : null;
        string killer = _named(world, kname, ketype, bot: kill.pid < 0);
        // a crew marks the hull it drives, and the hull on the other end is asked
        // directly: a pilot's machine carries no `ai_crew`, and a hull nobody drives
        // (the command base) is nobody's bot
        string victim = _named(world, e.uv16("name_id")[eid], e.uv("etype")[eid],
                               bot: e.has(eid, "ai_crew"));
        // whole metres: the client writes them as m or km, and a kill line is read
        // at a glance, not measured
        int range = kill.range >= 0f ? (int)MathF.Round(kill.range) : -1;
        world.emit("killfeed", ("killer", killer), ("kfac", kfac), ("victim", victim),
                   ("vfac", faction), ("w", wd?.name ?? ""), ("dist", range));
    }

    /// <summary>How the kill feed calls a hull: its pilot's name, or its type if it has
    /// none, with `[bot]` on an end a crew is driving - a named crew's machine
    /// (`Char Aznable[bot]`) and a nameless one (`APC[bot]`) alike, because the reader
    /// is being told *who is driving*, and the type alone does not say it.</summary>
    private static string _named(World world, int name_id, int etype, bool bot)
    {
        string name = world.name_of(name_id);
        if (name.Length == 0)
            name = Defs.UNIT_DEFS.TryGetValue(etype, out var d) ? d.name : "?";
        return bot ? name + "[bot]" : name;
    }

    /// <summary>The same kill as one sentence a person reads in a terminal:
    /// `<killer> killed <victim> with <weapon> from <range> away`, exactly the line
    /// the HUD paints (`frontend/src/app/game.js::killfeed` - the weapon small, the
    /// range in kilometres), so a reader outside the browser and a pilot inside it
    /// read the same words about the same freeze.
    ///
    /// The record carries plain names because a wire has no room for the marker; the
    /// sentence puts the HUD's `[bot]` back on each end a crew is driving.</summary>
    public static string line(KillRecord rec)
    {
        string s = _label(rec.killer, rec.killer_is_bot) + " killed "
                   + _label(rec.victim, rec.victim_is_bot);
        if (rec.weapon.Length > 0) s += " with " + rec.weapon.ToLowerInvariant();
        // no muzzle to measure from (a debug knob's raw damage, a burst nobody fired):
        // the sentence keeps its clauses up to the weapon and stops there
        if (rec.distance >= 0f) s += " from " + _km(rec.distance) + " away";
        return s;
    }

    private static string _label(string name, bool bot) => bot ? name + "[bot]" : name;

    /// <summary>Metres as a kill line prints them: kilometres, two decimals inside one
    /// so a close shot never reads `0.0 km`, one beyond.  The client's `kmText`.</summary>
    private static string _km(float m) =>
        m < 1000f ? $"{m / 1000f:0.00} km" : $"{m / 1000f:0.0} km";

    /// <summary>One kill as it happened, for a reader outside the HUD: the plain
    /// names (no `[bot]` - `*_is_player` says which end was a pilot and `*_is_bot`
    /// which end a crew was driving), the two unit types as their `etype`, the
    /// weapon's own name, and the shot's range in metres (-1 when there is no muzzle
    /// to measure from).  The types travel as numbers and are named where the record
    /// is written (`Defs.unit_key`), so the vocabulary lives with the table it
    /// describes.  `Net/KillStream.cs` writes it out on `GET /events/kills`.
    ///
    /// Bots are not the complement of pilots: a hull nobody drives - the command
    /// base taking the last hit of a match - is neither.</summary>
    public readonly record struct KillRecord(string victim, int victim_etype,
                                             bool victim_is_player, bool victim_is_bot,
                                             string killer, int killer_etype,
                                             bool killer_is_player, bool killer_is_bot,
                                             string weapon, float distance);

    /// <summary>Where every kill is also published - the server's stream.  Assigned
    /// once at startup; null in a harness and in a run with no listener, where a
    /// kill costs one null check.</summary>
    public static Action<KillRecord>? on_kill;

    /// <summary>Hand one kill to the stream, and write its line to the server's own
    /// terminal.
    ///
    /// The set is the message stack's own, because a reader outside the game is
    /// looking at the same war: **a pilot on one end of it**, and **a machine on
    /// the other**.  Infantry stay off it - a battle kills them by the dozen and
    /// they would bury the machines, which is why `killed.unit_type` is never
    /// `rifleman`, `at_rifleman` or `civilian`.  A crew finishing a crew is off it
    /// too: most of a 16 km war and none of anybody's business.
    ///
    /// The log line is `INFO` and does not depend on a stream subscriber: a server
    /// left running shows its kills in `tail -f`, one line each, in the words the
    /// HUD paints (`line`).</summary>
    public static void publish(World world, int eid)
    {
        var e = world.ecs;
        if (e.has(eid, "person")) return;               // a man is not a kill, here either
        bool victim_is_player = e.iv("owner")[eid] >= 0;
        var kill = HitAttributions.from_victim(world, eid);
        if (kill.pid < 0 && !victim_is_player) return;      // two crews, no pilot anywhere
        if (kill.by is null) return;
        var (kname, kfac, ketype) = kill.by.Value;
        if (kfac == e.uv("faction")[eid]) return;
        int wid = kill.wid;
        var wd = wid >= 0 && wid < Defs.WEAPONS.Length ? Defs.WEAPONS[wid] : null;
        var rec = new KillRecord(
            victim: _named(world, e.uv16("name_id")[eid], e.uv("etype")[eid], bot: false),
            victim_etype: e.uv("etype")[eid],
            victim_is_player: victim_is_player,
            victim_is_bot: e.has(eid, "ai_crew"),
            killer: _named(world, kname, ketype, bot: false),
            killer_etype: ketype,
            killer_is_player: kill.pid >= 0,
            killer_is_bot: kill.pid < 0,
            weapon: wd?.name ?? "",
            distance: kill.range);
        log.LogInformation("{line}", line(rec));
        on_kill?.Invoke(rec);
    }
}
