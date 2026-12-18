// Weapon handling: magazines, reloads, cooldowns and projectile spawning.
//
// The system only *fires* stored intent (the trigger bits) - aiming lives in the
// player-input / AI systems, ballistics in `Core/Ballistics.cs` and the round's
// own flight in `Systems/Flights/`, and what a round runs into in
// `Systems/FirstHit.cs`.
//
// Two headings, never one (see `aim_of` / `bore_of`): the sight is where the
// crew is looking and answers instantly, the bore is where the metal points and
// has to slew after it (`Systems/Gunnery.cs`).  A round leaves along the bore.
//
// Ported from `backend/server/systems/weapons.py`.

namespace Mech.Server.Systems;

public static class Weapons
{
    // weapon kind -> the wire's `proj_kind` (what the round *flies* as)
    public static readonly Dictionary<string, int> KIND_ID = new()
    {
        ["bullet"] = Defs.PROJ_BULLET, ["rocket"] = Defs.PROJ_ROCKET,
        ["saclos"] = Defs.PROJ_SACLOS, ["top"] = Defs.PROJ_TOP,
        ["drone"] = Defs.PROJ_DRONE,
    };

    // the weapon table as one array, so a whole archetype of magazines can be
    // refilled in one pass instead of a table lookup per arm
    public static readonly int[] MAG_OF = Defs.WEAPONS.Select(w => w.mag).ToArray();

    public static int kind_id(string kind) => KIND_ID.TryGetValue(kind, out int k) ? k : 0;

    /// <summary>m: a man's weapon is at his hands, this far out along the bore from
    /// the shoulder the crew looks over (`aim_of`).  A carriage or a mech carries its
    /// own reach in the weapon table.</summary>
    public const float FOOT_REACH = 0.7f;

    /// <summary>(origin, yaw, pitch) of the *sight*: where this unit's crew is looking.
    ///
    /// For a mech that is the free turret on the roof - the eye the camera sits in
    /// (`MathUtil.sight_eye`), the line the IR seeker sweeps, and the beam a SACLOS
    /// missile rides.  It answers the view instantly and is therefore *not* the
    /// barrels: those are on the hull and slew after it (`bore_of`), so ask for
    /// them at the muzzle, never here.</summary>
    public static (Vec3 origin, float yaw, float pitch) aim_of(World world, int eid)
    {
        var e = world.ecs;
        var pos = e.fv("pos").get3(eid);
        int etype = e.uv("etype")[eid];
        float h = Defs.UNIT_DEFS.TryGetValue(etype, out var d) ? d.height : 1.8f;
        if (etype == Defs.ETYPE_MECH)
        {
            // the head is bolted to the hull, so the hull's yaw places the eye
            return (Head.eye_of(pos, etype, e.fv("yaw")[eid], h),
                    e.fv("sight_yaw")[eid], e.fv("sight_pitch")[eid]);
        }
        if (etype == Defs.ETYPE_APC)
        {
            return (Head.eye_of(pos, etype, e.fv("turret_yaw")[eid], h),
                    e.fv("turret_yaw")[eid], e.fv("pitch")[eid]);
        }
        return (Head.eye_of(pos, etype, e.fv("yaw")[eid], h),
                e.fv("yaw")[eid], e.fv("pitch")[eid]);
    }

    /// <summary>(yaw, pitch) the barrels of this unit are *actually* laid at.
    ///
    /// A mech's arms ride on the hull and elevate on their own pivots, so this is
    /// the hull's yaw and the arms' `pitch` - which trail the sight by up to the
    /// slew rates in `Systems/Gunnery.cs`.  A round leaves along these, not along
    /// the sight line: what the cross promises and what the gun delivers only
    /// agree once the machine has caught up.</summary>
    public static (float yaw, float pitch) bore_of(World world, int eid)
    {
        var e = world.ecs;
        if (e.uv("etype")[eid] == Defs.ETYPE_APC)
            return (e.fv("turret_yaw")[eid], e.fv("pitch")[eid]);
        return (e.fv("yaw")[eid], e.fv("pitch")[eid]);
    }

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        if (e.count("unit") == 0) return;

