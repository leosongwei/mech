// The world: owns the ECS, the terrain, the players and the system pipeline.
//
// Ported from `backend/server/world.py` (Player lives here too, exactly as it
// does there).

namespace Mech.Server;

/// <summary>One connected pilot and everything the server knows about him.</summary>
public sealed class Player
{
    public int pid;
    public string name;
    public int faction;
    public int mech = -1;                    // entity id, -1 while dead
    public float money = 600f;
    public int kills;
    public int deaths;
    public float respawn;
    public (float x, float z)? death_pos;    // where the hull died
    public float in_yaw;
    public float in_pitch;
    public (float x, float z) in_move = (0f, 0f);
    public (bool left, bool right) fire = (false, false);
    public int lock_target = -1;             // the hull the reticle is ringing
    // the pilot's own belief about the hull his cross has named (`systems/belief.js`
    // on the client): where this machine thinks it is and how fast it is going.  A
    // seeker round is launched at what its shooter *knows*, so the machine that knows
    // hands it over with the trigger - `Weapons.fire` seeds the round from here, and
    // the round's own seeker takes it from there
    public int belief_id = -1;
    public Vec3 belief_pos;
    public Vec3 belief_vel;
    public int belief_tick = int.MinValue;
    // the ground his centre cross is standing on, as his own client measured it
    // (`in.dg`): a loitering round fired with no lock circles this point, and the
    // round the field log carried is the one he aimed at.  Null when the cross is in
    // the sky or off the field, which is the client's own answer and not a puzzle for
    // the server to solve - `Weapons.fire` then takes the bearing out to
    // `Defs.DRONE_REACH`
    public (float x, float z)? aim_ground;
    public int[] loadout = (int[])Defs.DEFAULT_LOADOUT.Clone();
    public int last_seq;
    public int score;
    public float zoom = 1f;                  // optics magnification, mirrored for the IR seeker
    public float zero_range = Defs.ZERO_DEFAULT;   // sight setting, metres
    public float aspect = 16f / 9f;
    public bool smoke_q;                     // one press of Q, consumed by Systems/Smoke.cs
    public float smoke_cd;                   // seconds until the next pull is allowed
    public int smoke_charges = Defs.SMOKE_CHARGES;
    public bool god;                         // debug: ignore all damage to this pilot
    // the rearm job the pilot paid for: the priced lines, and how long the whole
    // thing took.  The countdown itself lives in the `work_remaining_time`
    // component on the mech (Systems/Rearm.cs); `work_total` is only what the
    // progress bar needs to draw a fraction against.  A `dict` in Python and a
    // plain map here: `Shop` builds the lines, the rearm panel prints them.
    public List<Dictionary<string, object?>>? work;
    public float work_total;

    public Player(int pid, string name, int faction)
    {
        this.pid = pid;
        this.name = name;
        this.faction = faction;
    }

    /// <summary>Drop the rearm job - it finished, the mech died, or a round
    /// restarted.</summary>
    public void end_work()
    {
        work = null;
        work_total = 0f;
    }
}

public sealed class World
{
    public Modes.Mode mode_mod;
    public string mode;
    public Terrain terrain;
    public ECS ecs = new();
    public Grid grid;
    public Rng rng = new();          // one stream per thread (Core/Rng.cs)
    public Dictionary<int, Player> players = new();
    public int next_pid = 1;
    public float time;
    public int tick;
    public int wave;
    public float wave_timer = 8f;
    public int winner = -1;
    public float end_timer;
    public List<Dictionary<string, object?>> events = new();
    // the names the kill feed says out loud: index 0 is "nameless" (a car, a man,
    // a base - they answer to their type), everything else is a crew drawn off
    // `Defs.AI_NAMES` or a pilot's callsign.  Deduplicated, so the table is
    // bounded by the pool however long the server runs.
    public List<string> names = new() { "" };
    private readonly Dictionary<string, int> _name_ids = new() { [""] = 0 };
    public float dt = 1f / 30f;              // last step, for a table built mid-tick
    public Systems.SweepScratch sweep = new();   // this tick's round legs
    public SphereTable? _sph;               // this tick's hit-sphere table
    public int _sph_tick = -1;
    public List<Town> towns;
    // every poly line a driver can be told to follow (`Core/Nav.cs`): the two
    // directions of each lane, each ending at the enemy command base, plus
    // whatever a mission plans (a raiding party's route, a way out of a town)
    public List<Route> routes = new();
    // this tick's guided rounds (`Systems/AI/Support/ThreatTable.cs`): one table per
    // tick, built by `Threats.run` and read by the alarm and the intercept aim
    public Systems.AI.ThreatTable? threats;
    public int _threat_tick = -1;
    // the alarm pass's reused tables (`Systems/AI/Suppress.cs`): one set per world, so
    // a tick allocates nothing once they have grown
    public Systems.AI.SuppressScratch? suppress;
    // what each side knows (`Core/Link.cs`): one table per faction, rebuilt every tick
    // by `Systems/Datalink.cs`, read by the sight wheel, the fire control, the wire,
    // the loitering munitions' target assignment and the loiter spacing
    public readonly LinkTable[] links = { new(), new() };
    // this tick's "who is out there", by entity id (`Systems/Sight/Scan.cs`): the
    // faction of every hull that may be fought (-1 for anything else), its type, and
    // whether an IR seeker can lock it.  Rebuilt on the first sight question of the
    // tick and shared by every head that asks - crew and round alike
    public sbyte[] scan_fac = Array.Empty<sbyte>();
    public byte[] scan_etype = Array.Empty<byte>();
    public byte[] scan_lock = Array.Empty<byte>();
    public int scan_tick = -1;
    public int[] lane_routes = Array.Empty<int>();
    public List<List<(float x, float z)>> lanes;
    public List<List<(float x, float z)>> lanes_rev;
    public Dictionary<int, int> base_entity = new();
    public object? targets;                 // range mode only
    public object? interceptor;             // range mode only: the missile post
    public List<Action<World, float>> systems = new();

