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

public static class AiManeuver
{
    public const byte OFF = 0;
    public const byte ON = 1;
    public const byte GRACE = 2;      // switched off after a stall, counting down

    /// <summary>Every mech with a mission, plus the crew the weave is run for.</summary>
    public static readonly string[] OnManeuver =
        Components.Cat(AiTaskColumns.OnMech, CrewColumns.names);

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(OnManeuver))
        {
            var c = new AiTaskColumns(g);
            var crew = new CrewColumns(g);
            foreach (var t in c)
            {
                var r = crew.row(t.index);
                // seeded once, per hull: the offset the machine's weave starts from
                if (t.man_phase == 0f) t.man_phase = _seed(t.eid);
                bool eligible = eligible_for(t, r);
                _watch(t, dt, eligible);
                if (t.man_on != ON) continue;
                float rate = MathUtil.TAU / Defs.AI_MAN_PERIOD;
                t.man_phase = MathF.IEEERemainder(t.man_phase + rate * dt, MathUtil.TAU);
            }
        }
    }

    /// <summary>§5.5's conditions, in order of how often they change: the task is
    /// marching, the machine is not servicing, the target is a ground target at long
    /// range and in sight, and the hull is not in the middle of a turn.</summary>
    private static bool eligible_for(AiTaskRow t, CrewRow r)
    {
        if (t.kind == TaskKind.NONE) return false;
        byte phase = t.phase;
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
    private static void _watch(AiTaskRow t, float dt, bool eligible)
    {
        if (t.man_on == GRACE)
        {
            t.man_win -= dt;
            if (t.man_win <= 0f) t.man_on = OFF;
            return;
        }
        if (!eligible) { t.man_on = OFF; t.man_win = 0f; t.man_best = 0f; return; }
        if (t.man_on == OFF)
        {
            t.man_on = ON;
            t.man_win = 0f;
            t.man_best = float.MaxValue;
        }
        // the window measures progress *along* the route: the distance to the point
        // the driver is aiming at, which a lateral swing leaves alone and a stall does
        // not
        float goal = _dist_to_aim(t);
        t.man_win += dt;
        if (goal < t.man_best) t.man_best = goal;
        if (t.man_win < Defs.AI_MAN_WINDOW) return;
        bool progressed = t.man_best <= goal - Defs.AI_MAN_PROGRESS
                          || t.man_best == float.MaxValue;
        t.man_win = 0f;
        t.man_best = goal;
        if (progressed) return;
        // the weave is not working here: off, and let the nav layer look at the stall
        t.man_on = GRACE;
        t.man_win = Defs.AI_MAN_GRACE;
    }

    /// <summary>How far the hull still has to go: to the point the task is working,
    /// which is what a weave leaves alone and a stall does not.</summary>
    private static float _dist_to_aim(AiTaskRow t) =>
        MathUtil.dist2d(t.pos.x, t.pos.z, t.x, t.z);

    private static float _seed(int eid) =>
        (eid * 0.61803399f % 1f) * MathUtil.TAU;
}