        // ---- countdowns ----------------------------------------------------
        // Every arm counts down on its own: no row looks at another.  A reload that
        // lands on this tick refills the magazine here and keeps the arm from firing
        // this tick, which is what the old per-entity `continue` meant.
        var just_reloaded = new HashSet<int>();
        foreach (var g in e.groups(CountdownColumns.names))
        {
            var c = new CountdownColumns(g);
            foreach (var r in c)
            {
                for (int arm = 0; arm < 2; arm++)
                    if (r.tick(arm, dt)) just_reloaded.Add(r.eid * 2 + arm);
            }
        }

        // ---- firing -------------------------------------------------------
        // One row per hull, its two arms at `i * 2 + arm`: what the trigger asks for,
        // what the arm holds, and what it was holding last tick.  The pull itself is
        // `pull` - spending ammunition and making a round are that function's, and
        // they stay serial.
        foreach (var g in e.groups(WeaponColumns.names))
        {
            var c = new WeaponColumns(g);
            foreach (var r in c)
            {
                int trig = r.trigger;
                if (trig == 0)
                {
                    // nothing is being asked for: still drop the edge state (a released
                    // trigger is what re-arms a semi automatic arm) and move on
                    if (r.trigger_prev != 0) r.trigger_prev = 0;
                    continue;
                }
                for (int arm = 0; arm < 2; arm++)
                {
                    if (!r.pulling((byte)trig, arm)) continue;
                    if (!r.ready(arm, just_reloaded.Contains(r.eid * 2 + arm))) continue;
                    int wid = r.wid(arm);
                    var wd = Defs.WEAPONS[wid];
                    // `@lock` 1 is a weapon that has to be given a hull before it can be
                    // fired ("lock on, then launch"); 2 is one that takes the lock when
                    // there is one and flies without it otherwise, which is what the
                    // loitering munition is for.  0 is a gun
                    int target = -1;
                    if (wd.@lock != 0)
                    {
                        if (world.players.TryGetValue(r.owner, out var owner_pl))
                        {
                            // the pilot's own lock (`Systems/Locking.cs`): a line already
                            // held, or the hull under his cross - which this shot then
                            // claims a line for (`fire` below)
                            Locking.pick(world, r.eid, wd, owner_pl, out target);
                            if (target < 0 && wd.@lock == 1) continue;
                        }
                        else
                        {
                            // an AI crew has no seeker display to watch: its sight is
                            // already on the hull it is engaging (the trigger waits for
                            // the bore), so the round leaves the rack holding that lock
                            int tid = r.belief;
                            if (tid >= 0 && e.is_alive(tid)) target = tid;
                            else if (wd.@lock == 1) continue;
                            else target = -1;
                        }
                    }
                    if (!pull(world, r.eid, arm, wid, wd, target, orbit: null)) continue;
                }
                r.trigger_prev = (byte)trig;
            }
        }
    }

    /// <summary>Fire one arm and settle the pull: the round leaves, one comes off
    /// the magazine, and the arm goes on cooldown.
    ///
    /// `run` reaches this through the trigger bits.  A rack that is aimed at a town
    /// rather than at a hull is pulled by its own system (`Systems/AI/Behaviors/AiDisperse.cs`),
    /// because the trigger's path into `run` wants the bore already on a target and a
    /// shot at a town has no target to lay on.  Both paths share this one piece of
    /// bookkeeping, so a round costs a magazine round exactly once.</summary>
    /// <param name="orbit">the point a loitering round circles: passed through to the
    /// round's own column, and null for every kind that has none.</param>
    public static bool pull(World world, int eid, int arm, int wid, WeaponDef wd,
                            int target, Vec3? orbit)
    {
        if (!fire(world, eid, arm, wid, wd, target, orbit)) return false;
        var e = world.ecs;
        // the round's own archetype may have grown inside `fire`, so the buffers are
        // read off the hull's archetype rather than off a reference taken before the
        // shot
        e.iv("mag").set(eid, arm, e.iv("mag").get(eid, arm) - 1);
        float cycle = 60f / MathF.Max(wd.rpm, 1f);
        if (wd.ai_gap > 0f && e.iv("owner")[eid] < 0)
        {
            // an AI crew does not empty a rack of fire-and-forget rounds at the
            // rack's own cycle: it launches one, watches it arrive, and only then
            // thinks about the next.  Eight tubes at the rack's own cycle is the
            // whole nest gone in two and a half seconds; at `AI_LAUNCH_GAP` a top
            // attack is something that keeps coming back instead.  A beam rider has
            // no floor: its price is the sight it is holding, not the tube
            cycle = MathF.Max(cycle, wd.ai_gap);
        }
        e.fv("cool").set(eid, arm, cycle);
        return true;
    }

    /// <summary>The mouth a round leaves from, and the pitch its tubes are laid at.
    ///
    /// One decision, in one place, because three things read it: the gun itself
    /// (`fire`), a crew's fire control (`Systems/AI/Support/Engage.cs`, which solves the
    /// shot from the mouth it will really leave from), and the client's own muzzle
    /// (`scene.js` / `game._muzzle`, drawn from the same `defs.rack` spec).
    ///
    /// The rack's elevation comes first: a launcher bolted at its own quadrant
    /// stands there whatever the arm does (the top attack's 42 deg is the round's own
    /// loft), one carried on the arm adds its bias to the arm's aim, and one mounted
    /// flat (`elev` 0, the rocket nest) is simply the arm - depression included, or a
    /// nest could never bear on anything closer than its own range setting.  Never
    /// clamp this as a floor (`max(pitch, elev)`): a flat rack whose `elev` is 0
    /// would be pinned to the horizon.
    ///
    /// `right` / `up` are the tube the next round is in, in the rack's own lattice
    /// (`defs.rack_tube`): a pod fires out of the cells it still has rounds in.
    ///
    /// Every chassis has a mouth: a mech's arm (`muzzle_point`, with the lateral
    /// offset and the barrel's reach), a carrier's bore on its turret - the
    /// trunnion's place in the hull's frame plus the bore along the line it is laid
    /// on (`Defs.APC_*`, the three numbers the model is drawn from) - and a man's
    /// shoulder (the point `aim_of` puts its eye at, out along the bore).  All
    /// three are the point the fire control solves from, so the solved shot and the
    /// fired shot leave from the same place - a round fired from the hull's origin
    /// is at ground level, and that is a hit on the ground.
    /// </summary>
    public static Vec3 launch_geometry(World world, int eid, int arm, WeaponDef wd,
                                       float yaw, float pitch,
                                       out float tube_pitch, out float right, out float up)
    {
        var e = world.ecs;
        var rack = wd.rack;
        float elev = rack is not null ? rack.elev : 0f;
        tube_pitch = rack is not null && rack.bolted ? elev : pitch + elev;
        right = 0f;
        up = 0f;
        var origin = e.fv("pos").get3(eid);
        int etype = e.uv("etype")[eid];
        if (etype == Defs.ETYPE_APC)
        {
            // the carrier's bore hangs on its trunnion, not on the crew's eye: the
            // mouth is the trunnion's place plus the bore along the line it is laid
            // on, which is where the model draws the end of the barrel.  The crew's
            // eye and a mech arm's reach are both wrong for this hull.
            var dir = MathUtil.dir_from(yaw, tube_pitch);
            var trunnion = new Vec3(
                origin.x + MathF.Cos(yaw) * Defs.APC_TRUNNION_FWD,
                origin.y + Defs.APC_TRUNNION_UP,
                origin.z + MathF.Sin(yaw) * Defs.APC_TRUNNION_FWD);
            return trunnion + dir * Defs.APC_BORE_LEN;
        }
        // where the bore ends, in order of who knows best: the weapon itself (the
        // 105 mm's barrel runs 5 m past its receiver), then its rack (a launcher of
        // tubes ends at the mouth of the tubes), then the kind's figure.
        float reach;
        if (wd.reach is not null) reach = wd.reach.Value;
        else if (rack is not null) reach = rack.mouth;
        else if (Defs.MECH_ARM_REACH.TryGetValue(wd.kind, out float r)) reach = r;
        else reach = 1.8f;
        if (etype != Defs.ETYPE_MECH)
        {
            // a man's weapon is carried at his shoulder: the mouth is the mount
            // (`aim_of`, which is also where the crew looks from) plus the bore's own
            // length along the line it is laid on.  The hull's origin is at ground
            // level, and a round that starts there is a hit on the ground in the
            // first metre of its leg (`ground_hits_many`).
            var (mount, _, _) = aim_of(world, eid);
            var dir = MathUtil.dir_from(yaw, tube_pitch);
            return mount + dir * FOOT_REACH;
        }
        if (rack is not null)
        {
            // `mag` is the magazine's size, `mag[eid, arm]` the pre-shot count here -
            // the caller takes the round off the top after this call
            (right, up) = Defs.rack_tube(wd.mag - e.iv("mag").get(eid, arm), rack);
        }
        return MathUtil.muzzle_point(origin, yaw, arm == 0 ? Defs.MOD_LEFT : Defs.MOD_RIGHT,
                                     tube_pitch, reach, right, up);
    }

    /// <summary>Spawn the projectile(s) of one trigger pull.
    ///
    /// The random draws are, per round of a salvo: one `gauss` for the yaw, one
    /// `gauss` for the pitch, then one `random()` for the round's own seed - in
    /// that order, because the battle is a replay of this sequence.
    /// Returns false when a seeker has neither a visible track nor a usable shooter belief.</summary>
    /// <param name="orbit">the point a loitering round circles while it searches, as
    /// this shot's aim point on the ground: the hull it was fired at, or the town
    /// `Systems/AI/Behaviors/AiDisperse.cs` aimed a crew at.  Null asks for the default below - the
    /// ground the shooter's own
    /// cross named (`Player.aim_ground`), and failing that the bore's bearing out to
    /// `Defs.DRONE_REACH`.</param>
    public static bool fire(World world, int eid, int arm, int wid, WeaponDef wd, int target = -1,
                            Vec3? orbit = null)
    {
        var e = world.ecs;
        var (yaw, pitch) = bore_of(world, eid);

        int kind = kind_id(wd.kind);
        int n = Math.Max(1, wd.salvo);
        float life = wd.life;

        // the mouth the round leaves, and the pitch its tubes are actually laid at
        // (`launch_geometry`: the rack's own elevation, the barrel's reach, the
        // tube the next round is in)
        var origin = launch_geometry(world, eid, arm, wd, yaw, pitch,
                                     out float pitch_tube, out _, out _);
        pitch = pitch_tube;

        // Direct fire is zeroed: the barrel is held off for the drop so the round
        // meets the sight line at the setting the gun carries.  Two settings, one
        // law (`Core/FireControl.cs`): a pilot's is the range he dialled in, which
        // keeps his reticle still while it crosses a crest; a crew has no reticle to
        // read, so its fire control solved the elevation for the target itself and
        // left it in `aim_elev`.  `bias` is the launcher's mechanical sighting and
        // is absorbed by the solution; guided rounds keep it.
        float? zero = null;
        if (kind == 0 || kind == 1)
        {
            if (world.players.TryGetValue(e.iv("owner")[eid], out var pl))
                zero = Ballistics.zero_at(origin, yaw, pitch, wd, pl.zero_range);
            else if (e.arch_of(eid)?.keyset.Contains("aim_elev") == true)
                zero = e.fv("aim_elev").get(eid, arm);
            else
                // an ownerless hull with no fire control is a *scripted* shooter (a
                // harness puppet, a mode's fixture): its gun holds the default sight
                // setting, exactly like a pilot who never touched the dial
                zero = Ballistics.zero_at(origin, yaw, pitch, wd, Defs.ZERO_DEFAULT);
        }

        // A seeker leaves on the shooter's best available belief: direct observation,
        // then the shared datalink track, then the existing memory estimate.  The
        // round owns the same `tgt_mem / tgt_vel` seed in all three cases.
        Vec3? mem = null, memv = null;
        bool usable = true;
        if (kind == 3 && target >= 0)
        {
            var roof = Head.deck(world, target);
            var src = Visibility.source(world, eid, target, roof);
            if (src == VisibilitySource.Direct)
            {
                mem = roof;
                memv = e.fv("vel").get3(target);
            }
            else if (src == VisibilitySource.Datalink
                     && Datalink.remember(world, e.uv("faction")[eid], target) is { } row)
            {
                // the side remembers it but this arm cannot see it: the seed is the last
                // known track, not the live one
                mem = Head.deck(row.pos, Head.height_of(world, target));
                memv = row.vel;
            }
            else if (world.players.TryGetValue(e.iv("owner")[eid], out var shp))
            {
                if (shp.belief_id == target && world.tick - shp.belief_tick <= 15
                    && MathUtil.dist(shp.belief_pos, origin) <= Defs.lock_range(wd) * 1.5f)
                {
                    mem = shp.belief_pos;
                    memv = shp.belief_vel;
                }
                else usable = false;
            }
            else if (e.has(eid, "ai_tgt") && (int)e.fv("ai_tgt").get(eid, 7) != 0
                     && e.fv("ai_tgt").get(eid, 6) <= AI.Crew.MEMORY)
            {
                // [x, y, z, vx, vy, vz, age, etype]: the point the crew believes the
                // hull is at, lifted to the deck the seeker dives on
                var b = e.fv("ai_tgt");
                int bt = (int)b.get(eid, 7);
                float bh = Defs.UNIT_DEFS.TryGetValue(bt, out var bud) ? bud.height : 6f;
                mem = new Vec3(b.get(eid, 0), b.get(eid, 1) + Defs.AIM_ROOF * bh, b.get(eid, 2));
                memv = new Vec3(b.get(eid, 3), b.get(eid, 4), b.get(eid, 5));
            }
            else usable = false;
        }
        if (!usable) return false;

        // A beam rider is handed the laser channel it will ride: the one already
        // laid on its target, or a fresh one (`Systems/Beams.cs`).  The rounds of
        // one salvo share it - the beam is a line, and the code in it says which
        // round is on which line.
        int beam = wd.kind == "saclos" ? Beams.lay(world, eid, target) : -1;

        // A loitering round circles one point for its whole life: the hull it was
        // fired at when it had a lock, the town a crew was aimed at, or - aimed at nothing
        // in particular - the ground the pilot's centre cross is standing on, as his
        // own client measured it (`in.dg`).  With no point on the wire the bearing out
        // to `Defs.DRONE_REACH` answers instead, which is the same distance the client
        // caps its own measurement at, so the two rules meet.  Only the plan position
        // is carried; the height is the terrain-following law's business.
        Vec3? circle = null;
        if (wd.kind == "drone")
        {
            Vec3 o;
            if (orbit is Vec3 given) o = given;
            else if (target >= 0) o = Head.deck(world, target);
            else o = aimed_ground(world, eid)
                     ?? origin + MathUtil.dir_from(yaw, 0f) * Defs.DRONE_REACH;
            circle = new Vec3(o.x, 0f, o.z);
        }

        for (int k = 0; k < n; k++)
        {
            float sp = wd.spread * (k == 0 ? 1f : 0.6f);
            float dy = yaw + world.rng.gauss(0f, sp);
            // `bias` is the mechanical elevation the launcher is sighted at: the
            // rocket pod is tilted up so its slow round meets the cannon at 1 km
            float dp = (zero is null ? pitch + wd.bias : zero.Value)
                       + world.rng.gauss(0f, sp);
            var d = MathUtil.dir_from(dy, dp);
            // the round's component set - which pool, which tag, whether it
            // carries a seeker - is decided once, in the factory
            world.spawn_round(eid, e.uv("faction")[eid], wid, kind,
                              origin, new Vec3(d.x * wd.vel, d.y * wd.vel, d.z * wd.vel),
                              life, target, beam, mem, memv, circle);
        }
        world.emit("shot", ("x", origin.x), ("y", origin.y), ("z", origin.z),
                   ("wid", wid), ("eid", eid), ("arm", arm));
        return true;
    }

    /// <summary>The ground the shooter's centre cross stood on when the trigger went
    /// down, or null when he named none: his client leaves the point out for a cross
    /// in the sky or off the field, and a point further than `Defs.DRONE_REACH` from
    /// the round's own hull did not come from this machine's cross - the client's walk
    /// stops at that distance, so the slack here is the hull's own motion between the
    /// measurement and the shot.</summary>
    private static Vec3? aimed_ground(World world, int eid)
    {
        if (!world.players.TryGetValue(world.ecs.iv("owner")[eid], out var pl)) return null;
        if (pl.aim_ground is not (float x, float z)) return null;
        var pos = world.ecs.fv("pos").get3(eid);
        if (MathUtil.dist2d(pos.x, pos.z, x, z) > Defs.DRONE_REACH * 1.05f) return null;
        return new Vec3(x, 0f, z);
    }
}