    /// <summary>The tick's RNG draw for anything that needs a float in [0,1) -
    /// kept as a method so the draw order stays visible at the call site.</summary>
    public float rand() => rng.random();

    public World(int seed = 11, string mode = "battle")
    {
        mode_mod = Modes.Modes.get(mode);
        this.mode = mode_mod.name;
        terrain = mode_mod.terrain(seed);
        Components.register(ecs);
        grid = new Grid(terrain.w * Terrain.TILE, terrain.d * Terrain.TILE);
        towns = terrain.towns;
        lanes = terrain.lanes;
        lanes_rev = new List<List<(float x, float z)>>();
        foreach (var l in terrain.lanes)
        {
            var rev = new List<(float x, float z)>(l);
            rev.Reverse();
            lanes_rev.Add(rev);
        }
        mode_mod.setup(this);
        register_routes();
        // the mode's fixtures are built outside a tick, so their spawns are committed
        // here: every reader of `world.interceptor`, `world.base_entity` and the rest
        // gets an id whose row exists
        ecs.commit();
        _build_pipeline();
    }

    /// <summary>The poly line a hull of `faction` on `lane` marches down: the lane
    /// in its own direction, plus the enemy command base as its last point.
    ///
    /// Appending the base is what removes the old "the lane has run out, head for
    /// the base" branch from the drivers: a route always ends somewhere, and the
    /// mark a cursor leaves past the end is simply the base.
    ///
    /// Registered before anything else so `lane_routes` is a stable table; a
    /// mission's routes (`Nav.add`) take the slots after it and are recycled when
    /// the party is gone.</summary>
    public void register_routes()
    {
        routes.Clear();
        lane_routes = new int[lanes.Count * 2];
        for (int lane = 0; lane < lanes.Count; lane++)
        {
            for (int k = 0; k < 2; k++)
            {
                int faction = k == 0 ? Defs.FACTION_RED : Defs.FACTION_BLUE;
                var pts = faction == Defs.FACTION_BLUE ? lanes_rev[lane] : lanes[lane];
                var line = new List<(float x, float z)>(pts.Count + 1);
                line.AddRange(pts);
                line.Add(terrain.bases[1 - faction]);
                lane_routes[lane * 2 + k] = Nav.add(this, line);
            }
        }
    }

    /// <summary>The lane route for a hull, or -1 on a map with no lanes (the
    /// range): there a crew is given a point instead (`nav_x` / `nav_z`).</summary>
    public int lane_route(int faction, int lane)
    {
        if (lanes.Count == 0) return -1;
        int i = (lane % lanes.Count) * 2 + (faction == Defs.FACTION_BLUE ? 1 : 0);
        return lane_routes.Length == 0 ? -1 : lane_routes[i];
    }

