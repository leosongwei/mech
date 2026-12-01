// The names of everything an AI crew is: its identity tags and its state word.
//
// A crew is a *component*, decided once at `World.spawn_unit(crew: true)` - never
// a type switch and never a per-row `owner` test.  Three questions are answered
// separately, because they are separate things:
//
//   * who drives - `ai_crew` (every AI hull owns it, and no pilot's hull does);
//   * how it aims - `mech_ai` (a sight on the roof and two arms), `foot_ai` (a man
//     turns his whole body onto it), `vehicle` (its own type's tag: a turret on a
//     hull the driver steers);
//   * what it is doing - `crew_engage` (it fights ground targets) plus a mission
//     tag (`front_mission`, `raider`).
//
// A query is a conjunction, so the tags are positive: `March`-style "moves but is
// not wheeled" would need a per-row subtraction and a tag does not.  A mech crew
// carries `ai_crew` + `mech_ai`; a raider carries the same two plus `raider`;
// a defence post carries them with no `crew_engage` at all, which is why it never
// picks a ground fight and still shoots missiles down.

namespace Mech.Server.Systems.AI;

public static class AiTags
{
    public const string CREW = "ai_crew";         // driven by a crew
    public const string MECH = "mech_ai";         // ...and it is a mech's crew
    public const string FOOT = "foot_ai";         // ...or a man's
    public const string ENGAGE = "crew_engage";   // it fights ground targets
    public const string FRONT = "front_mission";  // ...on the lane
    public const string RAID = "raider";          // ...on a raiding party's own route
}

/// <summary>The one *posture* word (`ai_state`), and the only vocabulary a driver
/// reads.  It is written in one place - `Systems/AI/Behaviors/AiMove.cs` - because
/// it is the answer to "how is this machine moving this tick": walking the lane
/// (ADVANCE), standing to work a target it can see (ENGAGE), standing and hosing the
/// point it last saw one at (SUPPRESS), or holding a ring it has taken (ASSAULT /
/// HOLD).
///
/// What a hull is *doing* is a different question and lives in different components
/// (`Systems/AI/Tasks/Tags.cs`): the task layer owns `ai_task_kind` / `ai_task_phase`,
/// and a mission phase never has to share a byte with a speed.</summary>
public static class AiState
{
    public const byte ADVANCE = 0;      // follow the route the mission chose
    public const byte ASSAULT = 1;      // stand in the capture ring
    public const byte HOLD = 2;         // the town is ours: stay and keep it
    public const byte ENGAGE = 3;       // a target is in sight: work it
    public const byte SUPPRESS = 4;     // lost it: keep firing at where it was
}
