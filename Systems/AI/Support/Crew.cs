// The columns every crew pass binds, and the geometry a crew shares.
//
// A schema declares exactly what its pass reads (`Systems/Flights/Columns.cs` does the same
// for a round), so a platform difference is a schema difference: `AiFire`
// binds `arm_hp` because a mech has arms, `EngageVehicle` / `EngageFoot` do not own
// the buffer at all and cannot read it by accident.  This base carries the part
// every pass needs - where the crew is, where it looks, what it carries, what it
// remembers - and a mission appends its own names with `Components.Cat`.
//
// Nothing here moves: the crews write intent (`nav_*`), the drivers write `vel`
// (`Systems/Movement/`).  `vel` is read here because a crew leads a target by its
// own motion and a radar needs a closing speed.

namespace Mech.Server.Systems.AI;

public class CrewColumns : Columns<CrewRow>
{
    public float[] pos = null!, vel = null!, yaw = null!, pitch = null!;
    public float[] sight_yaw = null!, sight_pitch = null!, turret_yaw = null!;
    public float[] hp = null!, hpmax = null!;
    public float[] timer = null!;
    // the fire control's own answer per arm (`Core/FireControl.cs`), the pull
    // measured on the target: [ax, az, prev vx, prev vz, age, target id], and what
    // the crew believes about that target: [x, y, z, vx, vy, vz, age, etype]
    public float[] aim_elev = null!, tacc = null!, belief = null!;
    // how that belief was last refreshed (`Visibility`, `Systems/Visibility.cs`)
    public byte[] src = null!;
    /// <summary>Bound where the platform owns arms; null for a man or a carrier.</summary>
    public float[]? arm_hp;
    public float[]? arm_hpmax;
    public float[] nav_x = null!, nav_z = null!, nav_speed = null!;
    public int[] mag = null!, ammo = null!, target = null!, threat = null!, nav_route = null!;
    public byte[] etype = null!, faction = null!, weapon = null!, trigger = null!;
    public byte[] state = null!, cover = null!, goal = null!, lane = null!;
    // the aperture: where it looks, where it was told to look, which of the
    // `GazeState` words says why, and the sweep's own freshness (`Wheel.eye`).  What
    // has been thrown at this crew lately is a wheel of its own
    // (`Systems/AI/Support/Wheel.cs`), bound by the systems that own one because a
    // man carries no warning receiver.  Direction is two lanes per pointing
    // (`Systems/Sight/Columns.cs`).
    public float[] gaze = null!, gaze_cmd = null!, eye = null!;
    public float[] gaze_eye = null!, gaze_rate = null!;
    public float[] gaze_fov = null!, gaze_reach = null!, gaze_resolve = null!;
    public byte[] gaze_state = null!;

    // the hull's own machinery, all of it: the work order that stops it, the arms'
    // cooldown and their route cursor, and the arrival record the driver leaves
    // (`Systems/Movement/Support/Drive.cs`).  Every crew is a mover, so these are
    // required columns - what a platform or a mission adds on top is the query.
    public float[] work = null!, cool = null!;
    public int[] path_i = null!;
    public int[] arr_route = null!, arr_leg = null!;
    public float[] arr_x = null!, arr_z = null!;
    public byte[] arr_skip = null!;

    /// <summary>Bound where the platform carries a wheel (`Components.ALARM_COMPS`): the
    /// sighting table, the alarm table, and the laser table.  A man has none of the
    /// three, so a foot crew reads null and writes nothing.</summary>
    public float[]? sight_wheel, alarm_wheel, laser_wheel;

    internal static readonly string[] names =
    {
        "pos", "vel", "yaw", "pitch", "sight_yaw", "sight_pitch", "turret_yaw",
        "hp", "hpmax", "ai_timer", "ai_tgt",
        "nav_x", "nav_z", "nav_speed", "nav_route",
        "mag", "ammo", "target", "ai_threat",
        "etype", "faction", "weapon", "trigger", "ai_state", "ai_cover", "ai_goal", "lane",
        "gaze", "gaze_cmd", "gaze_state", "eye", "ai_src",
        "gaze_eye", "gaze_rate", "gaze_fov", "gaze_reach", "gaze_resolve",
        "work_remaining_time", "cool", "path_i",
        "arr_route", "arr_leg", "arr_x", "arr_z", "arr_skip",
    };

    /// <summary>Every crew, whatever platform or mission.</summary>
    public static readonly string[] OnCrew = Components.Cat(names, AiTags.CREW);