    // ------------------------------------------------------------------
    // setup
    // ------------------------------------------------------------------
    public void _build_pipeline()
    {
        systems = new List<Action<World, float>>
        {
            Systems.Rearm.run, Systems.PlayerInput.run, Systems.Datalink.run,
            // the picture is this tick's, so the side's decisions are made off it before
            // anything reads a lock: which round goes after which contact, and where the
            // rounds with nothing to do really circle (`Systems/Targeting.cs`,
            // `Systems/Spacing.cs`)
            Systems.Targeting.run, Systems.Spacing.run,
        };
        systems.AddRange(mode_mod.pre_systems());
        // the crews have said where they are looking (player_input, the mode's
        // own AI); the machines now slew towards it, so `yaw` / `pitch` are the
        // laid gun by the time anything fires or draws
        systems.AddRange(new Action<World, float>[]
        {
            Systems.Gunnery.run, Systems.Locking.run, Systems.Smoke.run, Systems.Weapons.run,
            // a hull that was put down overlapping a structure has nowhere to step
            // (`Systems/Unstick.cs`): it is put back on the nearest clear ground
            // before a driver reads its place, and it drives off from there
            Systems.Unstick.run,
            // one driver per chassis (`Systems/Movement/`): each reads the crew's
            // intent (`nav_*`) and writes `vel_cmd`, `vel` and `pos` for its own rows.
            // The mech is a chain of five laws (`Systems/Movement/Mech/`): the command
            // and the legs, the push, the hill's pull, the drag that limits it, and
            // the ground it is all laid on - so a mech is an engine on legs and a car
            // is still a throttle
            Systems.Movement.Foot.run,
            Systems.Movement.Mech.Steer.run,
            Systems.Movement.Mech.Thrust.run, Systems.Movement.Mech.Slope.run,
            Systems.Movement.Mech.Drag.run, Systems.Movement.Mech.Ground.run,
            Systems.Movement.Vehicle.run,
            // the tick's hit spheres: built here because `movement` has already
            // moved the hulls (a unit's `pos` is the end of its tick, `prev` is
            // `pos - vel*dt`) and the flight systems have not moved the missiles yet
            // (a missile's `pos` is the start of the tick, its displacement is
            // predicted from its velocity)
            Systems.Sweep.Spheres.run,
            // the laser designator: the beams a SACLOS round rides, tracked on the
            // positions the drivers have just finished writing and published for
            // the flights below (`Systems/Beams.cs`)
            Systems.Beams.run,
            // battery and wire, settled before anything moves
            Systems.Flights.Expire.run,
            // the record re-armed and the flight state zeroed, once, for every round
            Systems.Flights.Arm.run,
            // a bullet is a parabola and integrates itself
            Systems.Flights.Ballistic.run,
            // what each round is looking at, settled before anything flies at it: the
            // search or the stare, the head turned to it at its own rate, and the lock
            // read off the aperture that came out.  The crew's half of the same three
            // systems ran in the AI block, before the crews aimed (`Systems/Sight/`)
            Systems.Flights.SeekerStare.run, Systems.Flights.LoiterSearch.run,
            Systems.Slew.round, Systems.Seeker.run,
            // ...and what a round does with the aperture that came out: a top attack
            // re-picks a hull for itself, a loitering munition reports what it sees and
            // leaves the picking to the side (`Systems/Acquire.cs`, `Systems/Recon.cs`)
            Systems.Acquire.run, Systems.Recon.run,
            // what a guided round wants this tick, in the wing's units: no demand
            // for an unguided rocket, which is why it has no pass here.  The loiter
            // round is the one that also searches: its law takes the lock it flies at
            Systems.Flights.Guidance.Top.run, Systems.Flights.Guidance.Saclos.run,
            Systems.Flights.Guidance.Loiter.run,
            // the airframe, seven stages over one accumulator: two derivations, four
            // forces that only add to `acc`, and the one integration that spends it.
            // A loitering round owns none of these columns and is out of all seven
            Systems.Flights.Airflow.run,
            Systems.Flights.AoA.run,
            Systems.Flights.Lift.run, Systems.Flights.Drag.run,
            Systems.Flights.Thrust.run, Systems.Flights.Gravity.run,
            Systems.Flights.Integrate.run,
            // ...and the munition's own flight: a rigid body with an autopilot, four
            // steps to the tick, its own leg published for `FirstHit` at each step
            // (`Systems/Flights/Body.cs`)
            Systems.Flights.Body.run,
            // what each leg ran into.  These only write `first_hit_record`, so the
            // order they run in decides the cost of a compare and nothing else
            Systems.FirstHit.Ground.run,
            Systems.FirstHit.Structures.run,
            Systems.FirstHit.Units.run,
            Systems.FirstHit.Fuse.run,
            // the one reader of that record, and the only thing that ends a round
            Systems.Impact.run,
        });
        // the damage chain: a round and a burst both *write* hp where they land
        // (Combat.apply), the bursts are judged one system after the rounds that
        // made them, and only `mortality` decides that a hull has died - so no
        // system ever destroys an entity while walking its own list
        systems.AddRange(new Action<World, float>[]
        {
            // what came too close to a crew, between the two halves it reads: the
            // legs the flights above published, and the bursts `Blasts` is about to
            // judge and destroy (`Systems/AI/Suppress.cs`)
            Systems.AI.Suppress.run,
            Systems.Blasts.run, Systems.Mortality.run, Systems.Economy.run, Systems.Debris.run,
        });
        systems.AddRange(mode_mod.post_systems());
    }

