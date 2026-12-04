// The observation slot: what a task wants looked at, offered to the wheel.
//
// The aperture itself is not this system's `Systems/AI/Watch.cs` decides where the
// head points, from the alarm wheel, and `Systems/Sight/Slew.cs` turns it there.  What
// a mission can add is an *interest*: while a hull is holding a town or launching a
// batch of loitering rounds, the ground those rounds are for is worth a slot in the
// wheel, so the head sweeps past the objective between alarms instead of round the
// back of the machine.
//
// It is a weight, not a command: the same slot is what a sighting, a near miss and a
// designator write to, and any of them outranks it (`Wheel.TGT_W`).  A task therefore
// cannot make a crew look away from a threat, which is the property the wheel exists
// to keep.

namespace Mech.Server.Systems.AI;

/// <summary>What the observation slot reads: the task's own state, where the hull
/// stands, and the wheel it offers its interest to.  One hull, one row.</summary>
public sealed class ObserveColumns : Columns<ObserveRow>
{
    public byte[] kind = null!, phase = null!;
    public float[] x = null!, z = null!, pos = null!;
    /// <summary>The alarm wheel's slot table: a machine has one, a man has not
    /// (`Components.ALARM_COMPS`).</summary>
    public float[] wheel = null!;

    private static readonly string[] names =
    {
        "ai_task_kind", "ai_task_phase", "ai_task_x", "ai_task_z", "pos", "tgt",
    };

    /// <summary>Every mech with a mission and a wheel behind its head.</summary>
    public static readonly string[] OnObserve = Components.Cat(names, AiTags.MECH);

    public ObserveColumns(Group g) : base(g) { bind(g); }

    public override string[] Names => names;

    protected override void bind(Group g)
    {
        kind = g.u8("ai_task_kind"); phase = g.u8("ai_task_phase");
        x = g.f("ai_task_x"); z = g.f("ai_task_z"); pos = g.f("pos");
        wheel = g.f("tgt");
    }

    public override ObserveRow row(int i) => new ObserveRow(this, i);
}

/// <summary>One hull's interest: what the task wants looked at, offered as a bearing
/// like any other wheel entry.</summary>
public readonly struct ObserveRow : IRow<ObserveColumns>
{
    private readonly ObserveColumns _c;
    public readonly int i;

    public ObserveRow(ObserveColumns c, int i) { _c = c; this.i = i; }

    public ObserveColumns columns => _c;
    public int index => i;
    public int eid => _c.ids[i];

    public byte kind => _c.kind[i];
    public byte phase => _c.phase[i];

    /// <summary>The bearing to the objective this task named: `(-1, -1)` where the task
    /// has none.</summary>
    public (float dx, float dz) objective
    {
        get
        {
            float dx = _c.x[i] - _c.pos[i * 3];
            float dz = _c.z[i] - _c.pos[i * 3 + 2];
            return (dx, dz);
        }
    }

    /// <summary>Offer that bearing to the wheel, as an entry that ages like any
    /// other.</summary>
    public void look(float dx, float dz, float life, float weight) =>
        Wheel.mark(_c.wheel, i, Wheel.slot_of(MathF.Atan2(dz, dx)), life, weight);
}

public static class AiObserve
{
    /// <summary>s a task's interest lasts once it stops being renewed: the wheel ages
    /// a sighting over `Wheel.TGT_LIFE` seconds, and an interest is an aging entry like
    /// any other.</summary>
    public const float INTEREST_LIFE = 2.0f;

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(ObserveColumns.OnObserve))
        {
            var c = new ObserveColumns(g);
            foreach (var r in c)
            {
                if (!wants_look(r.phase, r.kind)) continue;
                var (dx, dz) = r.objective;
                if (dx * dx + dz * dz < 1f) continue;
                r.look(dx, dz, INTEREST_LIFE, Wheel.TGT_W);
            }
        }
    }

    /// <summary>The tasks with somewhere worth watching: a hull holding a town watches
    /// its ring, one that has just launched a batch watches where the batch is going,
    /// and a hull on its way back watches the depot it is going to.</summary>
    private static bool wants_look(byte phase, byte kind) =>
        kind == TaskKind.CAPTURE_TOWN && (phase == TaskPhase.CAPTURING || phase == TaskPhase.HOLDING)
        || kind == TaskKind.RELEASE_LOITER_ALL && phase == TaskPhase.RELEASING
        || kind == TaskKind.SUPPLY && phase == TaskPhase.RETURNING;
}