    public CrewColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        pos = g.f("pos"); vel = g.f("vel"); yaw = g.f("yaw"); pitch = g.f("pitch");
        sight_yaw = g.f("sight_yaw"); sight_pitch = g.f("sight_pitch");
        turret_yaw = g.f("turret_yaw");
        hp = g.f("hp"); hpmax = g.f("hpmax");
        timer = g.f("ai_timer");
        aim_elev = g.f("aim_elev"); tacc = g.f("ai_tacc"); belief = g.f("ai_tgt");
        arm_hp = g.has("arm_hp") ? g.f("arm_hp") : null;
        arm_hpmax = g.has("arm_hpmax") ? g.f("arm_hpmax") : null;
        nav_x = g.f("nav_x"); nav_z = g.f("nav_z"); nav_speed = g.f("nav_speed");
        nav_route = g.i("nav_route");
        mag = g.i("mag"); ammo = g.i("ammo");
        target = g.i("target"); threat = g.i("ai_threat");
        etype = g.u8("etype"); faction = g.u8("faction"); weapon = g.u8("weapon");
        trigger = g.u8("trigger"); state = g.u8("ai_state"); cover = g.u8("ai_cover");
        goal = g.u8("ai_goal"); lane = g.u8("lane");
        gaze = g.f("gaze"); gaze_cmd = g.f("gaze_cmd"); gaze_state = g.u8("gaze_state");
        eye = g.f("eye");
        gaze_eye = g.f("gaze_eye"); gaze_rate = g.f("gaze_rate");
        gaze_fov = g.f("gaze_fov"); gaze_reach = g.f("gaze_reach");
        gaze_resolve = g.f("gaze_resolve");
        src = g.u8("ai_src");
        work = g.f("work_remaining_time"); cool = g.f("cool");
        path_i = g.i("path_i");
        arr_route = g.i("arr_route"); arr_leg = g.i("arr_leg");
        arr_x = g.f("arr_x"); arr_z = g.f("arr_z");
        arr_skip = g.u8("arr_skip");
        sight_wheel = g.has("tgt") ? g.f("tgt") : null;
        alarm_wheel = g.has("alarm") ? g.f("alarm") : null;
        laser_wheel = g.has("laser") ? g.f("laser") : null;
    }

    public override CrewRow row(int i) => new CrewRow(this, i);

    // ---- the target's pull, measured the way the client measures it ----------
    //
    // The wire gives a pilot two velocity samples and he differentiates them
    // (`net.js`: 0.25 s EMA, a jump over 25 m/s^2 read as a teleport, a sample older
    // than 0.5 s ignored).  A crew holds the velocity itself, so it measures the same
    // quantity from the same kind of finite difference - and stops trusting it on the
    // same terms, because a stale pull is a circle drawn in the air.

    /// <summary>s; the EMA's time constant - `net.js` uses the same figure.</summary>
    public const float ACCEL_TAU = 0.25f;
    /// <summary>s; a sample older than this says nothing about now.</summary>
    public const float ACCEL_STALE = 0.5f;

    /// <summary>Measure this tick's velocity of `tid` into `ai_tacc`.  A different
    /// target than last tick starts the average over: two hulls' velocities are not
    /// a difference.</summary>
    public void measure_accel(int i, int tid, Vec3 vel, float dt)
    {
        int b = i * 6;
        if (tid < 0 || (int)tacc[b + 5] != tid)
        {
            tacc[b + 0] = 0f; tacc[b + 1] = 0f;
            tacc[b + 2] = vel.x; tacc[b + 3] = vel.z;
            tacc[b + 4] = 0f; tacc[b + 5] = tid;
            return;
        }
        float ax = (vel.x - tacc[b + 2]) / dt;
        float az = (vel.z - tacc[b + 3]) / dt;
        tacc[b + 2] = vel.x; tacc[b + 3] = vel.z;
        // a difference of two samples is a measurement of the *average* over the
        // tick, and a teleport is not a pull: anything past 25 m/s^2 is dropped
        if (ax * ax + az * az < 625f)
        {
            float k = 1f - MathF.Exp(-dt / ACCEL_TAU);
            tacc[b + 0] += (ax - tacc[b + 0]) * k;
            tacc[b + 1] += (az - tacc[b + 1]) * k;
        }
        // the age is the age of the *sample*, so a fresh one resets it: a crew that
        // holds one target for a minute is still measuring it every tick
        tacc[b + 4] = 0f;
    }

    /// <summary>The pull to lead on: zero unless it was measured on this target and
    /// is still fresh (a hull that walked out of sight stops being measured, so its
    /// pull ages out in `ACCEL_STALE`).</summary>
    public Vec3 accel_of(int i, int tid)
    {
        int b = i * 6;
        if ((int)tacc[b + 5] != tid || tacc[b + 4] > ACCEL_STALE) return default;
        return new Vec3(tacc[b + 0], 0f, tacc[b + 1]);
    }
}

