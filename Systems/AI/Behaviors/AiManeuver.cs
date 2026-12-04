// The far-range weave: a mech crew's machine does not walk the lane in a straight
// line while something is shooting at it from two kilometres.
//
// This is a *posture*, and it is deliberately the smallest thing that can have an
// effect: it writes no task, no route and no way point.  It decides, once a tick,
// whether this hull is allowed to weave, how far off the line it is allowed to be, and
// whether the ground it would weave across is ground the machine can walk on
// (`Defs.AI_MAN_*`).  `Systems/Movement/Mech/CrewDrive.cs` turns that into an aim
// point, and the machine's own leg integrator turns *that* into a velocity - the
// limbs stay the machine's business, and the men in the back keep shooting, because
// the fire slot (`AiFire`) is not told anything about this.
//
// What makes it safe:
//
//   * **the route is not touched.**  The offset is applied to the aim point for one
//     tick at a time; `nav_route`, `path_i` and the semantic way point are the task's
//     and stay as they were.  A weave can therefore not fake an arrival;
//   * **the whole corridor is tested**, not one probe point: the candidate aim point
//     is connected to the hull by `NavWalk.clear`, the same walkability the navmesh is
//     built from, so a weave never points a machine into a house it would then grind
//     against;
//   * **a stall turns it off first.**  A progress window that closes less than
//     `AI_MAN_PROGRESS` metres is read as "the weave is not working here": the
//     manoeuvre is switched off for `AI_MAN_GRACE` seconds and the hull walks the plain
//     line, which is what the nav layer's own stuck watch then judges.  A weave can
//     never be the reason a hull looks stuck;
//   * **it stands down by itself**: close targets, a turning hull, a way point coming
//     up, the wrench and every standing phase switch it off.
//
// The phase is per hull (`ai_man_phase`, seeded from the entity id) so two machines of
// the same party do not swing in step, and the offset is a continuous function of that
// phase - a sine, not a random walk.

namespace Mech.Server.Systems.AI;

/// <summary>What the weave reads: whether the mission is marching, and the five things
/// that say whether this hull is worth weaving - the wrench, a ground target seen now and
/// far enough out, the gun not being owed to the alarm, and a hull under way.</summary>
public sealed class ManeuverColumns : Columns<ManeuverRow>
{
    // the mission
    public byte[] kind = null!, phase = null!, man_on = null!;
    public float[] man_phase = null!, man_win = null!, man_best = null!;
    public float[] x = null!, z = null!;

    // the hull
    public float[] pos = null!, work = null!, nav_speed = null!, belief = null!, eye = null!;
    public byte[] cover = null!, etype = null!;

    private static readonly string[] names =
    {
        "ai_task_kind", "ai_task_phase", "ai_task_x", "ai_task_z",
        "ai_man_on", "ai_man_phase", "ai_man_win", "ai_man_best",
        "pos", "work_remaining_time", "nav_speed", "ai_tgt", "gaze_eye", "ai_cover", "etype",
    };

    /// <summary>Every AI mech: the mission it is marching and the hull that walks it.</summary>
    public static readonly string[] OnManeuver = Components.Cat(names, AiTags.MECH);

    public ManeuverColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        kind = g.u8("ai_task_kind"); phase = g.u8("ai_task_phase");
        man_on = g.u8("ai_man_on");
        man_phase = g.f("ai_man_phase"); man_win = g.f("ai_man_win");
        man_best = g.f("ai_man_best");
        x = g.f("ai_task_x"); z = g.f("ai_task_z");
        pos = g.f("pos"); work = g.f("work_remaining_time");
        nav_speed = g.f("nav_speed");
        belief = g.f("ai_tgt"); eye = g.f("gaze_eye");
        cover = g.u8("ai_cover"); etype = g.u8("etype");
    }

    public override ManeuverRow row(int i) => new ManeuverRow(this, i);
}

