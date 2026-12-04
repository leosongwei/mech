// Death: the one place a hull stops being a hull.
//
// `Combat.apply` takes hit points off and decides nothing; this system asks the
// only question there is - is the pool empty - once per tick, for every unit on
// the field, and then follows the type's own `death` recipe:
//
//     ecs.destroy            the hull is gone (an entity that no longer exists is
//                            the whole of "dead" - there is no state flag)
//     _leave_wreck           what is left: a corpse, a smoking hulk, or nothing
//     Blasts.spawn           a wreck goes up, and the burst is judged next tick
//     KillFeed.announce      the line the pilot reads: who, with what, from how far
//     _award / _plan_respawn three match rules: kill money, the walk back, victory
//
// Keeping the judgement here rather than inside `apply` is what makes the damage
// path re-entrant-free: no system destroys an entity while walking its own list.
// The price is that a hull at 0 hp still exists for the rest of the tick, which
// is why this runs after every damage source (`Blasts`) and before the mode's own
// post-systems (`Waves` counts hulls to take a town).
//
// The second channel is the same question asked of the *rounds in the air*: a
// missile carries its own pool of health (`Components.MISSILE_COMPS`), so a
// 30 mm burst that fused on it takes it off the field a tick later -
// `_kill_round`, which is deliberately not `_kill`: no warhead, no wreck, no
// credit.
//
// Ported from `backend/server/systems/mortality.py`.

using Microsoft.Extensions.Logging;

namespace Mech.Server.Systems;