    // ------------------------------------------------------------------
    // entity factories
    // ------------------------------------------------------------------
    /// <summary>Build one hull.
    ///
    /// `crew` is who drives it: an AI crew gets the `ai_crew` tag plus its
    /// platform tag (`mech_ai` / `foot_ai`; a wheeled hull already carries
    /// `vehicle` from its own type), which is what puts it in the AI systems'
    /// queries.  A hull built with `crew: false` is a puppet - a target, a scripted
    /// shooter - and it is out of every AI pass by construction rather than by a
    /// per-row test (`Systems/AI/Support/Tags.cs`).
    ///
    /// `extra` is what a *mission* adds on top of that: the `raider` tag, or the
    /// `front_mission` + `crew_engage` pair a lane hull needs.
    ///
    /// `yaw` is the heading it is born facing; without one it draws a random heading.
    /// `init` is what a caller adds to the row after the factory's own writes - the
    /// mission columns a lane hull or a raider needs.
    ///
    /// The returned id is a *reserved* id (`ECS.create`): the entity exists from the
    /// end of the pass that built it on, so nothing may read its columns before then.
    /// </summary>
    public int spawn_unit(int etype, int faction, float x, float z, int owner = -1,
                          int[]? weapons = null, float hp_scale = 1f,
                          int lane = -1, string[]? extra = null, bool crew = true,
                          float? yaw = null, Action<int>? init = null)
    {
        var e = ecs;
        var d = Defs.UNIT_DEFS[etype];
        // the component set *is* the entity's type, and it is decided once, here:
        // the shared bundle plus the tags this etype declares (`unit`, `combat`,
        // `moves`...), which is what every system queries instead of switching on
        // `etype`.  `extra` is what a *mission* adds on top of the type - the
        // `raider` tag and the plan it is executing (Modes/Battle/Raids.cs).
        var comps = new List<string>(etype == Defs.ETYPE_CIV
            ? Components.CIV_COMPS : Components.UNIT_COMPS);
        bool arms = d.arms is { Length: > 0 };
        if (arms) comps.AddRange(Components.ARM_COMPS);
        // a launcher that can fire a beam rider carries the laser's four channels
        // (`Systems/Beams.cs`), declared by the type the same way `arms` is
        if (d.tags.Contains("designator")) comps.AddRange(Components.BEAM_COMPS);
        // the invariant a system may rely on (Components.cs): everything that
        // moves owns a place and a velocity, and a hull owns the intent too.
        // Asserted at the factory so a new entity type that forgets one dies at
        // its first spawn, not in a missile seeker three weeks later.
        if (!comps.Contains("pos") || !comps.Contains("vel"))
            throw new InvalidOperationException("a unit must own pos and vel");
        if (d.tags.Contains("moves") && !comps.Contains("vel_cmd"))
            throw new InvalidOperationException("a mover must own vel_cmd");
        comps.AddRange(d.tags);
        if (crew)
        {
            comps.Add("ai_crew");
            if (arms) comps.Add("mech_ai");
            else if (d.tags.Contains("person")) comps.Add("foot_ai");
            comps.AddRange(Components.CREW_FCS_COMPS);
            comps.AddRange(Components.OPTIC_COMPS);
            // a warning receiver is an instrument on a machine's roof: a man has none,
            // so his crew carries no wheel for a near miss, a laser or a sighting
            // (`Systems/AI/Support/Wheel.cs`, `Components.ALARM_COMPS`)
            if (!d.tags.Contains("person")) comps.AddRange(Components.ALARM_COMPS);
            // a mech's crew is the one crew that runs missions of its own: the task
            // queue and the supply state live in its components (`Systems/AI/Tasks/`).
            // A carrier's crew keeps the lane behaviour it has always had and a man
            // carries no queue at all, which is a component-set difference and not a
            // per-row test.
            if (arms) comps.AddRange(Components.AI_TASK_COMPS);
        }
        if (extra != null) comps.AddRange(extra);
        // everything the row is made of is decided here, in the caller's order: the
        // yaw draw, the name pool and the loadout are three draws on the tick's
        // serial stream, and `create` queues only the writes that follow
        float drawn = rng.random() * MathUtil.TAU;
        float face = yaw ?? drawn;
        float h = terrain.height_at(x, z);
        int path_i = lane >= 0 ? lane_index_near(lane, x, z, faction) : 0;
        int route = crew && d.tags.Contains("moves") && lane >= 0 ? lane_route(faction, lane) : -1;
        int name = -1;
        if (arms)
        {
            if (owner >= 0 && players.ContainsKey(owner)) name = name_id(players[owner].name);
            else if (owner < 0) name = name_id(Defs.ai_name(rng));
        }
        int[] ws = weapons ?? (arms ? Defs.ai_loadout(rng) : d.weapons);
        var eye = crew ? Systems.Head.eye_of(new Vec3(x, h, z), etype, face, d.height) : default;
        float hp = d.hp * hp_scale;
        return e.create(comps, id =>
        {
            var pos = e.row_f(id, "pos", out int row);
            pos[row * 3] = x; pos[row * 3 + 1] = h; pos[row * 3 + 2] = z;
            e.fv("vel").set3(id, 0f, 0f, 0f);
            e.fv("vel_cmd").set3(id, 0f, 0f, 0f);
            e.fv("yaw")[id] = face;
            e.fv("turret_yaw")[id] = face;
            e.fv("leg_yaw")[id] = face;
            e.fv("pitch")[id] = 0f;
            // the sight starts on the hull's own line of sight, or a fresh mech would
            // swing its hull round to nothing on its first tick
            e.fv("sight_yaw")[id] = face;
            e.fv("sight_pitch")[id] = 0f;
            // a crew's sight head starts looking level, the way the machine faces, so its
            // first search sector is one turn away and not a swing out of nowhere.  Its
            // three numbers are the platform's: the window a designator can hold a line in,
            // the type's own sight, and the one rate no platform branches on
            // (`Systems/Sight/`).
            if (crew)
            {
                e.fv("gaze").set(id, 0, face);
                e.fv("gaze").set(id, 1, 0f);
                e.fv("gaze_cmd").set(id, 0, face);
                e.fv("gaze_cmd").set(id, 1, 0f);
                e.fv("gaze_rate").set(id, 0, Systems.Slew.RATE);
                e.fv("gaze_rate").set(id, 1, Systems.Slew.RATE);
                e.fv("gaze_fov")[id] = Defs.BEAM_CONE;
                e.fv("gaze_reach")[id] = d.sight;
                e.fv("gaze_resolve")[id] = 0f;
                e.fv("gaze_eye").set3(id, eye);
            }
            e.uv("etype")[id] = (byte)etype;
            e.uv("faction")[id] = (byte)faction;
            e.iv("owner")[id] = owner;
            // one pool, and `hp <= 0` is the whole of "dead"; a hull with arms gets
            // one pool more per arm, which is the only difference there is
            e.fv("hp")[id] = hp;
            e.fv("hpmax")[id] = hp;
            if (arms)
            {
                var armv = e.fv("arm_hp");
                var armmax = e.fv("arm_hpmax");
                for (int k = 0; k < 2 && k < d.arms!.Length; k++)
                {
                    armv.set(id, k, d.arms[k] * hp_scale);
                    armmax.set(id, k, d.arms[k] * hp_scale);
                }
            }
            e.fv("armor").set(id, 0, d.dp);
            e.fv("armor").set(id, 1, d.de);
            // what the kill feed calls it.  A hull with `arms` is a crew - a pilot's
            // machine carries his callsign, an AI crew draws one off the pool; a car
            // or a man has no name and answers to its type ("APC", "INFANTRY").
            if (name >= 0) e.uv16("name_id")[id] = (ushort)name;
            for (int arm = 0; arm < 2; arm++)
            {
                int wid = ws[arm];
                var wd = Defs.WEAPONS[wid];
                e.uv("weapon").set(id, arm, (byte)wid);
                e.iv("mag").set(id, arm, wd.mag);
                e.iv("ammo").set(id, arm, wd.reserve);
            }
            e.uv("lane")[id] = (byte)(lane >= 0 ? lane : 255);
            // a unit that was given a lane starts on the stretch it spawned nearest
            // to - a car told to follow the lane from its first way point would drive
            // back to the base before setting off
            e.iv("path_i")[id] = path_i;
            e.uv("ai_state")[id] = 0;
            // a hull given a lane starts out following it (`Core/Nav.cs`): the crew
            // below only has to say how fast
            if (route >= 0) e.iv("nav_route")[id] = route;
            if (etype == Defs.ETYPE_CIV)
            {
                e.fv("home_x")[id] = x;
                e.fv("home_z")[id] = z;
            }
            init?.Invoke(id);
        });
    }

