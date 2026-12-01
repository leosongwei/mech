// Who is out there: every crew with `crew_engage` looks for a target on a slow
// clock and keeps the one it has.
//
// This is the crew's only eye on a hull, and the only writer of its belief
// (`ai_tgt`): direct sight or a current faction datalink refreshes the belief with
// the truth every tick.  When both sources are absent the copying stops and the
// point walks at the velocity it was last known with, for `MEMORY` seconds, before
// the crew gives the hull up.  `Engage` solves against that belief and nothing else;
// physical propagation still belongs to `Sight.clear`, so a datalink contact never
// makes a laser, seeker or warning receiver see through cover.
//
// The geometry - which hulls are inside the aperture, near enough and on this crew's
// type whitelist - is `Systems/Sight/Scan.cs`, the same function a guided round's
// seeker asks in the same tick.  What is *this* system's own is the ranking:
// candidates are ordered by `ThreatScore` and not by distance, the hull in hand keeps
// it unless a newcomer is worth `ThreatScore.SWITCH` times more, and the casts go to
// the six most threatening rather than the six nearest.  A guided round ranks by its
// stare point instead (`Systems/Seeker.cs`).
//
// The window gates *finding*, never *tracking*: a hull already in hand stays in hand
// for as long as the guns remember it, whatever the head is doing.  A hull may also
// declare a restricted target list in its type (`targets`: a rifleman picks fights
// with other infantry and leaves armour alone - 15 hp in the open is not a threat to
// a tank), which the scan applies for it.
//
// Acquisition is *observation*: the crew writes `target` and nothing else.  What to
// do about it is the mission policy's (`Systems/AI/Strategies/`), and pointing the
// gun at it is the platform's (`Engage*`).

namespace Mech.Server.Systems.AI;

public sealed class SenseColumns : CrewColumns
{
    // a target check needs the tag that says this crew fights, on top of a crew's own
    private static readonly string[] sense_names = Components.Cat(names, AiTags.ENGAGE);
    public static readonly string[] OnSense = sense_names;

    /// <summary>The sighting wheel, where the machine has one: a man leaves no bearing
    /// behind (`Components.ALARM_COMPS`).</summary>
    public float[]? tgt;

    public SenseColumns(Group g) : base(g) { }

    public override string[] Names => sense_names;

    protected override void bind(Group g)
    {
        base.bind(g);
        tgt = g.has("tgt") ? g.f("tgt") : null;
    }
}

public static class Sense
{
    /// <summary>s between two looks.  Jittered per crew so a battle does not
    /// acquire in lockstep on one tick.</summary>
    public const float ACQUIRE = 0.45f;
    /// <summary>How many of the best candidates are worth a line-of-sight cast.</summary>
    public const int SIGHT_CASTS = 6;
    /// <summary>Threat weight of a contact known only through the faction datalink.</summary>
    public const float DATALINK_THREAT = 0.5f;

