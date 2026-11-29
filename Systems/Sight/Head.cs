// The two numbers every sight shares: where the optical window is, and where on a
// hull an eye is aimed.
//
// Both used to exist in three copies (`CrewRow.eye`, `Weapons.aim_of`,
// a seeker's `roof`), each with its own height fractions.  They are one fact each, so
// they live here: a sight's eye is the mount it stands on, and the point an eye aims
// at is a fraction of the hull's height above its base - which fraction depends on
// what the eye is *for*, so each caller keeps its own constant and shares the
// geometry.

namespace Mech.Server.Systems;

public static class Head
{
    /// <summary>Fraction of a hull's height, above its base, that a crew's line of
    /// sight is cast at: a man's body, not the air above him.</summary>
    public const float CAST_FRAC = 0.6f;

    /// <summary>...and the point its worth is measured to: the geometric centre.</summary>
    public const float CENTRE_FRAC = 0.5f;

    /// <summary>How far up its own body a hull carries its optical window, as a
    /// fraction of `height`; a mech is the exception, because its panoramic sight is
    /// a drum on the roof standing behind the hull's rotation axis
    /// (`MathUtil.sight_eye` - the same point the client's camera sits in).</summary>
    public static Vec3 eye_of(Vec3 pos, int etype, float mount_yaw, float height)
    {
        if (etype == Defs.ETYPE_MECH) return MathUtil.sight_eye(pos, mount_yaw);
        float frac = etype == Defs.ETYPE_APC ? 0.85f : 0.8f;
        return new Vec3(pos.x, pos.y + height * frac, pos.z);
    }

    /// <summary>The deck of a hull: the point a guided round dives on, and the point
    /// a seeker's memory walks.  `AIM_ROOF` of its height above the base.</summary>
    public static Vec3 deck(Vec3 base_pos, float height)
        => new(base_pos.x, base_pos.y + Defs.AIM_ROOF * height, base_pos.z);

    /// <summary>The deck of a live hull.</summary>
    public static Vec3 deck(World world, int tid)
    {
        var e = world.ecs;
        return deck(e.fv("pos").get3(tid), height_of(world, tid));
    }

    /// <summary>How tall a hull is, or 6 m for a type the table does not know (the
    /// fallback the rest of the code uses for a nameless hull).</summary>
    public static float height_of(int etype)
        => Defs.UNIT_DEFS.TryGetValue(etype, out var d) ? d.height : 6f;

    /// <summary>...or of a hull still in hand.</summary>
    public static float height_of(World world, int tid) => height_of(world.ecs.uv("etype")[tid]);
}
