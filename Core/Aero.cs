// The air as an airframe meets it: what the flow is doing relative to the body, and
// the coefficients that turn that into the forces and moments on it.
//
// The loitering munition is the one round flown as an aeroplane.  Its attitude is a
// state of its own, its wing makes lift only where the wing is pointed, and the
// elevator, the ailerons and the rudder are deflected by an autopilot rather than by a
// guidance law (`Systems/Flights/Body.cs`).  This file is the half of that which the
// air answers: `AirData.measure` is the flow in body axes, and the five functions below
// are the coefficients, the force and the moment it produces.
//
// The other three winged kinds are point masses with one angle of attack
// (`Systems/Flights/Airframe.cs`): they own no attitude and are handed the lift they
// asked for, in the direction they asked for it, so nothing here is read for them.
//
// The body frame is the one `Quat` declares: +X out of the nose, +Y out of the wing's
// top, +Z out of the right wing.  A rate is therefore a *vector* about those three
// axes in that order - +X rolls the right wing down, -Y swings the nose right, +Z
// pitches the nose up - which is why `body_rate` is a 3-float column and not three
// named floats.
//
// Every stability and damping derivative is negative in this frame, and every control
// derivative is positive in the direction its channel is commanded.  The sign of a
// coefficient then says what it does: a negative `pitch_stability` holds the nose into
// the flow, a positive `roll_control` rolls the right wing down on a positive aileron.

namespace Mech.Server;

/// <summary>The dimensions and the coefficients of a body-frame airframe.
///
/// Geometry and mass stay in `WeaponDef` (`mass`, `dia`, `body`) because every kind of
/// round has them; what is here is only what an airframe flown as an aeroplane needs,
/// and a kind whose rounds are point masses owns no instance.
///
/// The three lengths are three different jobs.  `wing_area` is the reference the
/// coefficients are written on, `span` and `chord` are the arms they act on - a roll
/// moment is `q S b Cl`, a pitch moment is `q S c Cm` - and `span/(2V)` and
/// `chord/(2V)` are the times that make a rate non-dimensional.</summary>
public sealed class AirframeDef
{
    public float wing_area;         // m², the reference area
    public float span;              // m, tip to tip
    public float chord;             // m, mean chord
    /// <summary>kg·m² about body X (nose), Y (wing's top), Z (right wing).</summary>
    public Vec3 inertia;

    public float lift_slope;        // CL per rad of angle of attack
    public float angle_stall;       // rad, the angle the wing stops making lift at
    public float drag_zero;         // CD at no lift
    public float drag_induced;      // K in CD = CD0 + K CL²
    public float drag_side;         // CD per rad² of side-slip
    public float side_slope;        // CY per rad of side-slip (negative: the fin is pushed away)

    public float pitch_stability;   // Cm per rad of angle of attack (negative: nose to the flow)
    public float pitch_damping;     // Cm per rad of q c/(2V) (negative)
    public float pitch_control;     // Cm per unit elevator
    public float roll_damping;      // Cl per rad of p b/(2V) (negative)
    public float roll_control;      // Cl per unit aileron
    public float roll_dihedral;     // Cl per rad of side-slip (negative: a slip rolls away from it)
    public float yaw_stability;     // Cn per rad of side-slip (negative: nose into the wind)
    public float yaw_damping;       // Cn per rad of r b/(2V) (negative)
    public float yaw_control;       // Cn per unit rudder

    /// <summary>The lift coefficient the linear slope reaches at the stall: the most the
    /// wing makes, and the ceiling a demand is read against.</summary>
    public float lift_ceiling => lift_slope * angle_stall;
}

/// <summary>The flow as this airframe sees it, all of it derived from the two states it
/// has (`attitude`, `vel`) and none of it stored.
///
/// Angles are signed against the body frame: a positive angle of attack has the air
/// coming from below the nose, a positive side-slip from the right wing.</summary>
public readonly struct AirData
{
    /// <summary>The air's velocity relative to the airframe, in body axes, m/s.</summary>
    public readonly Vec3 air_velocity;
    public readonly float speed;             // m/s
    public readonly float angle_of_attack;   // rad, + when the air comes from below
    public readonly float side_slip;         // rad, + when the air comes from the right
    public readonly float dynamic_pressure;  // Pa

    private AirData(Vec3 air_velocity, float speed, float alpha, float beta, float qbar)
    {
        this.air_velocity = air_velocity;
        this.speed = speed;
        this.angle_of_attack = alpha;
        this.side_slip = beta;
        this.dynamic_pressure = qbar;
    }

    /// <summary>Read the flow off an orientation and a velocity.
    ///
    /// The velocity goes into body axes through the conjugate of the attitude - the
    /// rotation the airframe's own axes make - and the two angles fall out of it: the
    /// angle between the nose and the flow's projection on the plane of the wing, and
    /// the angle between that projection and the nose measured out to the right wing.
    /// A round flying exactly where it points reads zero for both, and one that has
    /// just banked without yawing reads a side-slip that grows with the bank.
    ///
    /// A positive side-slip has the air arriving over the right wing: the round is
    /// translating to its own right, its nose is to the left of the path, and the fin is
    /// about to push the nose back onto it.</summary>
    public static AirData measure(Quat attitude, Vec3 velocity)
    {
        float speed = velocity.len;
        var vhat = speed > 1e-6f ? velocity / speed : Quat.FWD;
        var air = attitude.conjugate.rotate(vhat);
        float alpha = MathF.Atan2(-air.y, MathF.Max(air.x, 1e-4f));
        float beta = MathF.Atan2(air.z, MathF.Max(air.x, 1e-4f));
        return new AirData(air, speed, alpha, beta, 0.5f * Flight.RHO * speed * speed);
    }
}