/// <summary>The arms of one hull, and the trigger that asks them to fire: what each
/// arm carries, what is left of it, its cooldown and reload, whether it is still
/// bolted on, and whose lock a missile weapon takes.  Two arms per row.
/// </summary>
public sealed class WeaponColumns : Columns<WeaponRow>
{
    public float[] cool = null!, reload_t = null!;
    public int[] mag = null!, ammo = null!;
    public byte[] weapon = null!, trigger = null!, trigger_prev = null!;
    public int[] owner = null!, target = null!;
    /// <summary>Bound where the hull owns arms; null for a man or a carrier.</summary>
    public float[]? arm_hp;

    public static readonly string[] names =
    {
        "unit", "weapon", "cool", "reload_t", "mag", "ammo",
        "trigger", "trigger_prev", "owner", "target",
    };

    public WeaponColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        cool = g.f("cool"); reload_t = g.f("reload_t");
        mag = g.i("mag"); ammo = g.i("ammo");
        weapon = g.u8("weapon"); trigger = g.u8("trigger");
        trigger_prev = g.u8("trigger_prev");
        owner = g.i("owner"); target = g.i("target");
        arm_hp = g.has("arm_hp") ? g.f("arm_hp") : null;
    }

    public override WeaponRow row(int i) => new WeaponRow(this, i);
}