    /// <summary>Fire a round: the one place a projectile archetype is decided.
    ///
    /// The weapon's `kind` gives the tag (`Defs.KIND_TAGS`), `is_interceptable`
    /// gives the pool, and the seeker's memory goes on only the kind that has a
    /// seeker - so what a round *is* is its component set, exactly as a hull's
    /// type is.  Asserted here for the same reason `spawn_unit` asserts `pos`: an
    /// archetype built without `first_hit_record` would fly for ever, and one
    /// built without a pool could not be shot down.
    ///
    /// The credit (`proj_pid` / `proj_name` / `proj_etype`) is frozen at the
    /// muzzle: a round outlives the hull that fired it by a second to several, and
    /// its id can already belong to the wreck it left.</summary>
    /// <param name="beam">the designator channel a beam rider rides
    /// (`Systems/Beams.cs`), -1 for a round nobody is steering.</param>
    /// <param name="orbit">the point a loitering round is told to circle, seeded here and
    /// moved only when a target of its own vanishes (`Systems/Seeker.cs`).  The point it
    /// really circles starts here too and is then pushed aside by `Systems/Spacing.cs`.</param>
    public int spawn_round(int src, int faction, int wid, int kind, Vec3 pos, Vec3 vel,
                           float life, int target, int beam = -1,
                           Vec3? mem = null, Vec3? memVel = null, Vec3? orbit = null)
    {
        var e = ecs;
        var wd = Defs.WEAPONS[wid];
        bool pooled = Defs.is_interceptable(wid);
        var comps = new List<string>(pooled ? Components.MISSILE_COMPS
                                            : Components.PROJ_COMPS);
        if (Defs.has_seeker(wd))
        {
            comps.AddRange(Components.SEEKER_COMPS);
            comps.AddRange(Components.OPTIC_COMPS);
        }
        // a round that flies on a wing carries the airframe's own state
        if (Array.IndexOf(Defs.AIRFRAME_KINDS, wd.kind) >= 0)
            comps.AddRange(Components.AIRFRAME_EXTRA);
        // a beam rider rides one line of its launcher's laser, and the line is
        // encoded in the beam: that is what lets four rounds be steered at once
        if (wd.kind == "saclos") comps.AddRange(Components.BEAM_ROUND_COMPS);
        // a loitering round owns the point it circles and the whole body frame, and
        // that set replaces the point-mass airframe above rather than extending it
        if (wd.kind == "drone") comps.AddRange(Components.MUNITION_COMPS);
        if (Defs.KIND_TAGS.TryGetValue(wd.kind, out var tags)) comps.AddRange(tags);
        if (!comps.Contains("first_hit_t"))
            throw new InvalidOperationException("a round must own first_hit_record");
        if (pooled && !comps.Contains("hp"))
            throw new InvalidOperationException("an interceptable round must own a pool");
        // the credit and the memory are frozen here, at the muzzle, while the
        // shooter's row is still in the state the shot was fired in; `create` queues the
        // writes that follow, and the weapons pass lays them down when it ends, so the
        // flights below give this round its first metre on the tick it is fired
        int src_pid = e.iv("owner").get(src, 0);
        ushort src_name = e.uv16("name_id").get(src, 0);
        byte src_etype = e.uv("etype").get(src, 0);
        float seed = rng.random();
        bool memory = pooled && Defs.has_seeker(wd) && target >= 0 && e.is_alive(target);
        var mem_pos = memory ? mem ?? Systems.Head.deck(this, target) : default;
        var mem_vel = memory ? memVel ?? e.fv("vel").get3(target) : default;
        byte beam_ch = (byte)Math.Max(0, beam);
        return e.create(comps, pid =>
        {
            e.fv("pos").set3(pid, pos);
            e.fv("vel").set3(pid, vel);
            e.uv("faction")[pid] = (byte)faction;
            e.uv("proj_kind")[pid] = (byte)kind;
            e.uv("proj_wid")[pid] = (byte)wid;
            e.fv("proj_life")[pid] = life;
            e.iv("proj_src")[pid] = src;
            e.iv("proj_pid")[pid] = src_pid;
            e.uv16("proj_name")[pid] = src_name;
            e.uv("proj_etype")[pid] = src_etype;
            // where it left from, frozen with the credit: the hull it was fired from
            // drives on, dies, and turns to a wreck while this round is in the air
            e.fv("proj_origin").set3(pid, pos);
            e.fv("proj_age")[pid] = 0f;
            e.fv("proj_seed")[pid] = seed;
            e.fv("proj_trav")[pid] = 0f;
            e.iv("target")[pid] = target;
            if (comps.Contains("beam_ch")) e.uv("beam_ch")[pid] = beam_ch;
            // a seeker's head: its nose, the cone its own optics work in, and the reach of
            // the shot that carried it.  A loitering munition resolves a hull by the
            // fraction of its view it fills; a top attack only has to have one in front of
            // it, and its reach is the shot's own lock range
            if (Defs.has_seeker(wd))
            {
                bool drone = wd.kind == "drone";
                float fov = drone ? Defs.DRONE_HALF_FOV : Defs.SEEKER_CONE;
                float rate = drone ? Defs.DRONE_GAZE_RATE : Defs.SEEKER_GAZE_RATE;
                e.fv("gaze").set(pid, 0, 0f);
                e.fv("gaze").set(pid, 1, 0f);
                e.fv("gaze_cmd").set(pid, 0, 0f);
                e.fv("gaze_cmd").set(pid, 1, 0f);
                e.fv("gaze_rate").set(pid, 0, rate);
                e.fv("gaze_rate").set(pid, 1, rate);
                e.fv("gaze_fov")[pid] = fov;
                e.fv("gaze_reach")[pid] = drone ? Defs.DRONE_REACH
                                                : Defs.lock_range(wd);
                e.fv("gaze_resolve")[pid] = drone ? Defs.DRONE_SIGHT_AREA : 0f;
                e.fv("gaze_eye").set3(pid, pos);
            }
            if (orbit is not null)
            {
                e.fv("orbit").set3(pid, orbit.Value);
                e.fv("orbit_act").set3(pid, orbit.Value);
            }
            // a round with an attitude leaves the tube with its wing level and its nose
            // on the launch velocity.  From here on its attitude is its own state: the
            // autopilot deflects the surfaces and the moments turn it
            // (`Systems/Flights/Body.cs`)
            if (comps.Contains("attitude"))
            {
                var att = e.row_f(pid, "attitude", out int arow);
                Quat.look(vel.len > 1e-6f ? vel.unit : Quat.FWD, Quat.UP).store(att, arow);
            }
            if (pooled)
            {
                e.fv("hp")[pid] = wd.aim_hp;
                e.fv("hpmax")[pid] = wd.aim_hp;
                e.fv("armor").set(pid, 0, wd.aim_dp);
                e.fv("armor").set(pid, 1, wd.aim_de);
            }
            // the seeker leaves the launcher already knowing what it is looking at,
            // and how fast that thing was going: from here on the round owns the
            // lock, and its memory is what carries it through a lock cut before the
            // first tick of flight.  `mem` / `memVel` are what the *shooter* knew -
            // his own belief about the hull, which is the walked point when his
            // sight had lost it (`Weapons.fire`, a pilot's `Player.belief_*`); a
            // round with no shooter's belief to carry starts on the hull itself
            if (memory)
            {
                e.fv("tgt_mem").set3(pid, mem_pos);
                e.fv("tgt_vel").set3(pid, mem_vel);
            }
        });
    }

