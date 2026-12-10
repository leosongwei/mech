using System.Buffers.Binary;
using Mech.Server.Systems;
using Mech.Server.Systems.AI;

namespace Mech.Server.Harness;

public static class DatalinkCheck
{
    private const float DT = 1f / 30f;

    public static int run()
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        int observer = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                        weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        int target = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 500f, sz,
                                      weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        int foot = Check.Unit(world, Defs.ETYPE_INF_RIFLE, Defs.FACTION_BLUE, sx + 520f, sz + 20f,
                                    crew: false);
        int bad = 0;
        Console.WriteLine("datalink: shared vehicle observation and faction-filtered snapshots");

        Aim(world, observer, target);
        world.update(DT);
        bool independent = Datalink.known(world, Defs.FACTION_RED, target)
                            && !Datalink.known(world, Defs.FACTION_BLUE, target);
        var red = Datalink.table(world, Defs.FACTION_RED);
        var row0 = red.get(target);
        // a row is a report: who, where, how fast and what kind of thing, not just a bit
        bool vehicles_only = row0 is not null && !red.has(foot) && !red.has(observer)
                             && !Datalink.table(world, Defs.FACTION_BLUE).has(target);
        bool stamped = row0 is { stale: 0f };
        bool carries = row0 is { kind: LinkKind.vehicle };
        Line("observe", $"red {Datalink.known(world, Defs.FACTION_RED, target)}, "
                         + $"blue {Datalink.known(world, Defs.FACTION_BLUE, target)}, "
                         + $"infantry row {red.has(foot)}, kind {row0?.kind.ToString() ?? "none"}",
             independent && vehicles_only && stamped && carries, ref bad);

        e.fv("sight_yaw")[observer] = MathF.PI;
        // a contact is current for a report's worth of ticks after the last look and then
        // stops being current, while the row itself stays remembered (`link-memory`)
        for (int t = 0; t < (int)(Datalink.CURRENT * 30f) + 2; t++) world.update(DT);
        bool outside = !Datalink.known(world, Defs.FACTION_RED, target);
        Aim(world, observer, target);
        int far = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 4100f, sz,
                                   weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        world.update(DT);
        bool beyond = !Datalink.known(world, Defs.FACTION_RED, far);
        e.fv("pos").set3(far, sx + 3900f, e.fv("pos").get3(far).y, sz);
        world.update(DT);
        bool within = Datalink.known(world, Defs.FACTION_RED, target);
        e.delete_now(far);
        Line("cone-range", $"outside 80 deg {outside}, beyond 4 km {beyond}, inside {within}",
             outside && beyond && within, ref bad);