/// <summary>One hull's arms and the pull that asks them to fire.  Each arm is a lane
/// pair (`arm * 2`), and the questions the firing pass asks are the row's own.
/// </summary>
public readonly struct WeaponRow : IRow<WeaponColumns>
{
    private readonly WeaponColumns _c;
    public readonly int i;

    public WeaponRow(WeaponColumns c, int i) { _c = c; this.i = i; }

    public WeaponColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    /// <summary>The trigger bits: bit 0 the left arm, bit 1 the right.</summary>
    public byte trigger => _c.trigger[i];
    /// <summary>Last tick's bits: a released trigger is what re-arms a semi automatic
    /// arm, so the edge is part of the state.</summary>
    public ref byte trigger_prev => ref _c.trigger_prev[i];

    /// <summary>The pilot this hull belongs to, or -1 for a machine nobody flies.</summary>
    public int owner => _c.owner[i];
    /// <summary>The AI's own belief (`Systems/AI/Sense.cs`): what a lock weapon on a
    /// hull nobody is driving takes its lock from.</summary>
    public int belief => _c.target[i];

    /// <summary>Which weapon this arm carries.</summary>
    public int wid(int arm) => _c.weapon[i * 2 + arm];

    /// <summary>Whether the trigger asks this arm to fire this tick.</summary>
    public bool pulling(byte trig, int arm) => ((trig >> arm) & 1) != 0;

    /// <summary>Whether this arm answers the pull: not reloading, loaded, not shot
    /// off, off cooldown, and not still holding an edge a semi automatic arm has
    /// already spent.  An empty magazine with a drum behind it starts the reload here,
    /// which is why the question is the row's and not the loop's.</summary>
    public bool ready(int arm, bool just_reloaded)
    {
        int k = i * 2 + arm;
        if (_c.reload_t[k] > 0f) return false;                 // still reloading
        if (just_reloaded) return false;                       // finished this very tick
        int wid = _c.weapon[k];
        if (wid == Defs.WID_NONE) return false;
        if (_c.arm_hp is not null && _c.arm_hp[k] <= 0f) return false;   // shot off
        var wd = Defs.WEAPONS[wid];
        // semi automatic arms fire once per pull: the trigger has to be released and
        // pressed again, holding it does nothing
        if (wd.semi != 0 && ((_c.trigger_prev[i] >> arm) & 1) != 0) return false;
        if (_c.mag[k] <= 0)
        {
            if (_c.ammo[k] > 0) _c.reload_t[k] = wd.reload;
            return false;
        }
        // a hair of float dust left over from the tick subtraction must not cost a
        // whole tick: 600 rpm on a 30 Hz clock is exactly 3 ticks, and 0.1 - 3 * dt
        // rounds to a positive 1e-9
        return !(_c.cool[k] > 1e-4f);
    }
}

