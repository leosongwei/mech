// The columns a sight head is: where the window is, which way it points, which way
// it wants to, how fast it may turn, and what it can make out through it.
//
// One schema, two queries.  `OnHull` selects a machine's roof sight and `OnRound` a
// guided round's nose; the component set is the same (`Components.OPTIC_COMPS`), so
// every pass in `Systems/Sight/` answers the same question of both and neither knows
// which one it is looking at.
//
// Direction is one `F2`: yaw and pitch are two coordinates of one aim, written
// together by `Slew` (`Components.cs`).  A reader that wants only the bearing - the
// alarm wheel's slots, the wire, a datalink cone - reads the first lane.

namespace Mech.Server.Systems;

public sealed class SightColumns : Columns<int>
{
    // bound by `bind`, which the constructor calls: hence the `null!`
    public float[] gaze = null!, cmd = null!, rate = null!, eye = null!;
    public float[] fov = null!, reach = null!, resolve = null!;
    public byte[] faction = null!;

    internal static readonly string[] names = Components.Cat(Components.OPTIC_COMPS, "faction");

    /// <summary>A sight on a hull: the roof of a machine, the eye of a man.</summary>
    public static readonly string[] OnHull = Components.Cat(names, "unit");

    /// <summary>A sight in a guided round's nose.</summary>
    public static readonly string[] OnRound = Components.Cat(names, "proj_kind");

    public SightColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        gaze = g.f("gaze"); cmd = g.f("gaze_cmd"); rate = g.f("gaze_rate");
        eye = g.f("gaze_eye");
        fov = g.f("gaze_fov"); reach = g.f("gaze_reach"); resolve = g.f("gaze_resolve");
        faction = g.u8("faction");
    }

    public override int row(int i) => i;

    /// <summary>Write the head's pointing, both lanes at once.</summary>
    public void set_gaze(int i, float yaw, float pitch)
    {
        gaze[i * 2] = yaw; gaze[i * 2 + 1] = pitch;
    }

    /// <summary>Write what the head was told to point at, both lanes at once.</summary>
    public void set_cmd(int i, float yaw, float pitch)
    {
        cmd[i * 2] = yaw; cmd[i * 2 + 1] = pitch;
    }

    public Vec3 eye_at(int i) => new(eye[i * 3], eye[i * 3 + 1], eye[i * 3 + 2]);

    /// <summary>The unit vector the head looks down, built from the pair.</summary>
    public Vec3 axis_at(int i) => MathUtil.dir_from(gaze[i * 2], gaze[i * 2 + 1]);
}