public static class Mortality
{
    // a round shot down is a per-round event: DEBUG, never INFO
    private static readonly ILogger log = MechLog.get("mech.intercept");

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        // the judgement, on the two pools of health there are: a hull's and a round's.
        // Both walk rows, and neither destroys anything itself - the verdict is
        // `mark_deleted`, which the tick's commit reaps
        foreach (var g in e.groups(HullDeathColumns.names))
        {
            var c = new HullDeathColumns(g);
            foreach (var r in c)
            {
                if (r.hp <= 0f) _kill(world, r.eid);
            }
        }
        // second channel: a round in the air carries health too.  Same question,
        // same one-writer rule - `Combat.apply` took the points off, this decides
        // that the pool is empty - but a very different death: a shot-down missile
        // does not go up as a warhead.
        foreach (var g in e.groups(RoundDeathColumns.names))
        {
            var c = new RoundDeathColumns(g);
            foreach (var r in c)
            {
                if (r.hp <= 0f) _kill_round(world, r.eid);
            }
        }
    }

    public static void _kill(World world, int eid)
    {
        var e = world.ecs;
        if (!e.is_alive(eid)) return;
        int etype = e.uv("etype")[eid];
        int faction = e.uv("faction")[eid];
        var pos = e.fv("pos").get3(eid);
        Defs.UNIT_DEFS.TryGetValue(etype, out var d);
        var dd = d?.death;
        var blast = dd?.blast;

        world.emit("boom", ("x", pos.x), ("y", pos.y), ("z", pos.z),
                   ("r", d?.splat ?? 2f),
                   ("big", (blast is not null || dd?.loud == "big") ? 1 : 0),
                   ("blast", blast is not null ? 1 : 0),   // the client draws a fireball for this one
                   ("faction", faction));

        int credit = e.has(eid, "last_hit") ? e.iv("last_hit")[eid] : -1;
        // the killing blow's own attribution, frozen on the dying hull: a hull that
        // comes apart takes a second one with it, and that burst announces the
        // shooter this one already had - one round, one name, one pilot, one range
        var kill = HitAttributions.from_victim(world, eid);
        KillFeed.announce(world, eid);
        KillFeed.publish(world, eid);
        _award(world, eid, credit, faction, d);
        _plan_respawn(world, eid, pos);
        if (dd is not null && dd.ends_match)
        {
            int winner = faction == Defs.FACTION_RED || faction == Defs.FACTION_BLUE
                ? 1 - faction : -1;
            world.winner = winner;
            world.end_timer = 40f;
            world.emit("gameover", ("winner", winner));
        }

        _leave_wreck(world, dd?.wreck, faction, pos, e.fv("yaw")[eid]);
        // ...and the side stops knowing about it in the same breath: a row is the
        // picture of a hull, and this hull is gone (`Datalink.forget`)
        Datalink.forget(world, eid);
        e.mark_deleted(eid);
        if (blast is not null)
        {
            // no sides spared: what stands within thirty metres of a hull that just
            // came apart is in the wrong place whatever colour it is painted.  The
            // burst is the *killer's* (`kill`, not the money's `credit`), because a
            // chain reaction has to hash to the same shooter the line named - a
            // burst that credits a pilot and names nobody announces a hull as
            // killed by an unnamed `APC`
            Blasts.spawn(world, pos, (blast[0], blast[1]), kill, friendly: true,
                         faction: kill.by?.fac ?? faction);
        }
    }

    /// <summary>A missile is holed: it falls out of the sky, it does not detonate.
    ///
    /// No warhead, no wreck, no kill money, no bearing on the match.  That is
    /// deliberate: a SACLOS carries ED 80 over 6 m, so a round destroyed 300 m out
    /// that still went off would make shooting it down pointless - the point of the
    /// intercept is that the *guidance* dies with the round.  Two pilots are told
    /// the identity of the shooter and the round's owner (`pid` / `firer`) so a
    /// client can address anything it wants to them, and nothing else is owed: a
    /// battle has AI crews shooting missiles down all over the map, so the event
    /// carries no cue of its own - the round's small `boom` (emitted just below) is
    /// the whole of what anybody hears, wherever they are.</summary>
    public static void _kill_round(World world, int eid)
    {
        var e = world.ecs;
        if (!e.is_alive(eid)) return;
        int wid = e.uv("proj_wid")[eid];
        var wd = wid >= 0 && wid < Defs.WEAPONS.Length ? Defs.WEAPONS[wid] : null;
        var pos = e.fv("pos").get3(eid);
        // who killed it: `Combat.apply` credited the round that took the last point
        // off (`last_hit` is a missile's own column, -1 when an AI crew fired it)
        int pid = e.iv("last_hit")[eid];
        // who fired it: the hull behind `proj_src`.  A missile outlives the hull
        // that launched it, so a dead launcher answers -1 and its pilot is told
        // nothing - there is no ear to tell.
        int src = e.iv("proj_src")[eid];
        int firer = src >= 0 && e.is_alive(src) ? e.iv("owner")[src] : -1;
        // debug only: the small boom below is what everybody hears (the sparks the
        // client draws around it are the only other sign), and the interception
        // itself is settled - `Tools/InterceptCheck.cs` is the one reader left and
        // it raises the logger to DEBUG itself
        if (log.IsEnabled(LogLevel.Debug))
            log.LogDebug("intercept: {name} round {eid} shot down at ({x:F1}, {y:F1}, {z:F1})",
                         wd?.name ?? "?", eid, pos.x, pos.y, pos.z);
        world.emit("boom", ("x", pos.x), ("y", pos.y), ("z", pos.z), ("r", 3f),
                   ("wid", wd?.wid ?? 0), ("proj", eid), ("small", 1));
        world.emit("intercept", ("x", pos.x), ("y", pos.y), ("z", pos.z),
                   ("proj", eid), ("wid", wd?.wid ?? 0), ("pid", pid), ("firer", firer),
                   ("faction", (int)e.uv("faction")[eid]));
        Datalink.forget(world, eid);
        e.mark_deleted(eid);
    }

    /// <summary>Kill money, for a pilot on the other side - a hull is worth its `reward`.</summary>
    private static void _award(World world, int eid, int pid, int faction, UnitDef? d)
    {
        if (pid < 0 || !world.players.TryGetValue(pid, out var killer)) return;
        if (killer.faction == faction
            || (faction != Defs.FACTION_RED && faction != Defs.FACTION_BLUE)) return;
        int reward = d?.reward ?? 0;
        killer.money += reward;
        // a man is not a kill - a battle kills infantry by the dozen, so counting
        // them would drown the scoreboard in the one number that is meant to be
        // about machines.  The money and the score still come in; the count does
        // not.  Being killed *by* one counts as usual, and that is `_plan_respawn`'s
        // `deaths` (a victim's own account, whoever fired the round)
        if (!world.ecs.has(eid, "person")) killer.kills += 1;
        killer.score += reward;
        int owner = world.ecs.iv("owner")[eid];
        // the pilot's own cue: `+$reward` pops up beside the money readout, whether
        // or not the kill was announced (an infantryman is not)
        world.emit("kill", ("pid", pid), ("victim", owner >= 0 ? owner : -1),
                   ("reward", reward), ("etype", (int)world.ecs.uv("etype")[eid]));
    }

    /// <summary>Where it died decides how long the walk back is - the mode says how long.</summary>
    private static void _plan_respawn(World world, int eid, Vec3 pos)
    {
        var e = world.ecs;
        int owner = e.iv("owner")[eid];
        if (owner < 0) return;
        if (!world.players.TryGetValue(owner, out var pl)) return;
        pl.deaths += 1;
        pl.mech = -1;
        pl.death_pos = (pos.x, pos.z);
        pl.respawn = world.mode_mod.respawn_delay(world, pl, pos.x, pos.z);
    }

    /// <summary>What the dead thing leaves behind: `(etype, seconds, wire kind)` or null.</summary>
    private static void _leave_wreck(World world, float[]? wreckspec, int faction, Vec3 pos,
                                     float yaw)
    {
        if (wreckspec is null) return;
        int dtype = (int)wreckspec[0];
        float life = wreckspec[1];
        int kind = (int)wreckspec[2];
        var e = world.ecs;
        e.create(Components.DEBRIS_COMPS, eid =>
        {
            e.fv("pos").set3(eid, pos.x, world.terrain.height_at(pos.x, pos.z), pos.z);
            e.fv("yaw")[eid] = yaw;
            e.fv("leg_yaw")[eid] = yaw;
            e.fv("turret_yaw")[eid] = yaw;
            e.uv("etype")[eid] = (byte)dtype;
            e.uv("faction")[eid] = (byte)faction;
            e.fv("wreck_t")[eid] = life;
            e.uv("wreck_kind")[eid] = (byte)kind;
        });
    }
}