/// <summary>One crew: every accessor is the buffer element itself.</summary>
public readonly struct CrewRow : IRow<CrewColumns>
{
    private readonly CrewColumns _c;
    public readonly int i;

    public CrewRow(CrewColumns c, int i) { _c = c; this.i = i; }

    public CrewColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];
    public byte etype => _c.etype[i];
    public byte faction => _c.faction[i];
    public byte lane => _c.lane[i];
    public int target => _c.target[i];
    /// <summary>The posture word (`AiState`): the one thing a driver reads.</summary>
    public ref byte state => ref _c.state[i];
    public byte cover => _c.cover[i];
    /// <summary>The speed this crew is asking its driver for.</summary>
    public ref float nav_speed => ref _c.nav_speed[i];
    /// <summary>The route it is asking the driver to follow, or -1 for a bare point.</summary>
    public ref int route => ref _c.nav_route[i];
    public ref float nav_x => ref _c.nav_x[i];
    public ref float nav_z => ref _c.nav_z[i];

    // ---- the hull's own machinery ------------------------------------------

    /// <summary>s left of a work order: >0 is a hull standing at the wrench, which
    /// makes no headway and pulls no trigger (`WorkGate`).</summary>
    public ref float work => ref _c.work[i];

    /// <summary>s until this arm may fire again.</summary>
    public ref float cool_at(int arm) => ref _c.cool[i * 2 + arm];

    /// <summary>How far along its route the driver has come: the driver's own cursor,
    /// which a published route resets.</summary>
    public ref int path_i => ref _c.path_i[i];

    /// <summary>Take this tick's arrival record: the way point the driver really
    /// reached, and whether it was reached or only dropped behind.  The record is
    /// cleared here, so one arrival is one confirmation (`AiNavigate` is the only
    /// reader).</summary>
    public bool take_arrival(out float x, out float z, out bool skipped)
    {
        x = _c.arr_x[i];
        z = _c.arr_z[i];
        skipped = _c.arr_skip[i] != 0;
        if (_c.arr_leg[i] < 0) return false;
        _c.arr_leg[i] = -1;
        _c.arr_route[i] = -1;
        _c.arr_skip[i] = 0;
        return true;
    }

    /// <summary>The way point on the sighting wheel's slot nearest a bearing, for a
    /// platform that carries one.</summary>
    public void mark_sighting(float bearing, float life, float weight) =>
        Wheel.mark(_c.sight_wheel!, i, Wheel.slot_of(bearing), life, weight);

    /// <summary>...and the alarm wheel's: a near miss, a burst, a laser.</summary>
    public void mark_alarm(int slot, float life, float weight) =>
        Wheel.mark(_c.alarm_wheel!, i, slot, life, weight);

    /// <summary>The laser table, where the platform carries a warning receiver.</summary>
    public float[]? laser_wheel => _c.laser_wheel;
    /// <summary>...and the sighting table's slot count, for the one reader that walks it.</summary>
    public float[]? sight_wheel => _c.sight_wheel;
    public float[]? alarm_wheel => _c.alarm_wheel;

    public Vec3 pos => new(_c.pos[i * 3], _c.pos[i * 3 + 1], _c.pos[i * 3 + 2]);
    public Vec3 vel => new(_c.vel[i * 3], _c.vel[i * 3 + 1], _c.vel[i * 3 + 2]);

    /// <summary>Left arm (0) or right (1).</summary>
    public int weapon_at(int arm) => _c.weapon[i * 2 + arm];
    public int mag_at(int arm) => _c.mag[i * 2 + arm];
    /// <summary>Rounds in the reload drum behind the belt: the other half of what an
    /// arm still carries (`Defs.WEAPONS[wid].reserve` is the drum's full figure).</summary>
    public int ammo_at(int arm) => _c.ammo[i * 2 + arm];
    /// <summary>1 where the platform owns no arms of its own (a man, a carrier): the
    /// arm is not a thing that can be shot off.</summary>
    public float arm_hp_at(int arm) => _c.arm_hp is null ? 1f : _c.arm_hp[i * 2 + arm];

    public float hp
    {
        get => _c.hp[i];
        set => _c.hp[i] = value;
    }
    public float hpmax => _c.hpmax[i];

    /// <summary>The mount a round leaves from: a mech's hull (swung by `Gunnery`),
    /// a man's body, a carrier's turret - the crew writes only what it owns.</summary>
    public float yaw
    {
        get => _c.yaw[i];
        set => _c.yaw[i] = value;
    }
    public float pitch
    {
        get => _c.pitch[i];
        set => _c.pitch[i] = value;
    }

    // the crew's own state
    public ref float timer => ref _c.timer[i];
    public ref int target_mem => ref _c.target[i];
    public ref byte state_mem => ref _c.state[i];
    public ref byte goal_mem => ref _c.goal[i];

    // the crew's aim
    public float sight_yaw
    {
        get => _c.sight_yaw[i];
        set => _c.sight_yaw[i] = value;
    }
    public float sight_pitch
    {
        get => _c.sight_pitch[i];
        set => _c.sight_pitch[i] = value;
    }
    public float turret_yaw
    {
        get => _c.turret_yaw[i];
        set => _c.turret_yaw[i] = value;
    }
    public byte trigger
    {
        get => _c.trigger[i];
        set => _c.trigger[i] = value;
    }

    // ---- the aperture: where the crew is *looking* ---------------------------
    //
    // A second axis beside the gun's, and the same head a guided round carries
    // (`Systems/Sight/`).  `Slew` is the only writer of `gaze`, `Watch.run` and
    // `Sight.Link` the only writers of `gaze_cmd` and `gaze_state`
    // (`Systems/AI/Watch.cs`); `Systems/Sight/Scan.cs` reads the first as the window
    // a candidate has to sit in.  The fire control (`sight_*`, `turret_yaw`, `yaw`)
    // is untouched by all of it.
    //
    // Yaw and pitch are two lanes of one pointing: `gaze` / `gaze_cmd` are the pairs
    // and the scalar accessors below are the bearing alone, which is what the wheel,
    // the wire and a datalink cone read.

    public float gaze => _c.gaze[i * 2];
    public float gaze_pitch => _c.gaze[i * 2 + 1];
    public float gaze_cmd
    {
        get => _c.gaze_cmd[i * 2];
        set => _c.gaze_cmd[i * 2] = value;
    }
    public float gaze_cmd_pitch
    {
        get => _c.gaze_cmd[i * 2 + 1];
        set => _c.gaze_cmd[i * 2 + 1] = value;
    }
    /// <summary>Point the head at a place, both lanes at once.</summary>
    public void aim_at(Vec3 point, byte why)
    {
        var eye = this.eye;
        var (yaw, pitch) = MathUtil.angles_to(point.x - eye.x, point.y - eye.y, point.z - eye.z);
        gaze_cmd = yaw;
        gaze_cmd_pitch = pitch;
        gaze_state = why;
    }
    /// <summary>Point the head at a bearing, level.</summary>
    public void aim(float yaw, byte why)
    {
        gaze_cmd = yaw;
        gaze_cmd_pitch = 0f;
        gaze_state = why;
    }
    public ref byte gaze_state => ref _c.gaze_state[i];

    // ---- what the crew believes about the hull it is working ----------------
    //
    // `Sense` is the only writer (`Systems/AI/Sense.cs`): while the sight is clear
    // it copies the truth in every tick, and once the sight is cut it stops copying
    // and the point walks at the velocity stored with it.  The fire control, the
    // tactic and the trigger all read this, which is what makes a screen of smoke a
    // screen for the guns.

    public Vec3 belief_pos => new(_c.belief[i * 8], _c.belief[i * 8 + 1], _c.belief[i * 8 + 2]);
    public Vec3 belief_vel => new(_c.belief[i * 8 + 3], _c.belief[i * 8 + 4], _c.belief[i * 8 + 5]);
    /// <summary>s since the hull was last actually seen (0 = this tick).</summary>
    public float belief_age => _c.belief[i * 8 + 6];
    /// <summary>The hull's type when it was seen; 0 = the crew knows of nothing.</summary>
    public int belief_type => (int)_c.belief[i * 8 + 7];
    public bool has_belief => _c.belief[i * 8 + 7] > 0.5f;
    /// <summary>How that belief was last refreshed (`VisibilitySource`): the crew's
    /// own sight, or a contact the faction datalink gave it.  It outlives the refresh
    /// - a belief walking on its own carries the source it was cut from.</summary>
    public VisibilitySource source
    {
        get => (VisibilitySource)_c.src[i];
        set => _c.src[i] = (byte)value;
    }

    /// <summary>Seen it: the belief is the truth, as of now.</summary>
    public void believe(Vec3 p, Vec3 v, int etype)
    {
        int b = i * 8;
        _c.belief[b + 0] = p.x; _c.belief[b + 1] = p.y; _c.belief[b + 2] = p.z;
        _c.belief[b + 3] = v.x; _c.belief[b + 4] = v.y; _c.belief[b + 5] = v.z;
        _c.belief[b + 6] = 0f;
        _c.belief[b + 7] = etype;
    }

    /// <summary>One tick of not seeing it: the memory walks at what it was doing.</summary>
    public void walk_belief(float dt)
    {
        int b = i * 8;
        _c.belief[b + 0] += _c.belief[b + 3] * dt;
        _c.belief[b + 1] += _c.belief[b + 4] * dt;
        _c.belief[b + 2] += _c.belief[b + 5] * dt;
        _c.belief[b + 6] += dt;
    }

    /// <summary>Nothing left to work: the memory is gone with it.</summary>
    public void forget()
    {
        int b = i * 8;
        for (int k = 0; k < 8; k++) _c.belief[b + k] = 0f;
        _c.src[i] = 0;
    }

    /// <summary>The unit vector the head looks down, built from its pair.</summary>
    public Vec3 gaze_axis => MathUtil.dir_from(_c.gaze[i * 2], _c.gaze[i * 2 + 1]);

    public float gaze_fov => _c.gaze_fov[i];
    public float gaze_reach => _c.gaze_reach[i];
    public float gaze_resolve => _c.gaze_resolve[i];

    /// <summary>The eye the crew looks through: the optical window of its sight head,
    /// written by the mount that carries it (`Gunnery` for a hull, `Systems/Sight/`
    /// reads it).  A mech's drum stands on its roof, a man's sensor on his shoulders
    /// (`Head.eye_of`).</summary>
    public Vec3 eye => new(_c.gaze_eye[i * 3], _c.gaze_eye[i * 3 + 1], _c.gaze_eye[i * 3 + 2]);
}

