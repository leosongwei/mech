// Why a head points where it does: one word per branch of the intent system that
// chose the direction.
//
// It is a diagnostic - nothing reads it to decide anything and it is not on the wire
// - and the names are spelled out because two platforms write into the same column:
// a word says which platform and which branch, so a capture of `gaze_state` reads
// like a log line.  The values are grouped: 0 is "nothing chose yet", 1..5 are the
// crew's five branches (`Systems/AI/Watch.cs`), 6..7 are the munitions'
// (`Systems/Flights/Look.cs`).
//
// `Systems/AI/Watch.cs`, `Systems/Flights/Look.cs` and `Systems/Seeker.cs` are the
// only writers.

namespace Mech.Server.Systems;

public static class GazeState
{
    public const byte none = 0;                       // nothing has chosen a direction

    // ---- a machine's crew -------------------------------------------------
    public const byte crew_sweep = 1;                 // nothing worth looking at: the stalest slot
    public const byte crew_target = 2;                // a belief: the head is on the hull it fights
    public const byte crew_alarm = 3;                 // a slot scored highest and the head went to it
    public const byte crew_alarm_turn = 4;            // ...and the head is still on its way there
    public const byte crew_alarm_stay = 5;            // a slot scored, but the head keeps its bearing

    // ---- a guided round ---------------------------------------------------
    public const byte loitering_munition_search = 6;  // no lock: the optical axis sweeps and searches
    public const byte seeker_stare = 7;               // a lock: the axis is on the stare point
}