    public int spawn_mech(Player player)
    {
        player.smoke_charges = Defs.SMOKE_CHARGES;
        player.smoke_cd = 0f;
        player.smoke_q = false;
        player.end_work();
        // the machine comes back as the standard pair whatever the last one
        // carried: equipment is lost with the hull, so a bought 105 mm is a thing
        // to spend again after every death (see `Defs.DEFAULT_LOADOUT`)
        player.loadout = (int[])Defs.DEFAULT_LOADOUT.Clone();
        var spawn = mode_mod.mech_spawn(this, player);
        float x, z, yaw;
        if (spawn is null)
        {
            (x, z) = base_spawn(player.faction);
            yaw = rng.random() * MathUtil.TAU;
        }
        else
        {
            x = spawn.Value.x; z = spawn.Value.z; yaw = spawn.Value.yaw;
        }
        // a pilot's machine is nobody's crew: `crew: false` keeps it out of every
        // AI pass by construction (`Systems/AI/Support/Tags.cs`)
        int eid = spawn_unit(Defs.ETYPE_MECH, player.faction, x, z, owner: player.pid,
                             weapons: player.loadout, crew: false, yaw: yaw);
        player.mech = eid;
        player.respawn = 0f;
        player.death_pos = null;     // spent: the next death is its own
        return eid;
    }