/// <summary>The countdown half of a hull's arms: how long until each may fire, how
/// long until its reload lands, and what the reload is refilled from.  No trigger, no
/// owner - this pass only counts down, which is why it is its own schema.
/// </summary>
public sealed class CountdownColumns : Columns<CountdownRow>
{
    public float[] cool = null!, reload_t = null!;
    public int[] mag = null!, ammo = null!;
    public byte[] weapon = null!;

    public static readonly string[] names = { "cool", "reload_t", "mag", "ammo", "weapon" };

    public CountdownColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        cool = g.f("cool"); reload_t = g.f("reload_t");
        mag = g.i("mag"); ammo = g.i("ammo"); weapon = g.u8("weapon");
    }

    public override CountdownRow row(int i) => new CountdownRow(this, i);
}

/// <summary>The countdown half of a hull's arms: how long until each may fire, how
/// long until its reload lands, and what the reload is refilled from.  No trigger and
/// no owner, which is why it is its own schema.</summary>
public readonly struct CountdownRow : IRow<CountdownColumns>
{
    private readonly CountdownColumns _c;
    public readonly int i;

    public CountdownRow(CountdownColumns c, int i) { _c = c; this.i = i; }

    public CountdownColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    /// <summary>One tick of both arms.  True for an arm whose reload landed on this
    /// tick: the magazine is refilled here and the arm keeps off the trigger for the
    /// rest of it.</summary>
    public bool tick(int arm, float dt)
    {
        int k = i * 2 + arm;
        if (_c.cool[k] > 0f) _c.cool[k] = MathF.Max(0f, _c.cool[k] - dt);
        if (_c.reload_t[k] <= 0f) return false;
        _c.reload_t[k] -= dt;
        if (_c.reload_t[k] > 0f) return false;
        int take = Math.Min(Weapons.MAG_OF[_c.weapon[k]], _c.ammo[k]);
        _c.mag[k] = take;
        _c.ammo[k] -= take;
        _c.reload_t[k] = 0f;
        return true;
    }
}