/// <summary>One mech's weave: the switch, the phase it swings on, and the progress
/// window that decides whether the swing is doing anything.</summary>
public readonly struct ManeuverRow : IRow<ManeuverColumns>
{
    private readonly ManeuverColumns _c;
    public readonly int i;

    public ManeuverRow(ManeuverColumns c, int i) { _c = c; this.i = i; }

    public ManeuverColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public byte kind => _c.kind[i];
    public byte phase => _c.phase[i];

    /// <summary>`AiManeuver.ON` / `OFF` / `GRACE`.</summary>
    public ref byte on => ref _c.man_on[i];
    /// <summary>rad; where the swing stands.  Seeded from the entity id, so two machines
    /// of one party do not swing in step.</summary>
    public ref float phase_rad => ref _c.man_phase[i];
    /// <summary>s the progress window has been open.</summary>
    public ref float window => ref _c.man_win[i];
    /// <summary>m; the closest this hull has come to its aim point in that window.</summary>
    public ref float best => ref _c.man_best[i];

    /// <summary>m still to go: to the point the task is working, which a weave leaves
    /// alone and a stall does not.</summary>
    public float to_aim => MathUtil.dist2d(_c.pos[i * 3], _c.pos[i * 3 + 2], _c.x[i], _c.z[i]);
    /// <summary>s left at the wrench, which stands the weave down.</summary>
    public float work => _c.work[i];
    /// <summary>The speed the driver was asked for: a hull not under way is not
    /// weaving.</summary>
    public float nav_speed => _c.nav_speed[i];
    /// <summary>1 where the alarm owns the gun this tick.</summary>
    public byte cover => _c.cover[i];
    public byte etype => _c.etype[i];

    public bool has_belief => _c.belief[i * 8 + 7] > 0.5f;
    /// <summary>s since the hull was last actually seen (0 = this tick).</summary>
    public float belief_age => _c.belief[i * 8 + 6];
    public Vec3 belief_pos => new(_c.belief[i * 8], _c.belief[i * 8 + 1], _c.belief[i * 8 + 2]);
    public Vec3 eye => new(_c.eye[i * 3], _c.eye[i * 3 + 1], _c.eye[i * 3 + 2]);
}

public static class AiManeuver
{
    public const byte OFF = 0;
    public const byte ON = 1;
    public const byte GRACE = 2;      // switched off after a stall, counting down

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(ManeuverColumns.OnManeuver))
        {
            var c = new ManeuverColumns(g);
            foreach (var r in c)
            {
                // seeded once, per hull: the offset the machine's weave starts from
                if (r.phase_rad == 0f) r.phase_rad = _seed(r.eid);
                bool eligible = eligible_for(r);
                _watch(r, dt, eligible);
                if (r.on != ON) continue;
                float rate = MathUtil.TAU / Defs.AI_MAN_PERIOD;
                r.phase_rad = MathF.IEEERemainder(r.phase_rad + rate * dt, MathUtil.TAU);
            }
        }
    }

    /// <summary>§5.5's conditions, in order of how often they change: the task is
    /// marching, the machine is not servicing, the target is a ground target at long
    /// range and in sight, and the hull is not in the middle of a turn.</summary>
    private static bool eligible_for(ManeuverRow r)
    {
        if (r.kind == TaskKind.NONE) return false;
        byte phase = r.phase;
        if (phase != TaskPhase.MOVE && phase != TaskPhase.RETURNING) return false;
        if (WorkGate.busy(r.work)) return false;
        // a target it is working, seen now, far enough out to be worth weaving about
        if (!r.has_belief) return false;
        if (r.belief_age > 0f) return false;                      // memory, not a sighting
        if (r.cover != 0) return false;                           // the alarm owns this tick
        var eye = r.eye;
        var belief = r.belief_pos;
        float d = MathUtil.dist2d(eye.x, eye.z, belief.x, belief.z);
        float ai_range = Defs.UNIT_DEFS[r.etype].ai_range;
        if (d < Defs.AI_MAN_MIN_RANGE || d > ai_range) return false;
        // a hull that is not under way is not weaving
        if (r.nav_speed < 1f) return false;
        return true;
    }

    /// <summary>Switch the weave on or off, and run the progress window that decides
    /// whether it is doing anything.</summary>
    private static void _watch(ManeuverRow r, float dt, bool eligible)
    {
        if (r.on == GRACE)
        {
            r.window -= dt;
            if (r.window <= 0f) r.on = OFF;
            return;
        }
        if (!eligible) { r.on = OFF; r.window = 0f; r.best = 0f; return; }
        if (r.on == OFF)
        {
            r.on = ON;
            r.window = 0f;
            r.best = float.MaxValue;
        }
        // the window measures progress *along* the route: the distance to the point
        // the driver is aiming at, which a lateral swing leaves alone and a stall does
        // not
        float goal = r.to_aim;
        r.window += dt;
        if (goal < r.best) r.best = goal;
        if (r.window < Defs.AI_MAN_WINDOW) return;
        bool progressed = r.best <= goal - Defs.AI_MAN_PROGRESS || r.best == float.MaxValue;
        r.window = 0f;
        r.best = goal;
        if (progressed) return;
        // the weave is not working here: off, and let the nav layer look at the stall
        r.on = GRACE;
        r.window = Defs.AI_MAN_GRACE;
    }

    private static float _seed(int eid) =>
        (eid * 0.61803399f % 1f) * MathUtil.TAU;
}