    // ------------------------------------------------------------------
    // players
    // ------------------------------------------------------------------
    public Player add_player(string name)
    {
        var factions = new Dictionary<int, int> { [Defs.FACTION_RED] = 0, [Defs.FACTION_BLUE] = 0 };
        foreach (var p in players.Values)
            if (factions.ContainsKey(p.faction)) factions[p.faction]++;
        int faction = factions[Defs.FACTION_RED] <= factions[Defs.FACTION_BLUE]
            ? Defs.FACTION_RED : Defs.FACTION_BLUE;
        int pid = next_pid;
        next_pid += 1;
        var pl = new Player(pid, string.IsNullOrEmpty(name) ? $"PILOT-{pid}" : name, faction);
        if (mode_mod.fixed_faction is not null) pl.faction = mode_mod.fixed_faction.Value;
        pl.money = mode_mod.start_money;
        players[pid] = pl;
        spawn_mech(pl);
        return pl;
    }

    public void remove_player(int pid)
    {
        if (!players.TryGetValue(pid, out var pl)) return;
        players.Remove(pid);
        if (pl.mech >= 0 && ecs.alive[pl.mech]) ecs.mark_deleted(pl.mech);
        pl.mech = -1;
    }

    // ------------------------------------------------------------------
    // queries
    // ------------------------------------------------------------------
    /// <summary>Every entity the client draws as a unit row: hulls, wrecks, corpses.</summary>
    public int[] all_units() => ecs.query("etype", "hp");

    /// <summary>Hulls: everything a round can hit and everything that can be
    /// damaged.  Wrecks and corpses dropped their `unit` tag when they died, so
    /// they are not in here - no exclusion list needed.</summary>
    public int[] units() => ecs.query("unit");

    /// <summary>Fighters: the only things AI may target and the only things that
    /// hold a town.</summary>
    public int[] combat_units() => ecs.query("combat");

    public int[] lockable_units() => ecs.query("lockable");

    /// <summary>Hulls on a raiding mission: the ones the raid AI drives off the
    /// lanes.</summary>
    public int[] raiders() => ecs.query("raider");

    public int[] movable() => ecs.query("moves");

    public int[] projectiles() => ecs.query("proj_kind");

    public int[] smoke_puffs() => ecs.query("smoke");

    /// <summary>Rounds in the air that can be fought: the missiles.</summary>
    public int[] interceptable() => ecs.query("interceptable");

    /// <summary>Every hit sphere on the field, built once per tick and shared.
    ///
    /// `dt` is what turns a hull's velocity into the ground it covered this tick
    /// - the sweep solves against a moving target (see
    /// `Systems/Sweep.cs:sphere_table`).</summary>
    public SphereTable sphere_table(float dt)
    {
        if (_sph is null || _sph_tick != tick)
        {
            _sph = Systems.Sweep.sphere_table(this, dt);
            _sph_tick = tick;
        }
        return _sph;
    }

    /// <summary>The index of `name` in `names`, adding it the first time.</summary>
    public int name_id(string name)
    {
        if (_name_ids.TryGetValue(name, out int i)) return i;
        i = names.Count;
        names.Add(name);
        _name_ids[name] = i;
        return i;
    }

    /// <summary>The string behind a `name_id` component, or "" for a nameless hull.</summary>
    public string name_of(int name_id) =>
        name_id >= 0 && name_id < names.Count ? names[name_id] : "";

    /// <summary>Queue one fx event: `{t:"fx", k:kind, ...}`.</summary>
    public void emit(string kind, params (string key, object? value)[] data)
    {
        var msg = new Dictionary<string, object?>
        {
            ["t"] = "fx",
            ["k"] = kind,
        };
        foreach (var (key, value) in data) msg[key] = value;
        events.Add(msg);
        if (events.Count > 400) events.RemoveRange(0, 100);
    }

    // ------------------------------------------------------------------
    // helpers used by systems
    // ------------------------------------------------------------------
    /// <summary>True when a whole unit fits at (x, z) - the point test alone would
    /// let a mech materialise with its shoulder inside a wall.</summary>
    public bool _clear_spot(float x, float z, float radius = 4f)
    {
        if (terrain.blocked(x, z)) return false;
        for (int k = 0; k < 6; k++)
        {
            float a = k * MathUtil.TAU / 6f;
            if (terrain.blocked(x + MathF.Cos(a) * radius, z + MathF.Sin(a) * radius))
                return false;
        }
        // the command bases are drawn from primitives, not from tiles, so keep a
        // margin around them as well
        foreach (var (bx, bz) in terrain.bases.Values)
            if (MathF.Sqrt((x - bx) * (x - bx) + (z - bz) * (z - bz)) < 55f) return false;
        return true;
    }