/// <summary>The aiming platform a crew stands on: how its sight is mounted, which
/// is the one thing that separates the three engage systems.</summary>
public static class Crew
{
    /// <summary>s; how long a crew keeps working a hull it has lost sight of, on the
    /// position and the velocity it last saw it with.  Two seconds is a screen of
    /// smoke's first half: the crew keeps shooting into it, at where the hull would
    /// be, and gives up before the screen clears.</summary>
    public const float MEMORY = 2.0f;

    /// <summary>First arm that can bring a missile down: it carries a fuse, it has
    /// rounds and the mount is still there.  -1 if none can.
    ///
    /// Data driven on purpose (`Defs.WEAPONS[...].prox`): a new fused weapon joins
    /// in with no change here, and a 12.7 mm carrier stays out because its fuse
    /// radius is zero.  A destroyed arm loses its ammunition (`Combat._mech_hit`),
    /// so the magazine test covers the metal too.</summary>
    public static int fused_arm(CrewRow r)
    {
        for (int arm = 0; arm < 2; arm++)
        {
            int wid = r.weapon_at(arm);
            if (wid == 0 || Defs.WEAPONS[wid].prox <= 0f) continue;
            if (r.mag_at(arm) <= 0) continue;
            return arm;
        }
        return -1;
    }

    /// <summary>Does this crew hold a hull it knows only from the faction datalink -
    /// a point it has no sight line to: an arm that carries the top-attack missile and
    /// is still on the hull.  Ammunition is not asked: the equipment decides what the
    /// crew looks for, and the magazine decides only what can leave it.
    ///
    /// A crew without one never picks a datalink contact up (`Systems/AI/Sense.cs`):
    /// its guns want something they can see, and an aperture turned at a hull it has
    /// no shot at is an aperture not sweeping.  Its belief is the same rule - a
    /// datalink refresh of a hull in hand does not count.</summary>
    public static bool fires_on_link(CrewRow r)
    {
        for (int arm = 0; arm < 2; arm++)
        {
            int wid = r.weapon_at(arm);
            if (wid == 0 || !Defs.fires_on_link(Defs.WEAPONS[wid])) continue;
            if (r.arm_hp_at(arm) <= 0f) continue;        // shot off
            return true;
        }
        return false;
    }
}
