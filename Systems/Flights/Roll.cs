// The ailerons: the wing points where the body is rolled, and the body rolls at a
// rate of its own.
//
// Every other winged kind is flown as if its wing could be turned anywhere square to
// the flight path the instant the guidance asked.  That is a side-slip, and for a
// round that lives four minutes over the same town it is also the wrong aeroplane:
// the munition has one surface per wing, no rudder and no thrust vectoring, so the
// only way it can point its lift sideways is to roll the whole airframe onto its side
// and pull.
//
// So the guidance's demand is not the wing's direction.  It is what the autopilot
// rolls toward: this stage reads the attitude the round already has, measures the bank
// between the wing's normal and the demand, and spends it at no more than
// `DRONE_ROLL_RATE` - then writes what the wing *is* pointing at back into `a_dir`,
// which is the direction the lift stage will actually pull in.
//
// Three things follow from that, and all three are the point of the exercise:
//
//   * a turn costs a roll first, so the round banks into the turn and comes out of it
//     level, instead of sliding sideways round a corner with its wings flat;
//   * while the bank is being established the vertical channel is not being paid, so
//     a hard turn at low speed sags - which is what the height channel is there to
//     answer, and what makes a hand-over of the wing between "turn" and "hold up"
//     something the airframe does rather than a vector sum;
//   * the attitude is integrated, not recomputed: a round that has been rolled 40
//     degrees stays rolled until the demand or the flight path changes it.
//
// The attitude's pitch half is not this stage's business.  The nose is on the flight
// path by construction (`Quat.look` is rebuilt from `vhat` every tick) and the angle
// of attack on top of that is `AoA`'s one line, so what the quaternion carries is the
// bank and nothing else.  One reader divides the two back out of it: the client, which
// draws the round from the flight path and the bank angle (`frontend/src/scene/`).

namespace Mech.Server.Systems;

public static partial class Flights
{
    /// <summary>The roll channel's gains.  `K_BANK` sizes the aileron for a bank error;
    /// the cap on the rate is the airframe's, and lives in `Defs` with the rest of the
    /// munition's numbers.</summary>
    private const float K_BANK = 8.0f;    // 1/s, bank error -> roll rate

    /// <summary>A round with an attitude: its body's orientation, the flight direction
    /// it is rebuilt against, and the demand it is rolled onto.  A rocket, a beam rider
    /// and a top attack own no such column and are out of this pass by construction.
    /// </summary>
    public sealed class AttitudeColumns : Columns<AttitudeRow>
    {
        public float[] att = null!, vhat = null!, adir = null!;
        public float[] hit_t = null!;

        internal static readonly string[] names = { "att", "vhat", "a_dir", "first_hit_t" };

        public AttitudeColumns(Group g) : base(g) { bind(g); }

        public override string[] Names => names;

        protected override void bind(Group g)
        {
            att = g.f("att"); vhat = g.f("vhat"); adir = g.f("a_dir");
            hit_t = g.f("first_hit_t");
        }

        public override AttitudeRow row(int i) => new AttitudeRow(this, i);
    }

    /// <summary>One rolling round: which columns, which row.  Field-free like every
    /// other row (`Ecs/Columns.cs`): `r.att` is the buffer element itself, so a
    /// bank written back lands in the archetype with no write-back step.</summary>
    public readonly struct AttitudeRow : IRow<AttitudeColumns>
    {
        private readonly AttitudeColumns _c;
        public readonly int i;

        public AttitudeRow(AttitudeColumns c, int i) { _c = c; this.i = i; }

        public AttitudeColumns columns => _c;
        public int index => i;
        public int eid => _c.ids[i];

        public Quat att
        {
            get => Quat.at(_c.att, i);
            set => value.store(_c.att, i);
        }

        public Vec3 vhat =>
            new(_c.vhat[i * 3], _c.vhat[i * 3 + 1], _c.vhat[i * 3 + 2]);

        public Vec3 adir
        {
            get => new(_c.adir[i * 3], _c.adir[i * 3 + 1], _c.adir[i * 3 + 2]);
            set
            {
                _c.adir[i * 3] = value.x;
                _c.adir[i * 3 + 1] = value.y;
                _c.adir[i * 3 + 2] = value.z;
            }
        }

        public ref float hit_t => ref _c.hit_t[i];
    }

    /// <summary>The bank an attitude is wearing, in radians about the flight path and
    /// positive with the right wing down: zero is the wing level, and +-pi is a wing on
    /// its back.  This is the one number a snapshot has to carry for the client to draw
    /// a rolling round, and the one the harness reads to measure the roll.</summary>
    internal static float bank_of(Quat q, Vec3 vhat)
    {
        var up = q.rotate(Quat.UP);
        up = up - vhat * up.dot(vhat);
        var level = new Vec3(0f, 1f, 0f) - vhat * vhat.y;
        return MathF.Atan2(up.dot(vhat.cross(level)), up.dot(level));
    }

    public static class Roll
    {
        public static void run(World world, float dt)
        {
            foreach (var g in world.ecs.groups(AttitudeColumns.names))
            {
                var c = new AttitudeColumns(g);
                foreach (var r in c)
                {
                    if (!flying(r.hit_t)) continue;
                    var vhat = r.vhat;

                    // The wing flies on the path.  The stored attitude's nose is its
                    // own from a tick ago, and the path has turned since: the shortest
                    // rotation onto it removes that difference and leaves the bank
                    // exactly as the ailerons left it.
                    var q = (Quat.between(r.att.rotate(Quat.FWD), vhat) * r.att).unit;
                    var up = q.rotate(Quat.UP);
                    up = (up - vhat * up.dot(vhat)).unit;
                    if (up.len2 < 1e-6f) up = Quat.look(vhat, Quat.UP).rotate(Quat.UP);

                    // The bank still to be spent, signed about the flight path: zero
                    // when the wing already points at the demand, and +-pi when it
                    // points away from it.  A demand of zero - a round told nothing, or
                    // one whose law asked for nothing at all - holds the bank it has.
                    var want = r.adir;
                    float bank = want.len2 > 1e-9f
                        ? MathF.Atan2(want.dot(vhat.cross(up)), want.dot(up))
                        : 0f;
                    float step = MathUtil.clamp(K_BANK * bank, -Defs.DRONE_ROLL_RATE,
                                                Defs.DRONE_ROLL_RATE) * dt;
                    q = (Quat.axis_angle(vhat, step) * q).unit;
                    r.att = q;

                    // what the wing is pointing at now: the direction this tick's lift
                    // pulls in, and - with `a_want` beside it - the whole of the
                    // demand the airframe's later stages see
                    r.adir = q.rotate(Quat.UP);
                }
            }
        }
    }
}
