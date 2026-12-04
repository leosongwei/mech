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

public static class AiObserve
{
    /// <summary>s a task's interest lasts once it stops being renewed: the wheel ages
    /// a sighting over `Wheel.TGT_LIFE` seconds, and an interest is an aging entry like
    /// any other.</summary>
    public const float INTEREST_LIFE = 2.0f;

    /// <summary>Every mech with a mission whose crew carries a wheel behind its head:
    /// a man has none, so the query is the platform (`Components.ALARM_COMPS`).</summary>
    public static readonly string[] OnObserve = Components.Cat(
        Components.Cat(AiTaskColumns.OnMech, CrewColumns.names), "tgt");

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        foreach (var g in e.groups(OnObserve))
        {
            var c = new AiTaskColumns(g);
            var crew = new CrewColumns(g);
            foreach (var t in c)
            {
                if (!wants_look(t.phase, t.kind)) continue;
                float dx = t.x - t.pos.x, dz = t.z - t.pos.z;
                if (dx * dx + dz * dz < 1f) continue;
                crew.row(t.index).mark_sighting(MathF.Atan2(dz, dx), INTEREST_LIFE,
                                                Wheel.TGT_W);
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
