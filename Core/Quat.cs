// An orientation, held as a unit quaternion: `w` first, then the vector part.
//
// One round carries one of these - the loitering munition, which is flown as an
// aeroplane: its wing makes lift only where its attitude points it, and the surfaces
// an autopilot holds are what turn it (`Systems/Flights/Body.cs`).  The other three
// winged kinds are flown as point masses and own no attitude: the guidance says which
// way it wants the lift to point and the airframe answers within the tick.
//
// The body frame is the one the client draws in: +X along the nose, +Y out of the
// wing's top, +Z out of the right wing.  A bank is `axis_angle(vhat, phi)`, so the
// angle a snapshot carries is the angle the renderer turns its matrix by.

namespace Mech.Server;

public readonly struct Quat
{
    public readonly float w, x, y, z;

    public Quat(float w, float x, float y, float z)
    {
        this.w = w; this.x = x; this.y = y; this.z = z;
    }

    public static readonly Quat identity = new(1f, 0f, 0f, 0f);

    public static readonly Vec3 FWD = new(1f, 0f, 0f);      // the nose
    public static readonly Vec3 UP = new(0f, 1f, 0f);       // out of the wing's top
    public static readonly Vec3 RIGHT = new(0f, 0f, 1f);    // out of the right wing

    /// <summary>Row `i` of a 4-float column as an orientation.</summary>
    public static Quat at(float[] a, int i)
        => new(a[i * 4], a[i * 4 + 1], a[i * 4 + 2], a[i * 4 + 3]);

    /// <summary>Write this orientation into row `i` of a 4-float column.</summary>
    public void store(float[] a, int i)
    {
        a[i * 4] = w; a[i * 4 + 1] = x; a[i * 4 + 2] = y; a[i * 4 + 3] = z;
    }

    public static Quat operator *(Quat a, Quat b) => new(
        a.w * b.w - a.x * b.x - a.y * b.y - a.z * b.z,
        a.w * b.x + a.x * b.w + a.y * b.z - a.z * b.y,
        a.w * b.y - a.x * b.z + a.y * b.w + a.z * b.x,
        a.w * b.z + a.x * b.y - a.y * b.x + a.z * b.w);

    public float len => MathF.Sqrt(w * w + x * x + y * y + z * z);

    /// <summary>This orientation with the round-off taken out: a quaternion is
    /// multiplied thirty times a second for as long as the battery lasts.</summary>
    public Quat unit
    {
        get
        {
            float l = len;
            return l > 1e-12f ? new Quat(w / l, x / l, y / l, z / l) : identity;
        }
    }

    /// <summary>The body axis this orientation's `local` is mapped onto, in world
    /// space.</summary>
    public Vec3 rotate(Vec3 v)
    {
        var u = new Vec3(x, y, z);
        var t = u.cross(v) * 2f;
        return v + t * w + u.cross(t);
    }

    /// <summary>The inverse rotation: the one that takes world axes into body axes, so
    /// a world vector read through it is the same vector in the airframe's own frame
    /// (`AirData.measure`).</summary>
    public Quat conjugate => new(w, -x, -y, -z);

    /// <summary>A rotation of `angle` radians about `axis`, right-handed.</summary>
    public static Quat axis_angle(Vec3 axis, float angle)
    {
        var a = axis.unit;
        float s = MathF.Sin(angle * 0.5f);
        return new Quat(MathF.Cos(angle * 0.5f), a.x * s, a.y * s, a.z * s);
    }

    /// <summary>The shortest rotation that takes `from` onto `to`, both unit
    /// vectors.</summary>
    public static Quat between(Vec3 from, Vec3 to)
    {
        float d = from.dot(to);
        if (d < -0.999999f)
        {
            // dead astern: the axis is not determined by the two vectors, and any
            // square one turns the nose right round
            var axis = from.cross(UP);
            if (axis.len2 < 1e-6f) axis = from.cross(FWD);
            return axis_angle(axis, MathF.PI);
        }
        var c = from.cross(to);
        return new Quat(1f + d, c.x, c.y, c.z).unit;
    }

    /// <summary>The attitude whose nose is on `fwd` with its wing as level as
    /// `up_hint` allows: what a round leaves the tube wearing, and what the roll
    /// stage rebuilds from the flight path every tick before it rolls.</summary>
    public static Quat look(Vec3 fwd, Vec3 up_hint)
    {
        var f = fwd.unit;
        var q = between(FWD, f);
        var up = q.rotate(UP);
        var want = up_hint - f * up_hint.dot(f);
        if (want.len2 < 1e-8f) return q;      // the hint says nothing about the bank
        want = want.unit;
        float err = MathF.Atan2(want.dot(f.cross(up)), want.dot(up));
        return (axis_angle(f, err) * q).unit;
    }
}