/// <summary>The hulls whose health may have run out: everything a round can hit and
/// everything that can be damaged, which is what the `unit` tag says.</summary>
public sealed class HullDeathColumns : Columns<HullDeathRow>
{
    public float[] hp = null!;

    public static readonly string[] names = { "unit", "hp" };

    public HullDeathColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g) { hp = g.f("hp"); }

    public override HullDeathRow row(int i) => new HullDeathRow(this, i);
}

/// <summary>One hull's own pool.  The verdict is one comparison; everything that
/// follows a death is the system's, not the row's.</summary>
public readonly struct HullDeathRow : IRow<HullDeathColumns>
{
    private readonly HullDeathColumns _c;
    public readonly int i;

    public HullDeathRow(HullDeathColumns c, int i) { _c = c; this.i = i; }

    public HullDeathColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public float hp => _c.hp[i];
}

/// <summary>...and the rounds that carry a pool of their own: a missile can be shot
/// down, a bullet cannot.</summary>
public sealed class RoundDeathColumns : Columns<RoundDeathRow>
{
    public float[] hp = null!;

    public static readonly string[] names = { "interceptable", "hp" };

    public RoundDeathColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g) { hp = g.f("hp"); }

    public override RoundDeathRow row(int i) => new RoundDeathRow(this, i);
}

/// <summary>...and a round's own pool, which is a different death when it empties.</summary>
public readonly struct RoundDeathRow : IRow<RoundDeathColumns>
{
    private readonly RoundDeathColumns _c;
    public readonly int i;

    public RoundDeathRow(RoundDeathColumns c, int i) { _c = c; this.i = i; }

    public RoundDeathColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public float hp => _c.hp[i];
}