/// <summary>The coefficients, the force and the moment.  Pure functions of the flow,
/// the deflection and the rate, so the autopilot can ask what a deflection would do
/// before it asks for it (`Systems/Flights/Body.cs`).</summary>
public static class Aero
{
    /// <summary>How much of the peak the wing still holds once the flow has fully
    /// separated, as a fraction: past the stall the lift decays to this and stays.</summary>
    private const float STALL_HOLD = 0.60f;

    /// <summary>The lift coefficient at this angle of attack: the linear slope up to
    /// the stall, then a decaying plateau.
    ///
    /// The autopilot's own ceiling sits below `angle_stall`, so the plateau is only
    /// reached by a round that has been knocked past its envelope - which is what a
    /// stalled dive is, and the reason the wing stops answering.</summary>
    public static float lift_coefficient(AirframeDef def, float alpha)
    {
        float linear = def.lift_slope * alpha;
        float ceiling = def.lift_ceiling;
        if (MathF.Abs(linear) <= ceiling) return linear;
        float past = (MathF.Abs(alpha) - def.angle_stall) / MathF.Max(def.angle_stall, 1e-3f);
        float held = ceiling * MathF.Max(STALL_HOLD, 1f - past);
        return linear > 0f ? held : -held;
    }

    /// <summary>Profile drag, the drag a wing pays for making lift, and the drag a
    /// side-slip pays for presenting the fuselage to the flow.</summary>
    public static float drag_coefficient(AirframeDef def, float lift, float side_slip)
        => def.drag_zero + def.drag_induced * lift * lift
           + def.drag_side * side_slip * side_slip;

    /// <summary>The fin's side force.  Negative, because the surface is pushed away from
    /// the air that is arriving from the side.</summary>
    public static float side_coefficient(AirframeDef def, float side_slip)
        => def.side_slope * side_slip;

    /// <summary>The acceleration the air makes, in world axes, m/s².
    ///
    /// The lift pulls along the wing's own normal - the airframe's up axis with its
    /// component along the flow taken out - and not along whatever direction was asked
    /// for.  That is the whole difference between this kind and the other three: a
    /// round that wants its lift pointing somewhere else has to roll until its wing
    /// points there.
    ///
    /// Drag is along the flow and thrust along the nose, so both are written in body
    /// axes and rotated out with the rest.</summary>
    public static Vec3 force_acceleration(AirframeDef def, float mass, Quat attitude,
                                          Vec3 velocity, in AirData air, float thrust)
    {
        if (mass <= 1e-6f) return Vec3.zero;
        var flow = air.air_velocity.unit;
        if (flow.len2 < 1e-6f) flow = Quat.FWD;

        // the wing's normal: up, less its share along the flow.  A round that has been
        // pitched onto its back still has a well-defined normal, so the fallback is for
        // a flow that is exactly through the wing, not for an attitude
        var up = Quat.UP - flow * Quat.UP.dot(flow);
        up = up.len2 > 1e-8f ? up.unit : Quat.UP;

        float cl = lift_coefficient(def, air.angle_of_attack);
        float cd = drag_coefficient(def, cl, air.side_slip);
        float cy = side_coefficient(def, air.side_slip);

        var body = up * cl + Quat.RIGHT * cy - flow * cd;
        var accel = attitude.rotate(body) * (air.dynamic_pressure * def.wing_area / mass);
        return accel + attitude.rotate(Quat.FWD) * thrust;
    }

    /// <summary>The moment the air and the deflections make, in body axes, N·m.
    ///
    /// Each channel is its own arm: roll about the nose on the span, pitch about the
    /// right wing on the chord, yaw about the wing's top on the span.  A rate enters
    /// non-dimensionalised (`p b / 2V`), so a damping derivative means the same thing
    /// at every speed and the damping grows with the square of the speed like every
    /// other aerodynamic moment.</summary>
    public static Vec3 moment(AirframeDef def, in AirData air, Vec3 body_rate, Vec3 control)
    {
        float qbar = air.dynamic_pressure;
        float scale = qbar * def.wing_area;
        float speed = MathF.Max(air.speed, 1f);
        float span_time = def.span / (2f * speed);     // s per rad/s of roll or yaw
        float chord_time = def.chord / (2f * speed);   // s per rad/s of pitch

        float roll = scale * def.span
                     * (def.roll_damping * body_rate.x * span_time
                        + def.roll_dihedral * air.side_slip
                        + def.roll_control * control.x);
        float yaw = scale * def.span
                    * (def.yaw_damping * body_rate.y * span_time
                       + def.yaw_stability * air.side_slip
                       + def.yaw_control * control.y);
        float pitch = scale * def.chord
                      * (def.pitch_damping * body_rate.z * chord_time
                         + def.pitch_stability * air.angle_of_attack
                         + def.pitch_control * control.z);
        return new Vec3(roll, yaw, pitch);
    }

    /// <summary>The moment, per unit of each channel's deflection, at this flow: what the
    /// autopilot inverts to ask for a moment instead of for a deflection.  Zero at no
    /// dynamic pressure, which is how a round that has just left the tube has no
    /// authority over its own attitude.</summary>
    public static Vec3 control_power(AirframeDef def, in AirData air)
    {
        float scale = air.dynamic_pressure * def.wing_area;
        return new Vec3(scale * def.span * def.roll_control,
                        scale * def.span * def.yaw_control,
                        scale * def.chord * def.pitch_control);
    }

    /// <summary>The moment the airframe makes with the flow and its own rate, before any
    /// deflection: the term a command has to work against.</summary>
    public static Vec3 natural_moment(AirframeDef def, in AirData air, Vec3 body_rate)
        => moment(def, air, body_rate, Vec3.zero);
}