        var tp = e.fv("pos").get3(target);
        int second = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_RED, tp.x + 100f, tp.z,
                                      weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        Aim(world, second, target);
        var eye = Weapons.aim_of(world, observer).Item1;
        var body = new Vec3(tp.x, tp.y + Defs.UNIT_DEFS[Defs.ETYPE_APC].height * 0.5f, tp.z);
        var mid = new Vec3((eye.x + body.x) * 0.5f, (eye.y + body.y) * 0.5f,
                           (eye.z + body.z) * 0.5f);
        int puff = e.create_now(Components.PUFF_COMPS);
        e.fv("pos").set3(puff, mid);
        e.fv("smoke_r").set3(puff, Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0]);
        e.fv("smoke_t")[puff] = Defs.SMOKE_LIFE;
        e.fv("smoke_s")[puff] = 1f;
        world.update(DT);
        bool union = Sight.why(world, eye, body) == "smoke"
                     && Datalink.known(world, Defs.FACTION_RED, target);
        e.delete_now(second);
        // a contact is current for a report's worth of ticks after the last look and then
        // stops being current, while the row itself stays remembered for `MEMORY` seconds
        int stale_after = 0;
        for (int t = 0; t <= (int)(Datalink.CURRENT * 30f) + 1; t++)
        {
            world.update(DT);
            stale_after++;
            if (!Datalink.known(world, Defs.FACTION_RED, target)) break;
        }
        bool lost = !Datalink.known(world, Defs.FACTION_RED, target)
                    && Datalink.remember(world, Defs.FACTION_RED, target) is not null;
        Line("union-loss", $"second observer kept contact {union}; not current after"
                          + $" {stale_after} tick, still remembered {lost}",
             union && lost, ref bad);

        var view = new Netcode.SnapshotView { faction = Defs.FACTION_RED, x = tp.x, z = tp.z };
        byte[] hidden = Frame(world, view);
        bool no_row = FindUnit(view, hidden, target) < 0;
        byte[] contacts = Netcode.contacts_bytes(world, Defs.FACTION_RED);
        // the snapshot is an eye and drops it; the minimap is the side's memory and keeps it,
        // at the place it was last seen, marked stale (`CONTACT_STALE`)
        bool stale_contact = HasContact(contacts, Defs.ETYPE_APC, Defs.FACTION_BLUE, stale: true);
        bool no_people = !HasContact(contacts, Defs.ETYPE_INF_RIFLE, Defs.FACTION_BLUE);
        bool soft_row = UnitCount(hidden, 4) > 0;
        Line("filter", $"enemy row {!no_row}, enemy contact remembered {stale_contact}, "
                       + $"infantry contact {!no_people}, ordinary infantry row {soft_row}",
             no_row && stale_contact && no_people && soft_row, ref bad);

        e.delete_now(puff);
        world.update(DT);
        byte[] shown = Frame(world, view);
        int row = FindUnit(view, shown, target);
        bool linked_row = row >= 0 && (shown[row + 5] & (1 << 6)) != 0;
        bool linked_contact = HasContact(Netcode.contacts_bytes(world, Defs.FACTION_RED),
                                         Defs.ETYPE_APC, Defs.FACTION_BLUE, stale: false);
        Line("restore", $"row {row >= 0}, link bit {linked_row}, minimap current"
                        + $" {linked_contact}", linked_row && linked_contact, ref bad);

        int friendly = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_RED, tp.x + 80f, tp.z + 80f,
                                        weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        world.update(DT);
        byte[] allies = Frame(world, view);
        int fr = FindUnit(view, allies, friendly);
        bool ally_link = fr >= 0 && (allies[fr + 5] & (1 << 6)) != 0;
        Line("friendly", $"row {fr >= 0}, shared position bit {ally_link}", ally_link, ref bad);

        // a round on the link is a round somebody's radar has *placed*, so it has to
        // be closing: `d^2 <= K * v_closing` is zero for a crossing one, however
        // plainly a crew can see it
        int missile = Check.Round(world, -1, Defs.FACTION_BLUE, Defs.WID_SACLOS, 2,
                                        new Vec3(tp.x + 200f, tp.y + 100f, tp.z),
                                        new Vec3(-200f, 0f, 0f), 5f, -1);
        world.update(DT);
        bool missile_link = Datalink.missile_known(world, Defs.FACTION_RED, missile);
        byte[] missileFrame = Frame(world, view);
        int pr = FindProjectile(view, missileFrame, missile);
        bool missile_bit = pr >= 0 && (missileFrame[pr + 7] & 1) != 0;
        Line("missile", $"observed {missile_link}, wire bit {missile_bit}", missile_link && missile_bit, ref bad);

        // the loitering munition is the third guided round on the link, and the one
        // the rule bites hardest: 41.7 m/s is a slow echo, so a mech's radar places
        // it only inside ~360 m - and only while it is closing.  Two of them, one
        // flying at the observer and one away from him.
        int loiter = Check.Round(world, -1, Defs.FACTION_BLUE, Defs.WID_LOITER,
                                       Defs.PROJ_DRONE,
                                       new Vec3(tp.x - 350f, tp.y + 200f, tp.z),
                                       new Vec3(-41.7f, 0f, 0f), 300f, -1,
                                       orbit: new Vec3(tp.x + 4000f, 0f, tp.z));
        int away = Check.Round(world, -1, Defs.FACTION_BLUE, Defs.WID_LOITER,
                                     Defs.PROJ_DRONE,
                                     new Vec3(tp.x - 200f, tp.y + 200f, tp.z),
                                     new Vec3(41.7f, 0f, 0f), 300f, -1,
                                     orbit: new Vec3(tp.x + 4000f, 0f, tp.z));
        world.update(DT);
        bool loiter_link = Datalink.missile_known(world, Defs.FACTION_RED, loiter);
        bool away_link = Datalink.missile_known(world, Defs.FACTION_RED, away);
        byte[] loiterFrame = Frame(world, view);
        int lr = FindProjectile(view, loiterFrame, loiter);
        bool loiter_bit = lr >= 0 && (loiterFrame[lr + 7] & 1) != 0;
        Line("munition", $"closing {loiter_link}, wire bit {loiter_bit}, opening {away_link}",
             loiter_link && loiter_bit && !away_link, ref bad);

        // the rocket pod's rounds are on the same footing: they carry an airframe and
        // a motor like the three guided ones, so a receiver places them and the side
        // shares them - a rocket closing at 300 m/s is a loud echo
        int rocket = Check.Round(world, -1, Defs.FACTION_BLUE, Defs.WID_ROCKET,
                                       Defs.PROJ_ROCKET,
                                       new Vec3(tp.x - 400f, tp.y + 60f, tp.z),
                                       new Vec3(-300f, 0f, 0f), 16.4f, -1);
        int rocketAway = Check.Round(world, -1, Defs.FACTION_BLUE, Defs.WID_ROCKET,
                                           Defs.PROJ_ROCKET,
                                           new Vec3(tp.x - 400f, tp.y - 60f, tp.z),
                                           new Vec3(300f, 0f, 0f), 16.4f, -1);
        world.update(DT);
        bool rocket_link = Datalink.missile_known(world, Defs.FACTION_RED, rocket);
        bool rocket_away = Datalink.missile_known(world, Defs.FACTION_RED, rocketAway);
        byte[] rocketFrame = Frame(world, view);
        int rr = FindProjectile(view, rocketFrame, rocket);
        bool rocket_bit = rr >= 0 && (rocketFrame[rr + 7] & 1) != 0;
        Line("rocket", $"closing {rocket_link}, wire bit {rocket_bit}, opening {rocket_away}",
             rocket_link && rocket_bit && !rocket_away, ref bad);
        Guidance(ref bad);
        Fire(ref bad);
        RoundReport(ref bad);
        Volley(ref bad);
        Assign(ref bad);
        Memory(ref bad);
        Death(ref bad);
        Reset(ref bad);

        e.validate();
        return bad == 0 ? 0 : 1;
    }

    private static void Guidance(ref int bad)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        var pl = Check.Pilot(world, "LINK-PILOT");
        e.fv("pos").set3(pl.mech, sx, e.fv("pos").get3(pl.mech).y, sz);
        int target = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 700f, sz,
                                      weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        var tp = e.fv("pos").get3(target);
        var body = new Vec3(tp.x, tp.y + 1.4f, tp.z);
        var eye = Weapons.aim_of(world, pl.mech).Item1;
        var mid = new Vec3((eye.x + body.x) * 0.5f, (eye.y + body.y) * 0.5f,
                           (eye.z + body.z) * 0.5f);
        int puff = e.create_now(Components.PUFF_COMPS);
        e.fv("pos").set3(puff, mid);
        e.fv("smoke_r").set3(puff, Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0]);
        e.fv("smoke_t")[puff] = Defs.SMOKE_LIFE;
        e.fv("smoke_s")[puff] = 1f;
        Aim(world, pl.mech, target);
        pl.in_yaw = e.fv("sight_yaw")[pl.mech];
        pl.in_pitch = e.fv("sight_pitch")[pl.mech];
        world.update(DT);
        bool blind = pl.lock_target < 0;
        int link_observer = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_RED, tp.x + 100f, tp.z,
                                             weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        Aim(world, link_observer, target);
        pl.zoom = 20f;                  // detection uses the 80-degree sight cone, not the optic FOV
        world.update(DT);

        var hull = e.arch_of(pl.mech)!;
        int row = e.row_of(pl.mech);
        hull.u8("weapon")[row * 2 + 1] = (byte)Defs.WID_SACLOS;
        hull.i("mag")[row * 2 + 1] = 4;
        pl.fire = (false, true);
        world.update(DT);
        pl.fire = (false, false);
        bool saclos = e.query("saclos").Length > 0;
        bool beam_ok = false, beam_lit = false;
        for (int ch = 0; ch < Defs.BEAM_CHANNELS; ch++)
        {
            beam_ok |= e.uv("beam_ok").get(pl.mech, ch) != 0;
            beam_lit |= e.uv("beam_lit").get(pl.mech, ch) != 0;
        }
        Line("link-lock", $"blind {blind}, lock {pl.lock_target}/{target}, "
                           + $"link {Datalink.known(world, Defs.FACTION_RED, target)}, "
                           + $"observer yaw {e.fv("sight_yaw")[link_observer]:0.00}, "
                           + $"source {Visibility.source(world, pl.mech, target, body)}",
             blind && pl.lock_target == target
             && Visibility.source(world, pl.mech, target, body) == VisibilitySource.Datalink, ref bad);
        Line("link-saclos", $"round {saclos}, track ok {beam_ok}, physically lit {beam_lit}",
             saclos && beam_ok && !beam_lit, ref bad);

        foreach (int id in world.projectiles()) e.delete_now(id);
        Beams.free_all(world, pl.mech);
        pl.lock_target = -1;
        hull.u8("weapon")[row * 2 + 1] = (byte)Defs.WID_TOPATTACK;
        hull.i("mag")[row * 2 + 1] = 4;
        hull.f("cool")[row * 2 + 1] = 0f;
        world.update(DT);               // release the semi-automatic trigger edge
        pl.fire = (false, true);
        world.update(DT);
        pl.fire = (false, false);
        bool top = e.query("top_attack").Length > 0;
        Line("link-top", $"lock {pl.lock_target}/{target}, alive {e.is_alive(target)}, "
                          + $"link {Datalink.known(world, Defs.FACTION_RED, target)}, round {top}",
             top, ref bad);
        e.validate();
    }

    /// <summary>The guns and a shared contact: a crew that can see a hull shoots it with
    /// every arm; a crew that knows it only from the faction datalink sends the
    /// top-attack missile and holds the rest; a crew with no such round never takes the
    /// contact at all.</summary>
    private static void Fire(ref int bad)
    {
        var seen = Shoot(Defs.WID_MG127, screened: false);
        var gun = Shoot(Defs.WID_MG127, screened: true);
        var rocket = Shoot(Defs.WID_ROCKET, screened: true);
        var saclos = Shoot(Defs.WID_SACLOS, screened: true);
        Line("link-fire", $"direct: gun {seen.arm}, top {seen.top}; datalink (acquired"
                          + $" {gun.acquired}/{rocket.acquired}/{saclos.acquired}): gun"
                          + $" {gun.arm}, rocket {rocket.arm}, saclos {saclos.arm},"
                          + $" top {gun.top}",
             seen.src == VisibilitySource.Direct && seen.arm && seen.top
             && gun.src == VisibilitySource.Datalink && gun.acquired && saclos.acquired
             && !gun.arm && !rocket.arm && !saclos.arm && gun.top, ref bad);

        // ...and a crew that carries no round for a shared contact has no reason to take
        // one: `Sense` leaves it out of the scan and out of the wheel, so the hull stays
        // unpicked and the guns stay silent
        var blind = Shoot(Defs.WID_MG127, screened: true, other: Defs.WID_NONE);
        Line("link-pick", $"contact live {blind.src}, gun-only crew: acquired"
                          + $" {blind.acquired}, gun {blind.arm}",
             blind.src == VisibilitySource.Datalink && !blind.acquired && !blind.arm, ref bad);
    }

    /// <summary>A volley at two hulls standing together, fired from behind a screen that
    /// blocks the shooter's own sight: each round must keep the hull its launcher named.
    ///
    /// The launcher sees neither hull - the screen is across its line and the picture is
    /// the side's (one observer behind the pair) - so the round's own optics are its only
    /// source at first.  A round that drops the id the moment its own line is cut walks a
    /// memory and then takes whichever hull it happens to see first, and two rounds
    /// fired together all take the same one.  What is measured is the hull each round is
    /// locked on when the flight ends.
    /// </summary>
    private static void Volley(ref int bad)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        var wd = Defs.WEAPONS[Defs.WID_TOPATTACK];
        int shooter = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                       weapons: new[] { Defs.WID_TOPATTACK, Defs.WID_TOPATTACK },
                                       crew: false);
        // two hulls 40 m apart, and a screen the shooter cannot see past
        int hullA = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 900f, sz,
                                     weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        int hullB = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 900f, sz + 40f,
                                     weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        // ...and one red observer beside them keeping both contacts current
        int observer = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx + 1200f,
                                        sz + 20f, weapons: new[] { Defs.WID_NONE, Defs.WID_NONE },
                                        crew: false);
        var eye0 = Weapons.aim_of(world, shooter).Item1;
        var at = e.fv("pos").get3(hullA);
        int puff = e.create_now(Components.PUFF_COMPS);
        e.fv("pos").set3(puff, new Vec3(eye0.x + 400f,
                                        (eye0.y + at.y) * 0.5f, sz));
        e.fv("smoke_r").set3(puff, Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0]);
        e.fv("smoke_s")[puff] = 1f;
        // the observer is static and the pair is 40 m wide inside its 80-degree cone, so
        // one laying is enough for the whole row
        Aim(world, observer, hullA);
        for (int t = 0; t < 3; t++)
        {
            e.fv("smoke_t")[puff] = Defs.SMOKE_LIFE;
            world.update(DT);
        }
        // two rounds, each told its own hull, seeded the way `Weapons.fire` seeds them
        var rounds = new int[2];
        int[] tell = { hullA, hullB };
        for (int k = 0; k < 2; k++)
        {
            Aim(world, shooter, tell[k]);
            var had = new HashSet<int>(world.projectiles());
            Weapons.fire(world, shooter, k, Defs.WID_TOPATTACK, wd, tell[k]);
            e.commit();          // the scene reads the round back on this tick
            e.iv("mag").set(shooter, k, wd.mag);
            rounds[k] = -1;
            foreach (int id in world.projectiles())
                if (e.uv("proj_wid")[id] == Defs.WID_TOPATTACK && !had.Contains(id)) { rounds[k] = id; break; }
        }
        var lock_on = new int[2];
        lock_on[0] = lock_on[1] = -1;
        for (int t = 0; t < (int)(40f / DT); t++)
        {
            e.fv("smoke_t")[puff] = Defs.SMOKE_LIFE;
            world.update(DT);
            for (int k = 0; k < 2; k++)
            {
                if (rounds[k] < 0 || !e.is_alive(rounds[k])) continue;
                int tgt = e.iv("target")[rounds[k]];
                if (tgt >= 0) lock_on[k] = tgt;
            }
            if (rounds[0] >= 0 && rounds[1] >= 0 && !e.is_alive(rounds[0])
                && !e.is_alive(rounds[1])) break;
        }
        Line("link-volley", $"two hulls 40 m apart: round A on {lock_on[0]}, round B on"
                            + $" {lock_on[1]} (A={hullA}, B={hullB})",
             lock_on[0] == hullA && lock_on[1] == hullB, ref bad);
        e.validate();
    }

    /// <summary>What a guided round's own eye is worth to the side: a hull nobody can
    /// see (a screen across the crew's only line, no vehicle observer at all) is a
    /// contact while a red round is staring at it, and stops being one when the round
    /// dies - the outbound half of the shared picture (`Datalink.report`).  The crew in
    /// the same world carries the top attack and takes the contact it never saw.</summary>
    private static void RoundReport(ref int bad)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        int crew = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                    weapons: new[] { Defs.WID_MG127, Defs.WID_TOPATTACK },
                                    extra: new[] { AiTags.ENGAGE }, crew: true);
        Check.aim_east(world, crew);
        int target = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 700f, sz,
                                      weapons: new[] { Defs.WID_NONE, Defs.WID_NONE },
                                      crew: false);
        var tp = e.fv("pos").get3(target);
        var body = new Vec3(tp.x, tp.y + Defs.UNIT_DEFS[Defs.ETYPE_APC].height * 0.6f, tp.z);
        var eye = Weapons.aim_of(world, crew).Item1;
        int puff = e.create_now(Components.PUFF_COMPS);
        e.fv("pos").set3(puff, new Vec3((eye.x + body.x) * 0.5f, (eye.y + body.y) * 0.5f,
                                        (eye.z + body.z) * 0.5f));
        e.fv("smoke_r").set3(puff, Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0]);
        e.fv("smoke_s")[puff] = 1f;
        // one red top attack already in the air, above the hull and looking down at it:
        // the only eye on this hull in the whole world
        int round = Check.Round(world, 
            -1, Defs.FACTION_RED, Defs.WID_TOPATTACK, Defs.PROJ_TOP,
            new Vec3(tp.x, tp.y + 600f, tp.z), new Vec3(0f, 0f, 120f),
            Defs.WEAPONS[Defs.WID_TOPATTACK].life, target,
            mem: Head.deck(world, target), memVel: new Vec3(0f, 0f, 0f));
        bool known = false, acquired = false, blind = true;
        for (int t = 0; t < (int)(1.5f / DT); t++)
        {
            e.fv("smoke_t")[puff] = Defs.SMOKE_LIFE;
            world.update(DT);
            if (e.is_alive(target) && e.uv("etype")[target] != Defs.ETYPE_APC)
            {
                // the round reached the hull: the row measures the picture, not the kill
                break;
            }
            if (e.is_alive(round)) known |= Datalink.known(world, Defs.FACTION_RED, target);
            if (e.iv("target")[crew] == target) acquired = true;
            // the crew itself has no line to the hull at any point in this row
            if (Visibility.source(world, crew, target, body) == VisibilitySource.Direct)
                blind = false;
        }
        // the fade is measured with the crew gone too: by now it has taken the contact
        // and sent a round of its own, which is another eye on the same hull
        e.delete_now(crew);
        foreach (int pid in world.projectiles()) e.delete_now(pid);
        for (int t = 0; t < (int)(0.5f / DT); t++)
        {
            e.fv("smoke_t")[puff] = Defs.SMOKE_LIFE;
            world.update(DT);
        }
        // the sighting is "current", not permanent: two ticks after the last look the
        // contact is gone again
        bool faded = !Datalink.known(world, Defs.FACTION_RED, target);
        Line("link-round", $"round's eye: contact {known}, faded {faded}, crew blind"
                           + $" {blind}, acquired {acquired}",
             known && faded && blind && acquired, ref bad);
        e.validate();
    }

    /// <summary>Who gets sent after what, and how fast: the side's assignment over the
    /// table.
    ///
    /// Six loitering munitions on one hull's head, 300 m to 750 m out, and a seventh 6 km
    /// away - past `Targeting.REACH`.  What this row checks is the whole rule: the hull
    /// takes one round on the tick its timer first comes round, one more each time
    /// `Targeting.ALLOC` elapses, and never more than `Targeting.PER_TARGET` - so the two
    /// rounds left over stay free, the four nearest were the four sent, and the far one
    /// was never in the running.  The second world answers the other half: two contacts
    /// with room are served in the same tick, so the second hull does not wait out the
    /// first hull's interval.
    /// </summary>
    private static void Assign(ref int bad)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        int observer = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                        weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        int hull = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 800f, sz,
                                    weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        Aim(world, observer, hull);
        // 300 m, 390 m, ... 750 m from the hull, in a line towards the observer, and one
        // round out past every reach
        int[] rounds = new int[7];
        for (int k = 0; k < 6; k++) rounds[k] = _drone(world, sx + 500f - k * 90f, sz, hull);
        rounds[6] = _drone(world, sx + 6000f, sz, hull);
        // the interval is the whole point: walk five seconds of world, and note the tick
        // each round went out on
        var link = Datalink.table(world, Defs.FACTION_RED);
        var sentAt = new List<int>();
        int count = 0, most = 0;
        int ticks = (int)((Targeting.PER_TARGET * Targeting.ALLOC + 1f) / DT);
        for (int t = 0; t < ticks; t++)
        {
            world.update(DT);
            int n = link.get(hull)?.drones.Count ?? 0;
            if (n > count) sentAt.Add(t);
            count = n;
            if (n > most) most = n;
        }
        var on = link.get(hull)?.drones ?? new List<int>();
        bool cap = most <= Targeting.PER_TARGET && count == Targeting.PER_TARGET;
        bool full = sentAt.Count == Targeting.PER_TARGET;
        // the first round waits out one interval, and each of the others comes one
        // interval after the one before it
        bool paced = full;
        int per = (int)(Targeting.ALLOC / DT);
        if (full && MathF.Abs(sentAt[0] - per) > 2f) paced = false;
        for (int k = 1; full && k < sentAt.Count; k++)
            if (Math.Abs(sentAt[k] - sentAt[k - 1] - per) > 2) paced = false;
        bool nearest = full;
        for (int k = 0; k < Targeting.PER_TARGET; k++) if (!on.Contains(rounds[k])) nearest = false;
        bool rest = e.iv("target")[rounds[4]] < 0 && e.iv("target")[rounds[5]] < 0
                    && !on.Contains(rounds[4]) && !on.Contains(rounds[5]);
        bool far_free = e.iv("target")[rounds[6]] < 0 && !on.Contains(rounds[6]);
        bool pointed = on.TrueForAll(pid => e.iv("target")[pid] == hull);
        Line("link-assign", $"hull {hull} takes [{string.Join(",", on)}] at ticks"
                            + $" [{string.Join(",", sentAt)}] (one per {Targeting.ALLOC:0.#} s,"
                            + $" cap {Targeting.PER_TARGET}), of rounds"
                            + $" [{string.Join(",", rounds)}]: nearest four {nearest},"
                            + $" two left free {rest}, the 6 km one never {far_free},"
                            + $" all pointed at it {pointed}",
             cap && paced && nearest && rest && far_free && pointed, ref bad);

        // two hulls in one picture are served in the same tick: an interval is a contact's
        // own clock, not the side's
        world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        e = world.ecs;
        Clean(world);
        observer = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                     weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        hull = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 800f, sz,
                                 weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        int other = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 900f, sz + 300f,
                                      weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        Aim(world, observer, hull);
        int mine = _drone(world, sx + 500f, sz, hull);
        int theirs = _drone(world, sx + 1000f, sz + 400f, other);
        for (int t = 0; t < ticks; t++) world.update(DT);
        link = Datalink.table(world, Defs.FACTION_RED);
        bool a = link.get(hull)?.drones.Contains(mine) == true;
        bool b = link.get(other)?.drones.Contains(theirs) == true;
        bool together = a && b && e.iv("target")[mine] == hull && e.iv("target")[theirs] == other;
        Line("link-parallel", $"two hulls, one round each: #{hull} takes {mine} {a},"
                              + $" #{other} takes {theirs} {b}, in the same tick {together}",
             together, ref bad);
        e.validate();
    }

    /// <summary>A loitering munition in the air with nothing to do: where `Targeting`
    /// finds it is its place, and `orbit` is the ground it circles meanwhile.</summary>
    private static int _drone(World world, float x, float z, int no_one)
    {
        var e = world.ecs;
        var p = new Vec3(x, world.terrain.height_at(x, z) + Defs.DRONE_AGL, z);
        var o = e.fv("pos").get3(no_one);
        return Check.Round(world, -1, Defs.FACTION_RED, Defs.WID_LOITER, Defs.PROJ_DRONE,
                                 p, new Vec3(Defs.DRONE_CRUISE, 0f, 0f),
                                 Defs.WEAPONS[Defs.WID_LOITER].life, -1,
                                 orbit: new Vec3(o.x, 0f, o.z));
    }

    /// <summary>The table's memory: what the side keeps after its eyes have left, and what
    /// it sends after a contact that comes back.
    ///
    /// A hull nobody is looking at is no longer *current* (no crew may aim at it) but it is
    /// still *remembered* for `Datalink.MEMORY`: the last place and velocity anything saw,
    /// which is where a munition on its way to it flies and what the assignment sends
    /// rounds at.  Thirty seconds later the row goes, and with it the list of rounds on it.
    /// A hull that comes back after that is a fresh entry - two more rounds may be sent at
    /// it even though the two old ones are still up there hunting it, because they now have
    /// nothing but their own memory to fly on.
    /// </summary>
    private static void Memory(ref int bad)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        int observer = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                        weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        int target = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 800f, sz,
                                      weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        var tp0 = e.fv("pos").get3(target);
        Aim(world, observer, target);
        world.update(DT);
        // the eyes come off it: not current any more, still remembered
        e.fv("sight_yaw")[observer] = MathF.PI;
        for (int t = 0; t < (int)(Datalink.CURRENT * 30f) + 2; t++) world.update(DT);
        var row = Datalink.remember(world, Defs.FACTION_RED, target);
        bool stale = !Datalink.known(world, Defs.FACTION_RED, target) && row is not null;
        bool placed = row is { } r0 && MathUtil.dist2d(r0.pos.x, r0.pos.z, tp0.x, tp0.z) < 5f;
        // two rounds 2 km off, scattered round the base: nothing but the memory can send
        // them, because nobody is looking at the hull
        int[] sent =
        {
            _drone(world, sx - 1000f, sz - 500f, target),
            _drone(world, sx - 1000f, sz + 500f, target),
        };
        // one round per `Targeting.ALLOC`, so two of them are two intervals
        for (int t = 0; t < (int)((sent.Length * Targeting.ALLOC + 0.3f) / DT); t++)
            world.update(DT);
        bool sent_ok = e.iv("target")[sent[0]] == target && e.iv("target")[sent[1]] == target
                       && Datalink.table(world, Defs.FACTION_RED).get(target)?.drones.Count
                          == sent.Length;
        // The minimap is the side's memory: with nothing looking at the hull any more the
        // contact is still on it - at the place it was last seen, marked stale.  The 3D
        // snapshot is an eye and never carries it, because a row there travels with the
        // entity's live position.  The two rounds that were just sent are taken out first,
        // or their own optics would keep the contact current.
        var view = new Netcode.SnapshotView { faction = Defs.FACTION_RED, x = tp0.x, z = tp0.z };
        foreach (int pid in sent) e.delete_now(pid);
        for (int t = 0; t < (int)(Datalink.CURRENT * 30f) + 2; t++) world.update(DT);
        byte[] contacts = Netcode.contacts_bytes(world, Defs.FACTION_RED);
        bool on_map = HasContact(contacts, Defs.ETYPE_APC, Defs.FACTION_BLUE, stale: true);
        var mark = ContactAt(contacts, Defs.ETYPE_APC, Defs.FACTION_BLUE);
        bool at_last_place = mark.x >= 0f && MathUtil.dist2d(mark.x, mark.z, tp0.x, tp0.z) < 40f;
        bool off_snapshot = FindUnit(view, Frame(world, view), target) < 0;
        // ...and thirty seconds of nobody looking: the row goes, and the rounds on it die
        // with it - a contact that is forgotten is a contact whose entry, and whose list,
        // the side no longer has
        for (int t = 0; t < (int)(Datalink.MEMORY * 30f) + 2; t++) world.update(DT);
        bool forgot = Datalink.remember(world, Defs.FACTION_RED, target) is null;
        // ...and it is off the map with it
        bool gone = !HasContact(Netcode.contacts_bytes(world, Defs.FACTION_RED), Defs.ETYPE_APC,
                                Defs.FACTION_BLUE);
        // the hull comes back.  Two rounds are already on it from the entry that was
        // forgotten (here they are started holding it, because what this row measures is the
        // accounting): the fresh entry takes two more, and now four are hunting one hull
        Aim(world, observer, target);
        world.update(DT);
        var fresh0 = Datalink.table(world, Defs.FACTION_RED).get(target);
        bool empty = fresh0 is not null && fresh0.drones.Count == 0;

        var old = new List<int>();
        for (int k = 0; k < 2; k++)
        {
            var p = new Vec3(tp0.x + 700f, world.terrain.height_at(tp0.x + 700f, tp0.z + k * 60f)
                             + Defs.DRONE_AGL, tp0.z + k * 60f);
            old.Add(Check.Round(world, -1, Defs.FACTION_RED, Defs.WID_LOITER, Defs.PROJ_DRONE,
                                      p, new Vec3(Defs.DRONE_CRUISE, 0f, 0f),
                                      Defs.WEAPONS[Defs.WID_LOITER].life, target,
                                      mem: Head.deck(world, target), memVel: Vec3.zero,
                                      orbit: new Vec3(tp0.x, 0f, tp0.z)));
        }
        int[] more =
        {
            _drone(world, tp0.x - 800f, tp0.z - 300f, target),
            _drone(world, tp0.x - 800f, tp0.z + 300f, target),
        };
        for (int t = 0; t < (int)((more.Length * Targeting.ALLOC + 0.3f) / DT); t++)
            world.update(DT);
        var fresh = Datalink.table(world, Defs.FACTION_RED).get(target);
        int chasing = 0;
        foreach (int pid in old) if (e.is_alive(pid) && e.iv("target")[pid] == target) chasing++;
        foreach (int pid in more) if (e.is_alive(pid) && e.iv("target")[pid] == target) chasing++;
        bool four = fresh is not null && fresh.drones.Count == more.Length && chasing == 4;
        Line("link-memory", $"stale {stale} at its last place {placed}, sent off the"
                            + $" memory {sent_ok}, forgotten after {Datalink.MEMORY:0} s"
                            + $" {forgot}, back with an empty list {empty}: "
                            + $"{fresh?.drones.Count ?? -1} listed / {chasing} chasing",
             stale && placed && sent_ok && forgot && empty && four, ref bad);
        Line("link-map", $"on the minimap while remembered {on_map} at the place it was"
                         + $" last seen {at_last_place}, not in the 3D snapshot"
                         + $" {off_snapshot}, off the map once forgotten {gone}",
             on_map && at_last_place && off_snapshot && gone, ref bad);
        e.validate();
    }

    /// <summary>A hull dies, and its row leaves the table in the same tick.
    ///
    /// The table is keyed by id and nothing else, and an id is minted once and never
    /// handed out again (`Ecs/Ecs.cs`), so a row left behind would not be collected by
    /// any later `is_alive` check that means a *different* entity - it would simply
    /// describe a corpse for the whole of `Datalink.MEMORY`: a contact with no hull
    /// behind it that the assignment would keep sending rounds at the place it died.
    /// So death forgets the row, in both tables, in the same breath.
    /// </summary>
    private static void Death(ref int bad)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        int observer = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                        weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        int hull = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 700f, sz,
                                    weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        Aim(world, observer, hull);
        world.update(DT);
        var before = Datalink.remember(world, Defs.FACTION_RED, hull);
        bool on_link = before is not null && Datalink.known(world, Defs.FACTION_RED, hull);
        // a round on it, so the row has something in its list to lose
        int round = _drone(world, sx + 700f - 2000f, sz, hull);
        for (int t = 0; t < (int)((Targeting.ALLOC + 0.3f) / DT); t++) world.update(DT);
        bool assigned = e.iv("target")[round] == hull;
        // killed by damage, so `Mortality` is the hand that ends it - the only hand that
        // ends a hull in the game
        e.fv("hp")[hull] = 0f;
        world.update(DT);
        // the id is dead and nothing answers to it: neither the burst the death left nor
        // the hull spawned behind the observer a moment later
        bool gone = !e.is_alive(hull);
        bool forgotten = Datalink.remember(world, Defs.FACTION_RED, hull) is null
                         && !Datalink.known(world, Defs.FACTION_RED, hull);
        bool no_contact = !HasContact(Netcode.contacts_bytes(world, Defs.FACTION_RED),
                                      Defs.ETYPE_APC, Defs.FACTION_BLUE, stale: null);
        int next = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx - 900f, sz,
                                    weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        world.update(DT);
        bool new_id = next != hull && e.is_alive(next);
        bool fresh = Datalink.remember(world, Defs.FACTION_RED, next) is not null;
        Line("link-death", $"on the link {on_link}, sent {assigned}, the id dead for good"
                           + $" {gone}, row forgotten {forgotten}, off the contacts"
                           + $" {no_contact}, the next hull on an id of its own {new_id}"
                           + $" and off the picture {!fresh}",
             on_link && assigned && gone && forgotten && no_contact && new_id && !fresh,
             ref bad);
        e.validate();
    }

    /// <summary>A round ends and the next one opens on an engine of its own.
    ///
    /// Ids are minted by a counter and never handed out twice, so the store is per round
    /// (`World.reset_match`): the next round's ids start at the bottom again, nothing of
    /// the last round answers to one, and the side's picture goes with the hulls it
    /// described - no contact of the last round can be a hull of this one.
    /// </summary>
    private static void Reset(ref int bad)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        int observer = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                        weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        int hull = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 700f, sz,
                                    weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        Aim(world, observer, hull);
        world.update(DT);
        bool on_link = Datalink.remember(world, Defs.FACTION_RED, hull) is not null;
        world.reset_match();
        bool fresh = !ReferenceEquals(world.ecs, e);
        bool old_id_dead = !world.ecs.is_alive(hull);
        int next = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 700f, sz,
                                    weapons: new[] { Defs.WID_NONE, Defs.WID_NONE }, crew: false);
        bool from_bottom = next < hull;
        world.update(DT);
        bool off_the_link = Datalink.remember(world, Defs.FACTION_RED, next) is null;
        bool no_contact = !HasContact(Netcode.contacts_bytes(world, Defs.FACTION_RED),
                                      Defs.ETYPE_APC, Defs.FACTION_BLUE, stale: null);
        Line("link-reset", $"on the link {on_link}, a fresh engine {fresh}, the last"
                           + $" round's id dead {old_id_dead}, ids from the bottom again"
                           + $" {from_bottom}, no row for the new hull {off_the_link},"
                           + $" off the contacts {no_contact}",
             on_link && fresh && old_id_dead && from_bottom && off_the_link && no_contact,
             ref bad);
        world.ecs.validate();
    }

    /// <summary>A red crew on a hostile APC 700 m east with `wid` on one arm and `other`
    /// on the other - and, for the screened case, a smoke puff on that crew's line of
    /// sight with a second red mech looking round it, which is what makes the contact
    /// the datalink's rather than the crew's.  Returns what the crew did with the hull in
    /// four seconds: which source it knew it by, whether it took it at all, and whether a
    /// round of each arm left the launcher.</summary>
    private static (VisibilitySource src, bool acquired, bool arm, bool top) Shoot(
        int wid, bool screened, int other = Defs.WID_TOPATTACK)
    {
        var world = new World(7, "range");
        world.systems.Remove(Modes.Range.Targets.run);
        world.systems.Remove(Modes.Range.Interceptor.run);
        var e = world.ecs;
        Clean(world);
        var (sx, sz) = world.terrain.bases[Defs.FACTION_RED];
        int crew = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, sx, sz,
                                    weapons: new[] { wid, other },
                                    extra: new[] { AiTags.ENGAGE }, crew: true);
        Check.aim_east(world, crew);
        int target = Check.Unit(world, Defs.ETYPE_APC, Defs.FACTION_BLUE, sx + 700f, sz,
                                      weapons: new[] { Defs.WID_NONE, Defs.WID_NONE },
                                      crew: false);
        var tp = e.fv("pos").get3(target);
        var body = new Vec3(tp.x, tp.y + Defs.UNIT_DEFS[Defs.ETYPE_APC].height * 0.6f, tp.z);
        int observer = -1, puff = -1;
        if (screened)
        {
            observer = Check.Unit(world, Defs.ETYPE_MECH, Defs.FACTION_RED, tp.x, tp.z + 100f,
                                        weapons: new[] { Defs.WID_NONE, Defs.WID_NONE },
                                        crew: false);
            var eye = Weapons.aim_of(world, crew).Item1;
            var mid = new Vec3((eye.x + body.x) * 0.5f, (eye.y + body.y) * 0.5f,
                               (eye.z + body.z) * 0.5f);
            puff = e.create_now(Components.PUFF_COMPS);
            e.fv("pos").set3(puff, mid);
            e.fv("smoke_r").set3(puff, Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0], Defs.SMOKE_FLAT[0]);
            e.fv("smoke_s")[puff] = 1f;
        }
        bool arm = false, top = false, acquired = false;
        var src = VisibilitySource.None;
        for (int t = 0; t < (int)(4f / DT); t++)
        {
            // the row measures which arms open up, not what they do on arrival: a hull
            // that has been killed by the arm this row is watching is the end of it
            if (!e.is_alive(target) || e.uv("etype")[target] != Defs.ETYPE_APC) break;
            // the screen stays up for the whole row, and the observer keeps looking
            // round it, so the contact is current every tick
            if (puff >= 0) e.fv("smoke_t")[puff] = Defs.SMOKE_LIFE;
            if (observer >= 0) Aim(world, observer, target);
            world.update(DT);
            if (e.iv("target")[crew] == target) acquired = true;
            var now = Visibility.source(world, crew, target, body);
            if (now != VisibilitySource.None) src = now;
            foreach (int id in world.projectiles())
            {
                int round = e.uv("proj_wid")[id];
                if (round == wid) arm = true;
                if (round == Defs.WID_TOPATTACK) top = true;
            }
        }
        return (src, acquired, arm, top);
    }

    private static void Aim(World world, int eid, int target)
    {
        var e = world.ecs;
        var p = e.fv("pos").get3(target);
        var eye = Weapons.aim_of(world, eid).Item1;
        float dy = p.y + Defs.UNIT_DEFS[e.uv("etype")[target]].height * 0.5f - eye.y;
        float dx = p.x - eye.x, dz = p.z - eye.z;
        float yaw = MathF.Atan2(dz, dx);
        float pitch = MathF.Atan2(dy, MathF.Sqrt(dx * dx + dz * dz));
        if (e.uv("etype")[eid] == Defs.ETYPE_APC)
        {
            e.fv("turret_yaw")[eid] = yaw;
            e.fv("pitch")[eid] = pitch;
        }
        else
        {
            e.fv("sight_yaw")[eid] = yaw;
            e.fv("sight_pitch")[eid] = pitch;
        }
    }

    /// <summary>Where one unit's row starts in a frame.  A delta row is as wide as
    /// the fields that changed (`Net/RowCodec.cs`), so the block is walked with the
    /// codec's own measure; every frame this asks about comes from `Frame`, which
    /// resyncs first and so travels as key rows with their fixed widths.</summary>
    private static int FindUnit(Netcode.SnapshotView view, byte[] buf, int id)
    {
        int off = Netcode.HEADER;
        for (int c = 0; c < Netcode.ROWS; c++)
        {
            int n = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(Netcode.CLOCK + c * 2));
            int next = view.units[c].skip(buf, off, n);
            for (int k = 0, at = off; k < n; k++, at += Netcode.stride_of(c))
                if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(at)) == (uint)id)
                    return at;
            off = next;
        }
        return -1;
    }

    /// <summary>Where one round's row starts in a frame.  A delta row is as wide as
    /// the fields that changed (`Net/RowCodec.cs`), so a check that points at a row's
    /// own bytes reads a frame of key rows - the frame a pilot gets when he has been
    /// told nothing yet, which `Frame` below guarantees by resyncing first.</summary>
    private static int FindProjectile(Netcode.SnapshotView view, byte[] buf, int id)
    {
        int off = Netcode.HEADER;
        for (int c = 0; c < Netcode.ROWS; c++)
        {
            int n = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(Netcode.CLOCK + c * 2));
            off = view.units[c].skip(buf, off, n);
        }
        int np = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(Netcode.CLOCK + 10));
        off += Netcode.ROUND_PREAMBLE;
        for (int k = 0; k < np; k++, off += Netcode.PROJ_STRIDE)
            if (BinaryPrimitives.ReadUInt32LittleEndian(buf.AsSpan(off)) == (uint)id)
                return off;
        return -1;
    }

    /// <summary>One frame as a pilot who knows nothing yet would receive it: every
    /// round whole, so the row bytes can be pointed at by id.</summary>
    private static byte[] Frame(World world, Netcode.SnapshotView view)
    {
        view.rounds.resync();
        return Netcode.snapshot_bytes(world, view);
    }

    private static int UnitCount(byte[] buf, int cls) =>
        BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(Netcode.CLOCK + cls * 2));

    private static bool HasContact(byte[] buf, int etype, int faction, bool? stale = null)
    {
        for (int off = 0; off < buf.Length; off += Netcode.CONTACT_STRIDE)
        {
            if (buf[off + 4] != faction) continue;
            int raw = buf[off + 5];
            bool remembered = (raw & Netcode.CONTACT_STALE) != 0;
            if ((raw & 0x7f) != etype) continue;
            if (stale is null || stale.Value == remembered) return true;
        }
        return false;
    }

    /// <summary>Where a contact point sits, in metres.</summary>
    private static Vec3 ContactAt(byte[] buf, int etype, int faction)
    {
        for (int off = 0; off < buf.Length; off += Netcode.CONTACT_STRIDE)
            if (buf[off + 4] == faction && (buf[off + 5] & 0x7f) == etype)
                return new Vec3(BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off))
                                * Netcode.CONTACT_QUANT, 0f,
                                BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(off + 2))
                                * Netcode.CONTACT_QUANT);
        return new Vec3(-1f, 0f, -1f);
    }

    private static void Clean(World world)
    {
        var e = world.ecs;
        foreach (int id in e.query())
        {
            if (!e.has(id, "etype")) continue;
            if (e.uv("etype")[id] == Defs.ETYPE_BASE) continue;
            e.delete_now(id);
        }
        foreach (int id in world.projectiles()) e.delete_now(id);
    }

    private static void Line(string name, string detail, bool ok, ref int bad)
    {
        Console.WriteLine($"{name,-12} {detail}  {(ok ? "ok" : "FAIL")}");
        if (!ok) bad++;
    }
}
