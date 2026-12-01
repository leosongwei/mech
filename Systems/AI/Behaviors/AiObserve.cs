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

    public static void run(World world, float dt)
    {
        var e = world.ecs;
        var pos = e.fv("pos");
        foreach (var g in e.groups(AiTaskColumns.OnMech))
        {
            if (!g.has("tgt")) continue;                  // a man carries no wheel
            var c = new AiTaskColumns(g);
            var tgt = g.f("tgt");
            foreach (var t in c)
            {
                int i = t.index;
                if (!wants_look(c.phase[i], c.kind[i])) continue;
                int eid = t.eid;
                float dx = c.x[i] - pos.get(eid, 0), dz = c.z[i] - pos.get(eid, 2);
                if (dx * dx + dz * dz < 1f) continue;
                int slot = Wheel.slot_of(MathF.Atan2(dz, dx));
                Wheel.mark(tgt, i, slot, INTEREST_LIFE, Wheel.TGT_W);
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