    /// <summary>The shared scan's output and this pass's ranking of it, reused: one
    /// head at a time, no allocation once they have grown.</summary>
    private static Cand[] _cand = new Cand[64];
    private static readonly float[] _score = new float[64];
    private static readonly int[] _order = new int[64];

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(SenseColumns.OnSense))
        {
            var c = new SenseColumns(g);
            foreach (var r in c)
            {
                var own = Defs.UNIT_DEFS[r.etype];
                r.timer -= dt;
                int tid = r.target;
                // What this crew can do with a point it has no sight line to: with no
                // top-attack arm on the hull, a datalink contact is not a target at all
                // - not one to take, and not one to keep (`Crew.fires_on_link`).
                bool link_ok = Crew.fires_on_link(r);

                // ---- 1. the hull it is working: one look, every tick -----------
                if (tid >= 0)
                {
                    // `Scan.faction_of` is this tick's answer to "is this still a hull
                    // that may be fought": an id recycled into a wreck, a corpse or a
                    // smoke puff answers -1, and a hull of our own side is dropped on
                    // the spot (a wreck the crew shot is the case the timer used to
                    // keep firing at)
                    int fac = Scan.faction_of(world, tid);
                    if (fac < 0 || fac == r.faction)
                    {
                        tid = -1;
                        r.target_mem = -1;
                    }
                    else
                    {
                        var tpos = e.fv("pos").get3(tid);
                        int type = e.uv("etype")[tid];
                        var seen = _sees(world, r, tid, tpos, Defs.UNIT_DEFS[type], own);
                        if (seen == VisibilitySource.Datalink && !link_ok)
                            seen = VisibilitySource.None;
                        if (seen != VisibilitySource.None)
                        {
                            // Known: the belief is refreshed, and the pull is measured.  A
                            // direct look is the hull itself; a contact the side only
                            // remembers is the last place anything on the side saw it, and
                            // that - not where the hull has driven on to - is what the crew
                            // has (`Systems/Datalink.cs`, `MEMORY`).
                            var tvel = e.fv("vel").get3(tid);
                            if (seen == VisibilitySource.Datalink
                                && Datalink.remember(world, r.faction, tid) is { } row)
                            {
                                tpos = row.pos;
                                tvel = row.vel;
                            }
                            r.believe(tpos, tvel, type);
                            r.source = seen;
                            c.measure_accel(r.index, tid, tvel, dt);
                            _sight(c, r, tpos, type, own, seen);
                        }
                        else
                        {
                            // neither direct sight nor datalink knows it: the memory
                            // walks at what it was doing, the pull ages out (no fresh
                            // sample), and after `Crew.MEMORY` s the hull is forgotten
                            r.walk_belief(dt);
                            if (r.belief_age > Crew.MEMORY) { tid = -1; r.target_mem = -1; }
                        }
                    }
                }

                // ---- 2. nothing in hand: the memory walks itself out ----------
                if (tid < 0)
                {
                    if (!r.has_belief) c.measure_accel(r.index, -1, default, dt);
                    else if (r.belief_age <= Crew.MEMORY) r.walk_belief(dt);
                    else r.forget();
                }

                // ---- 3. the scan clock: somebody new, if somebody is visible --
                if (r.timer <= 0f)
                {
                    r.timer = ACQUIRE * world.rng.uniform(0.75f, 1.35f);
                    int found = _acquire(world, r, own.targets, link_ok, out float worth,
                                         out VisibilitySource source);
                    // the hull in hand keeps it unless the new one is clearly worth
                    // more (`ThreatScore.SWITCH`): without the margin two hulls of
                    // equal score would trade the crew back and forth every scan
                    if (found >= 0 && found != r.target &&
                        worth > _worth(world, r, own) * ThreatScore.SWITCH)
                    {
                        var tpos = e.fv("pos").get3(found);
                        var tvel = e.fv("vel").get3(found);
                        int type = e.uv("etype")[found];
                        r.target_mem = found;
                        r.believe(tpos, tvel, type);
                        r.source = source;
                        c.measure_accel(r.index, found, tvel, dt);
                        _sight(c, r, tpos, type, own, source);
                    }
                }
            }
        }
    }

    /// <summary>Leave the bearing behind: a known hull puts its direction on the
    /// sighting wheel, weighted by how much it is worth, so that a crew whose belief
    /// runs out goes back to look there instead of sweeping blind (`Watch` branch 2,
    /// `Wheel.tgt`).  Datalink evidence is weaker than a direct sighting; a man has no
    /// wheel and leaves nothing.</summary>
    private static void _sight(SenseColumns c, CrewRow r, Vec3 tpos, int type, UnitDef own,
                               VisibilitySource source)
    {
        if (c.tgt is null) return;
        float dx = tpos.x - r.eye.x, dz = tpos.z - r.eye.z;
        float dy = tpos.y + Defs.UNIT_DEFS[type].height * Head.CENTRE_FRAC - r.eye.y;
        float ds = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
        float weight = Wheel.TGT_W * ThreatScore.of(type, ds, own.sight);
        if (source == VisibilitySource.Datalink) weight *= DATALINK_THREAT;
        Wheel.mark(c.tgt, r.index, Wheel.slot_of(MathF.Atan2(dz, dx)), Wheel.TGT_LIFE, weight);
    }

    /// <summary>Does this crew know the hull in hand: inside its own reach and visible
    /// directly or through the current faction datalink.  Physical propagation still
    /// belongs to `Sight.clear`; `Visibility.source` only adds shared knowledge.
    ///
    /// The range is the same quantity the fire solution gates on
    /// (`Engage.ground_aim`): the eye to the hull's geometric centre, in three
    /// dimensions, so a hull on a ridge is neither "seen" at a range it cannot be
    /// shot at nor the other way round.  The *cast* is aimed at the target's own
    /// body, `CAST_FRAC` of its height up, so a hull looking at a rifleman looks at a
    /// man and not at a metre of air above him.</summary>
    private static VisibilitySource _sees(World world, CrewRow r, int target, Vec3 tpos,
                                         UnitDef td, UnitDef own)
    {
        float dx = tpos.x - r.eye.x, dz = tpos.z - r.eye.z;
        float dy = tpos.y + td.height * Head.CENTRE_FRAC - r.eye.y;
        float reach = r.gaze_reach > 0f ? r.gaze_reach : own.sight;
        if (dx * dx + dy * dy + dz * dz > reach * reach) return VisibilitySource.None;
        return Visibility.source(world, r.eye, r.faction, target,
                                 new Vec3(tpos.x, tpos.y + td.height * Head.CAST_FRAC, tpos.z));
    }

    /// <summary>The hostile hull worth working most, or -1.
    ///
    /// The candidates are the shared scan's (`Systems/Sight/Scan.cs`): inside the
    /// aperture, within the head's reach, hostile and on this crew's whitelist.  The
    /// distance it measured is eye to the hull's geometric centre, the same quantity
    /// the engagement range uses, so the scan radius and the engagement radius answer
    /// the same question.  The order here is `ThreatScore` and not distance: the hull
    /// that can hurt the crew most is the one it works first, and the six visibility
    /// casts go to the six best of them rather than the six closest.
    ///
    /// A datalink contact is only a candidate at all for a crew that carries a round
    /// for it (`link`: `Crew.fires_on_link`); the others want something they can see.</summary>
    private static int _acquire(World world, CrewRow r, int[]? want, bool link,
                               out float score, out VisibilitySource source)
    {
        score = -1f;
        source = VisibilitySource.None;
        int n = Scan.candidates(world, r.eye, r.gaze_axis, r.gaze_fov, r.gaze_reach,
                                r.gaze_resolve, r.faction, want, false, _cand);
        if (n == 0) return -1;
        // What each one is worth, then the order: `ThreatScore` is a product of a
        // platform weight and a range falloff, normalised to the crew's own reach, so
        // the same table serves a rifleman at 800 m and a mech at 3500
        for (int k = 0; k < n; k++)
        {
            _score[k] = ThreatScore.of(_cand[k].etype, _cand[k].dist, (int)r.gaze_reach);
            _order[k] = k;
        }
        for (int k = 1; k < n; k++)
        {
            int j = k;
            while (j > 0 && _score[_order[j]] > _score[_order[j - 1]])
            {
                (_order[j], _order[j - 1]) = (_order[j - 1], _order[j]);
                j -= 1;
            }
        }
        int found = -1;
        int take = Math.Min(SIGHT_CASTS, n);
        for (int k = 0; k < take; k++)
        {
            int idx = _order[k];
            if (_score[idx] <= 0f) break;             // not worth working at all
            var cand = _cand[idx];
            var visible = Visibility.source(world, r.eye, r.faction, cand.id, cand.centre);
            if (visible == VisibilitySource.None) continue;
            if (visible == VisibilitySource.Datalink && !link) continue;
            float worth = visible == VisibilitySource.Datalink
                ? _score[idx] * DATALINK_THREAT : _score[idx];
            // equal evidence goes to the hull the crew can see directly
            if (worth > score || (MathF.Abs(worth - score) <= 1e-6f
                                  && visible == VisibilitySource.Direct))
            {
                score = worth;
                source = visible;
                found = cand.id;
            }
        }
        return found;
    }

    /// <summary>What the hull in hand is worth, on the candidate scale: 0 when the
    /// crew holds nothing.  Measured on the belief, because that is what the crew
    /// has - a target it has lost sight of is ranked where it thinks it is.  A fresh
    /// datalink belief carries the same discount as a datalink candidate; an expired
    /// link leaves the ordinary memory comparison unchanged.</summary>
    private static float _worth(World world, CrewRow r, UnitDef own)
    {
        if (!r.has_belief) return 0f;
        var tpos = r.belief_pos;
        float dx = tpos.x - r.eye.x, dz = tpos.z - r.eye.z;
        float dy = tpos.y + Defs.UNIT_DEFS[r.belief_type].height * Head.CENTRE_FRAC - r.eye.y;
        float worth = ThreatScore.of(r.belief_type, MathF.Sqrt(dx * dx + dy * dy + dz * dz),
                                     own.sight);
        if (r.target >= 0 && r.belief_age == 0f
            && Datalink.remember(world, r.faction, r.target) is { } row)
        {
            var td = Defs.UNIT_DEFS[world.ecs.uv("etype")[r.target]];
            var at = new Vec3(row.pos.x, row.pos.y + td.height * Head.CAST_FRAC, row.pos.z);
            if (Visibility.source(world, r.eye, r.faction, r.target, at)
                == VisibilitySource.Datalink)
                worth *= DATALINK_THREAT;
        }
        return worth;
    }
}
