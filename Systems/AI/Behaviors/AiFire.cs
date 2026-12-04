// The fire slot: the one writer of an AI mech's sight, elevation and trigger.
//
// A mech has two muzzles 2.86 m apart and one hull, so the ground fight and the
// missile alarm cannot become two independent trigger writers - what is parallel is
// the *evaluation* (the alarm, the ground fire control, the policy) and never the
// commit.  This system is the commit: it picks the intercept when the alarm has one,
// otherwise the ground target, lays the sight on the master arm's intercept point,
// and lets `Engage.trigger` decide whether the bores are inside their own gates.
//
// It is also where the wrench stops the guns: a hull servicing (`WorkGate`) writes a
// dead trigger and keeps its sight, exactly as a pilot waiting out his rearm does.
// The intercept is dropped with the ground shot - the machine is not firing at
// anything while it is being loaded.

namespace Mech.Server.Systems.AI;

public sealed class MechColumns : CrewColumns
{
    /// <summary>The work order's countdown (`Systems/Rearm.cs`, `Systems/AI/Supply/`):
    /// >0 is a hull standing at the wrench.</summary>
    public float[] work = null!, cool = null!;

    private static readonly string[] mech_names =
        Components.Cat(names, "arm_hp", "work_remaining_time", "cool");
    public static readonly string[] OnMech = Components.Cat(mech_names, AiTags.MECH);

    public MechColumns(Group g) : base(g) { }

    public override string[] Names => mech_names;

    protected override void bind(Group g)
    {
        base.bind(g);
        work = g.f("work_remaining_time"); cool = g.f("cool");
    }
}

public static class AiFire
{
    public static void run(World world, float dt)
    {
        foreach (var g in world.ecs.groups(MechColumns.OnMech))
        {
            var c = new MechColumns(g);
            foreach (var r in c)
            {
                // one writer for this platform's trigger, whichever job it is - and
                // none at all at the wrench
                if (WorkGate.busy(c.work[r.index])) { r.trigger = 0; continue; }
                if (r.cover != 0) { intercept(world, c, r); continue; }
                // nothing in hand and nothing remembered: nothing to shoot at
                if (!r.has_belief) { r.trigger = 0; continue; }
                ground(world, c, r);
            }
        }
    }

    private static void ground(World world, MechColumns c, CrewRow r)
    {
        var aim = Engage.ground_aim(world, c, r.index);
        if (!aim.valid) { r.trigger = 0; return; }
        // the sight goes on the *master arm's* intercept point: one line, and the
        // arm that owns it is the policy's choice (`Defs.AI_MASTER_ARM`)
        lay(c, r, aim[aim.master].point);
        Engage.trigger(world, c, r.index, aim, r.yaw, r.pitch, second_arm: true);
    }

    private static void intercept(World world, MechColumns c, CrewRow r)
    {
        var aim = Engage.intercept_aim(world, r.index, c, r);
        if (!aim.valid) { r.trigger = 0; return; }
        var sol = aim[aim.master];
        lay(c, r, sol.point);
        Engage.trigger(world, c, r.index, aim, r.yaw, r.pitch, second_arm: true);
    }

    /// <summary>Put the sight on a point, held at the mount's elevation stops.
    ///
    /// The sight is what the hull and the arms chase (`Systems/Gunnery.cs`), so this
    /// is the only thing a crew writes to aim: the *bore* is the machine's, and the
    /// trigger waits for it.</summary>
    private static void lay(MechColumns c, CrewRow r, Vec3 point)
    {
        var eye = r.eye;
        var (want_yaw, want_pitch) = MathUtil.angles_to(point.x - eye.x, point.y - eye.y,
                                                       point.z - eye.z);
        want_pitch = MathF.Max(Defs.MECH_PITCH_MIN, MathF.Min(Defs.MECH_PITCH_MAX, want_pitch));
        r.sight_yaw = want_yaw;
        r.sight_pitch = want_pitch;
    }
}
