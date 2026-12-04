// The crew's machine, driven: an aim point of its own choosing, then the shared legs.
//
// A lane hull's crew is not a driver, and neither is this.  It takes the one thing a
// crew is allowed to add to a route - a lateral offset for the current tick
// (`Systems/AI/Behaviors/AiManeuver.cs`) - and turns it into the point the hull steers
// at, then hands that point to `Drive.drive`, which is the same pure pursuit, the same
// fan and the same ground the pilot-free lane hull has always used.  With no weave
// running the aim point *is* the route's way point, so the path is the one the machine
// would have walked before there was a manoeuvre at all.
//
// Two guards, both of which are the reason a weave is safe to run over a lane:
//
//   * the offset point is only used when `NavWalk.clear` says the whole corridor from
//     the hull to it is drivable ground - the same test the navmesh is built from, at
//     the machine's own radius and climb limit.  A candidate that fails is not a
//     manoeuvre, it is the plain line;
//   * the offset is *clamped* to a fraction of the distance to the way point, so it
//     vanishes at the way point itself and a machine never weaves past the turn it is
//     about to take.

using Mech.Server.Systems.AI;

namespace Mech.Server.Systems.Movement;

public static class CrewDrive
{
    /// <summary>One tick of an AI mech's legs.</summary>
    public static void legs(World world, MoveRow r, CrewDriveColumns c, float dt)
    {
        float top = Defs.UNIT_DEFS[r.etype].speed;
        float speed = MathF.Min(r.nav_speed, top);
        if (speed <= 0f)
        {
            r.vel_cmd = new Vec3(0f, 0f, 0f);
            return;
        }
        Drive.target(world, r, Drive.LEGS_ARRIVE, out float ax, out float az);
        if (c.man_on[r.index] == AiManeuver.ON)
        {
            float px = r.pos.x, pz = r.pos.z;
            float dx = ax - px, dz = az - pz;
            float d = MathF.Sqrt(dx * dx + dz * dz);
            if (d > 1e-3f)
            {
                float phase = c.man_phase[r.index];
                // the offset fades out at the way point itself
                float room = MathF.Min(1f, d / Defs.AI_MAN_FADE);
                float amp = Defs.AI_MAN_AMP * MathF.Sin(phase) * room;
                float ox = ax - dz / d * amp;
                float oz = az + dx / d * amp;
                var profile = NavProfile.of(r.etype);
                if (NavWalk.clear(world.terrain, profile, px, pz, ox, oz))
                {
                    ax = ox;
                    az = oz;
                    // the speed breathes with the weave, and never past the hull's own
                    // top speed nor below half of what it was told
                    float k = 1f + Defs.AI_MAN_SPEED * MathF.Sin(2f * phase);
                    speed = MathF.Min(top, MathF.Max(speed * k, speed * 0.5f));
                }
            }
        }
        Drive.drive(world, r, ax, az, speed);
    }
}

/// <summary>A crew's machine: the hull's own columns plus the manoeuvre the crew asked
/// for this tick (`Systems/AI/Behaviors/AiManeuver.cs`).  The offset is the one thing a
/// crew may add to a route, so it is bound beside the legs that consume it.</summary>
public sealed class CrewDriveColumns : MoveColumns
{
    public byte[] man_on = null!;
    public float[] man_phase = null!;

    /// <summary>Every mech a crew drives: the mover, plus the weave's two words.</summary>
    public static readonly string[] OnCrewMech =
        Components.Cat(OnMech, AiTags.CREW, "ai_man_on", "ai_man_phase");

    public CrewDriveColumns(Group g) : base(g) { }

    public override string[] Names => OnCrewMech;

    protected override void bind(Group g)
    {
        base.bind(g);
        man_on = g.u8("ai_man_on"); man_phase = g.f("ai_man_phase");
    }
}
