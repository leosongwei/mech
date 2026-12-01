// The AI block, in pipeline order, as the list a mode hands to `World`.
//
// The block is a *pipeline*, not a call tree: every entry is one `run(World, float)`
// and the order between them is the only coordination there is, so it is written
// down once, here.  A mode picks the block it wants - the battle runs the lane and
// the raiding parties, the range runs the lane only (its `debug_spawn` drones) plus
// the defence post, and a mode whose hulls only shoot missiles down runs the last
// three lines of `defence()`.
//
// Driving is not in here.  A crew writes an intent; `Systems/Movement/` turns it
// into wheels, legs and a position, in the shared part of the pipeline.
//
// The mission half is five stages, in this order and for these reasons:
//
//   1. **policies** (`AiTaskFront`, `AiTaskRaid`, `AiSupplyPolicy`) queue work.  They
//      read the world of last tick - the town `Waves` wrote, the arrival the driver
//      reported - and they write no task state, only queue records;
//   2. **the queue** retires a finished task and fills an empty slot from the head,
//      so a hull that finished a way point this tick starts the next one in the same
//      tick;
//   3. **the navigator** reads the driver's arrival record and validates the route,
//      then **the planner** makes the route the task now needs;
//   4. **the executor** advances the phase and writes the verdict - and the supply
//      its own four phases;
//   5. **the behaviours** read the phase and submit: gaze, `nav_*`, sight and trigger,
//      the launcher.  Each of them is the only writer of its own final components.

namespace Mech.Server.Systems.AI;

public static class Pipeline
{
    /// <summary>Everything but the missions: the rounds in the air, the alarm, and
    /// what a crew can see.
    ///
    /// `Watch` and `Slew` sit in front of `Sense` on purpose: the attention is decided
    /// from the belief `Sense` wrote last tick (`belief_age == 0` still means "seen",
    /// because only `Sense` walks the age on), the head is turned here, and the cone
    /// `Sense` looks through this tick is the one that came out.  The datalink bearings
    /// are written before `Watch` so shared contacts can steer it.
    ///
    /// A guided round's head is turned at the other end of the tick, by the same
    /// `Slew.round` and against the same `Scan`: it must be turned after its intent
    /// system has written the search or the stare and before `Flights.Guidance` reads
    /// the lock (`Core/World.cs`).
    /// </summary>
    private static void sense(List<Action<World, float>> into)
    {
        into.Add(Threats.run);      // this tick's guided rounds, once for everybody
        into.Add(Intercept.run);    // who has one coming for it: ai_cover / ai_threat
        into.Add(link_step);        // current datalink-only bearings
        into.Add(Watch.run);        // gaze_state: where the aperture wants to point
        into.Add(Slew.hull);        // ...and turning it there at the head's own rate
        into.Add(Sense.run);        // ai_timer: look for a target, through that cone
    }

    /// <summary>`Link.run` takes no `dt`; the pipeline entry is one function so the
    /// tick dump names it instead of a compiler-generated closure.</summary>
    private static void link_step(World world, float dt) => Link.run(world);

    /// <summary>The mission in five stages, for every mech that has one.</summary>
    private static void missions(List<Action<World, float>> into)
    {
        into.Add(AiTaskFront.run);    // the lane: queue the next way point
        into.Add(AiTaskRaid.run);     // the parties: choose the weak spot, queue the town
        into.Add(AiSupplyPolicy.run); // hurt or low: latch a supply and queue it
        into.Add(AiTaskQueue.run);    // retire what is finished, pop the head
        into.Add(AiNavigate.run);     // the driver's arrival, and a route that still exists
        into.Add(AiPlan.run);         // the route this task needs
        into.Add(AiTaskExecute.run);  // advance the phase, write the verdict
        into.Add(AiSupply.run);       // the way back, and the ten seconds at the wrench
    }

    /// <summary>The four behaviour slots plus the posture that feeds them.  Each is
    /// the only writer of its own components: `AiMove` of `nav_*`, `AiFire` of
    /// `sight_*` / `trigger`, `AiDisperse` of the loitering tubes, `AiObserve` of a
    /// mission's interest in the wheel, `AiManeuver` of the weave's own phase.</summary>
    private static void behaviors(List<Action<World, float>> into)
    {
        into.Add(AiObserve.run);
        into.Add(AiManeuver.run);
        into.Add(AiMove.run);        // a mech: the task's posture
        into.Add(AiLane.run);        // a carrier or a man: the lane, unchanged
    }

    /// <summary>The guns, one platform each: the only writer of that platform's
    /// trigger, whether it is aimed at a hull or at a missile.</summary>
    private static void engage(List<Action<World, float>> into)
    {
        into.Add(AiFire.run);
        into.Add(EngageVehicle.run);
        into.Add(EngageFoot.run);
    }

    /// <summary>A battle: the lane front and the raiding parties.</summary>
    public static List<Action<World, float>> battle()
    {
        var into = new List<Action<World, float>>();
        sense(into);
        missions(into);
        behaviors(into);
        into.Add(Paths.run);        // a hull that has run out of road: the facet navmesh
        engage(into);
        into.Add(AiDisperse.run);   // the loitering tubes, after the gun has had its say
        into.Add(Wander.run);       // civilians
        return into;
    }

    /// <summary>The range: no parties, but a drone a pilot drops there fights like
    /// a lane hull, and the defence post is a crew with a radar and no ground fight.
    /// </summary>
    public static List<Action<World, float>> range()
    {
        var into = new List<Action<World, float>>();
        sense(into);
        missions(into);
        behaviors(into);
        into.Add(Paths.run);
        engage(into);
        into.Add(AiDisperse.run);
        into.Add(Wander.run);
        return into;
    }

    /// <summary>Missile defence and nothing else: what a hull that never picks a
    /// ground fight runs (the range's post).</summary>
    public static List<Action<World, float>> defence()
    {
        var into = new List<Action<World, float>>();
        sense(into);
        into.Add(AiFire.run);
        into.Add(EngageVehicle.run);
        return into;
    }
}
