// One question every driver and every gun asks: is this hull at the wrench?
//
// A rearm job (`Systems/Rearm.cs`) holds a pilot's machine where it stands and
// kills his triggers while it runs, and an AI crew's supply (`Systems/AI/Supply/`)
// is the same ten-second state with a different bill: both write
// `work_remaining_time` and both are answered here.  The gate is a library, not a
// system - it holds no state and runs nothing; it exists so the player's gate and
// the crew's are one expression that cannot drift apart.

namespace Mech.Server.Systems.AI;

public static class WorkGate
{
    /// <summary>Is this hull servicing - a job at the wrench, a crew's supply
    /// stop?  While it is, `Systems/PlayerInput.cs` clears the stick and both
    /// triggers, `AiMove` clears the drive intent, `AiFire` holds the triggers and
    /// `AiDisperse` launches nothing.  Looking around stays allowed: the gate is
    /// about what the machine does, not where the sight points.</summary>
    public static bool busy(World world, int eid) =>
        busy(world.ecs.fv("work_remaining_time")[eid]);

    /// <summary>The same question asked of a row already in hand.</summary>
    public static bool busy(float work_remaining) => work_remaining > 0f;
}
