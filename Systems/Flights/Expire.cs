// Battery and wire: the round's `life` and its maximum flight distance, both
// settled before anything moves, plus the one place `proj_age` is counted.
//
// A round that runs out either cooks off where it stands (`expire_burst`: the top
// attack's battery, a beam rider's wire) or is simply gone (a bullet and a
// rocket, which leave nothing behind).  Both are written into the
// `first_hit_record` as a contact at t=0, so `Impact` treats them like any other
// ending instead of a third special case.
//
// This is where a tick's leg list starts (`sweep.begin()`), and the round that has
// run out of battery or wire stops where it stands before this tick's move.
//
// `Arm` follows it and is the one place a tick's flight state is reset: the record
// re-armed, the leg's start published, and the accumulator the force stages add into
// zeroed.  Every round the record owns is armed here, so no later stage re-arms and
// a stage that skips a condemned round skips it for the same reason.

namespace Mech.Server.Systems;

public static partial class Flights
{
    public static class Expire
    {
        public static void run(World world, float dt)
        {
            var e = world.ecs;
            world.sweep.begin();                 // this tick's leg list starts here
            // every round, whatever it flies as: the schema is the `PROJ_COMPS`
            // half, and `groups` walks the four kinds' archetypes in the same
            // order `world.projectiles()` hands their ids out in
            foreach (var g in e.groups(RoundColumns.names))
            {
                var c = new RoundColumns(g);
                foreach (var r in c)
                {
                    var wd = Defs.WEAPONS[r.wid];
                    r.age += dt;
                    r.life -= dt;
                    bool out_of_life = r.life <= 0f;
                    bool out_of_wire = wd.maxdist > 0f && r.trav >= wd.maxdist;
                    if (!out_of_life && !out_of_wire) continue;
                    // the wire always cooks off; running out of battery depends on
                    // the round
                    bool burst = out_of_wire || wd.expire_burst;
                    r.hit_t = 0f;
                    r.hit_kind = burst ? Defs.HIT_EXPIRE : Defs.HIT_VANISH;
                    r.hit_unit = -1;
                    r.hit_mod = 0;
                    r.hit_gap = 0f;
                    r.hit_pos = r.pos;
                }
            }
        }
    }

    /// <summary>Re-arm every round's record and zero the flight state it is about to
    /// accumulate into.
    ///
    /// The record half is the round's own (`_arm`), the zeroing half is the winged
    /// round's: `acc`, `a_dir` and `a_want` are this tick's demand and this tick's
    /// force sum, so they start at zero and nothing carries over.  A round that
    /// `Expire` condemned keeps its contact - `_arm` leaves its record alone - and its
    /// accumulator is never read, because no stage moves a condemned round.</summary>
    public static class Arm
    {
        public static void run(World world, float dt)
        {
            var e = world.ecs;
            foreach (var g in e.groups(RoundColumns.names))
            {
                var c = new RoundColumns(g);
                foreach (var r in c) _arm(r);
            }
            foreach (var g in e.groups(AccColumns.names))
            {
                var c = new AccColumns(g);
                foreach (var r in c) r.clear();
            }
        }
    }

    /// <summary>The columns the force stages accumulate into: this tick's demand on
    /// the wing, the direction it is asked for, and the sum the four force stages
    /// add up.  `Arm` zeroes them; every later stage only adds.</summary>
    public sealed class AccColumns : Columns<AccRow>
    {
        public float[] acc = null!, a_dir = null!, a_want = null!;

        internal static readonly string[] names = { "acc", "a_dir", "a_want" };

        public AccColumns(Group g) : base(g) { bind(g); }

        public override string[] Names => names;

        protected override void bind(Group g)
        {
            acc = g.f("acc"); a_dir = g.f("a_dir"); a_want = g.f("a_want");
        }

        public override AccRow row(int i) => new AccRow(this, i);
    }

    /// <summary>One round's accumulation buffers.  Nothing reads them here: `Arm`
    /// zeroes the row and the force stages add into it.</summary>
    public readonly struct AccRow : IRow<AccColumns>
    {
        private readonly AccColumns _c;
        public readonly int i;

        public AccRow(AccColumns c, int i) { _c = c; this.i = i; }

        public AccColumns columns => _c;
        public int index => i;
        public int eid => _c.ids[i];

        /// <summary>The force sum of this tick, in m/s².</summary>
        public Vec3 acc
        {
            get => new(_c.acc[i * 3], _c.acc[i * 3 + 1], _c.acc[i * 3 + 2]);
            set
            {
                _c.acc[i * 3] = value.x;
                _c.acc[i * 3 + 1] = value.y;
                _c.acc[i * 3 + 2] = value.z;
            }
        }
        /// <summary>The direction the wing is being asked for.</summary>
        public Vec3 a_dir
        {
            get => new(_c.a_dir[i * 3], _c.a_dir[i * 3 + 1], _c.a_dir[i * 3 + 2]);
            set
            {
                _c.a_dir[i * 3] = value.x;
                _c.a_dir[i * 3 + 1] = value.y;
                _c.a_dir[i * 3 + 2] = value.z;
            }
        }
        /// <summary>How much of it: the demand's magnitude.</summary>
        public ref float a_want => ref _c.a_want[i];

        /// <summary>Nothing carries over: this tick's demand starts at zero.</summary>
        public void clear()
        {
            acc = Vec3.zero;
            a_dir = Vec3.zero;
            a_want = 0f;
        }
    }
}