    /// <summary>A free spot in the ring around the faction's own command base.</summary>
    public (float x, float z) base_spawn(int faction)
    {
        var (bx, bz) = terrain.bases[faction];
        // stand off the command base: its bunker and pylons are solid and a mech
        // that materialises inside one never gets free
        for (int k = 0; k < 24; k++)
        {
            float ang = rng.random() * MathUtil.TAU;
            float r = rng.uniform(70f, 130f);
            float x = bx + MathF.Cos(ang) * r;
            float z = bz + MathF.Sin(ang) * r;
            if (_clear_spot(x, z)) return (x, z);
        }
        // nothing random worked: walk outwards until the ground is free
        for (int r = 70; r < 420; r += 10)
        {
            for (int k = 0; k < 12; k++)
            {
                float ang = k * MathUtil.TAU / 12f;
                float x = bx + MathF.Cos(ang) * r;
                float z = bz + MathF.Sin(ang) * r;
                if (_clear_spot(x, z)) return (x, z);
            }
        }
        return (bx, bz);
    }

    /// <summary>Index into the lane as that faction walks it (blue's copy is
    /// reversed, so its indices are measured from its own base).</summary>
    public int lane_index_near(int lane, float x, float z, int faction = Defs.FACTION_RED)
    {
        var pts = lanes[lane % lanes.Count];
        if (faction == Defs.FACTION_BLUE) pts = lanes_rev[lane % lanes.Count];
        int best_i = 0;
        float best_d = 1e18f;
        for (int i = 0; i < pts.Count; i++)
        {
            var (px, pz) = pts[i];
            float d = (px - x) * (px - x) + (pz - z) * (pz - z);
            if (d < best_d) { best_d = d; best_i = i; }
        }
        return best_i;
    }

    // ------------------------------------------------------------------
    // tick
    // ------------------------------------------------------------------
    public void update(float dt)
    {
        time += dt;
        tick += 1;
        this.dt = dt;                // a table built mid-tick integrates with it
        //
        // refile every hull under the cell it stands in before anyone queries:
        // the build is one counting sort, the systems below ask "who is near me"
        // hundreds of times a tick.  Movers *and* combatants: a command base never
        // moves, and the AI has to find it to shoot it
        grid.build(ecs, "moves", "combat", "unit");
        // a pass boundary closes every system: what that pass created is real for the
        // passes below it, which is what lets a round leave the muzzle and fly on the
        // tick it is fired.  Deletion waits for the commit below, so a row set never
        // shrinks under a running pass
        foreach (var system in systems) { system(this, dt); ecs.end_pass(); }
        // everything the systems flagged for deletion is reaped here, and whatever the
        // last pass created lands here too (`Ecs/Ecs.cs`).  The snapshot below is built
        // from that battlefield, and the next tick's systems walk a row set that no
        // longer changes under them
        ecs.commit();
        if (winner >= 0)
        {
            end_timer -= dt;
            if (end_timer <= 0f) reset_match();
        }
    }

    /// <summary>Wipe the battlefield and start a fresh round on the same map.
    ///
    /// The round gets an engine of its own: an id is minted by a counter and never
    /// handed out twice (`Ecs/Ecs.cs`), so a store kept across rounds would climb for
    /// as long as the process lives - and every table keyed by an id would have to
    /// argue about ids of the last round naming hulls of this one.  A fresh store
    /// answers both, at the price of clearing the handful of caches that outlive a
    /// tick.</summary>
    public void reset_match()
    {
        _sph = null;
        _sph_tick = -1;
        threats = null;
        _threat_tick = -1;
        suppress = null;
        ecs = new ECS();
        Components.register(ecs);
        // what each side knew about the last round's hulls (`Core/Link.cs`), and this
        // tick's picture of who is out there (`Systems/Sight/Scan.cs`): both are keyed
        // by ids that no longer exist
        foreach (var side in links) side.rows.Clear();
        scan_fac = Array.Empty<sbyte>();
        scan_etype = Array.Empty<byte>();
        scan_lock = Array.Empty<byte>();
        scan_tick = -1;
        events.Clear();
        winner = -1;
        end_timer = 0f;
        // the detour clocks are keyed by entity id as well, and no id of the last round
        // survives into this one (`Systems/AI/Nav/Paths.cs`)
        Systems.AI.Paths.reset();
        mode_mod.setup(this);
        register_routes();
        // the build is setup code, not a tick: its spawns are committed here, so the
        // grid below and the first tick both see the whole battlefield
        ecs.commit();
        grid.build(ecs, "moves", "combat", "unit");
        foreach (var pl in players.Values)
        {
            pl.mech = -1;
            // a fresh round opens with a fresh purse: what was left of the last
            // war chest is not carried into this one (`add_player` starts a pilot
            // on the same figure).  The kills, deaths and score stay - they are
            // the record of the war, not of the round
            pl.money = mode_mod.start_money;
            pl.respawn = mode_mod.restart_respawn;
            pl.death_pos = null;
            pl.lock_target = -1;
            pl.end_work();
        }
        emit("newmatch");
    }
}
