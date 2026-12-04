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

/// <summary>A mech's mission plus the work order's countdown: the weave stands down
/// while the hull is at the wrench, and that is one number of the same row.</summary>
public sealed class ManeuverColumns : AiTaskColumns
{
    public float[] work = null!;

    /// <summary>Every mech with a mission, plus the countdown the gate reads.</summary>
    public static readonly string[] OnManeuver =
        Components.Cat(OnMech, "work_remaining_time");

    public ManeuverColumns(Group g) : base(g) { }

    public override string[] Names => OnManeuver;

    protected override void bind(Group g)
    {
        base.bind(g);
        work = g.f("work_remaining_time");
    }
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
            var crew = new CrewColumns(g);
            foreach (var t in c)
            {
                int i = t.index;
                int eid = t.eid;
                // seeded once, per hull: the offset the machine's weave starts from
                if (c.man_phase[i] == 0f) c.man_phase[i] = _seed(eid);
                bool eligible = eligible_for(c, crew, i);
                _watch(c, i, dt, eligible);
                if (c.man_on[i] != ON) continue;
                float rate = MathUtil.TAU / Defs.AI_MAN_PERIOD;
                c.man_phase[i] = MathF.IEEERemainder(c.man_phase[i] + rate * dt, MathUtil.TAU);
            }
        }
    }

    /// <summary>§5.5's conditions, in order of how often they change: the task is
    /// marching, the machine is not servicing, the target is a ground target at long
    /// range and in sight, and the hull is not in the middle of a turn.</summary>
    private static bool eligible_for(ManeuverColumns c, CrewColumns crew, int i)
    {
        if (c.kind[i] == TaskKind.NONE) return false;
        byte phase = c.phase[i];
        if (phase != TaskPhase.MOVE && phase != TaskPhase.RETURNING) return false;
        if (WorkGate.busy(c.work[i])) return false;
        // a target it is working, seen now, far enough out to be worth weaving about
        if (crew.belief[i * 8 + 7] <= 0.5f) return false;
        if (crew.belief[i * 8 + 6] > 0f) return false;            // memory, not a sighting
        if (crew.cover[i] != 0) return false;                     // the alarm owns this tick
        var eye = crew.row(i).eye;
        float d = MathUtil.dist2d(eye.x, eye.z, crew.belief[i * 8], crew.belief[i * 8 + 2]);
        float ai_range = Defs.UNIT_DEFS[crew.etype[i]].ai_range;
        if (d < Defs.AI_MAN_MIN_RANGE || d > ai_range) return false;
        // a hull that is not under way is not weaving
        if (crew.nav_speed[i] < 1f) return false;
        return true;
    }

    /// <summary>Switch the weave on or off, and run the progress window that decides
    /// whether it is doing anything.</summary>
    private static void _watch(ManeuverColumns c, int i, float dt, bool eligible)
    {
        int eid = c.ids[i];
        if (c.man_on[i] == GRACE)
        {
            c.man_win[i] -= dt;
            if (c.man_win[i] <= 0f) c.man_on[i] = OFF;
            return;
        }
        if (!eligible) { c.man_on[i] = OFF; c.man_win[i] = 0f; c.man_best[i] = 0f; return; }
        if (c.man_on[i] == OFF)
        {
            c.man_on[i] = ON;
            c.man_win[i] = 0f;
            c.man_best[i] = float.MaxValue;
        }
        // the window measures progress *along* the route: the distance to the point
        // the driver is aiming at, which a lateral swing leaves alone and a stall does
        // not
        float goal = _dist_to_aim(c, i);
        c.man_win[i] += dt;
        if (goal < c.man_best[i]) c.man_best[i] = goal;
        if (c.man_win[i] < Defs.AI_MAN_WINDOW) return;
        bool progressed = c.man_best[i] <= goal - Defs.AI_MAN_PROGRESS
                          || c.man_best[i] == float.MaxValue;
        c.man_win[i] = 0f;
        c.man_best[i] = goal;
        if (progressed) return;
        // the weave is not working here: off, and let the nav layer look at the stall
        c.man_on[i] = GRACE;
        c.man_win[i] = Defs.AI_MAN_GRACE;
    }

    /// <summary>How far the hull still has to go: to the point the task is working,
    /// which is what a weave leaves alone and a stall does not.</summary>
    private static float _dist_to_aim(ManeuverColumns c, int i) =>
        MathUtil.dist2d(c.pos[i * 3], c.pos[i * 3 + 2], c.x[i], c.z[i]);

    private static float _seed(int eid) =>
        (eid * 0.61803399f % 1f) * MathUtil.TAU;
}
