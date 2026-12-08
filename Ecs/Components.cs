// Component registration.
//
// Every component is a dense buffer over the entities that own it; which
// components an entity owns is its *type* and is fixed when it spawns (see
// `Ecs/Ecs.cs`).  A component value of zero is therefore a perfectly valid
// value.
//
// The groups below are the component sets the spawning factories hand to
// `ECS.create`: one group per archetype.  Ported one for one from
// `backend/server/components.py` - the comments there carry the reasoning, and
// the ones that explain a rule rather than a line are kept here.

namespace Mech.Server;

public static class Components
{
    public static void register(ECS ecs)
    {
        // ---- lifecycle --------------------------------------------------
        // The engine's own component: every entity owns it, `ECS.create` appends it
        // to every component set.  1 means "flagged by `mark_deleted`, reap the row at
        // the end of the tick" (see `Ecs/Ecs.cs`).  No factory lists it.
        ecs.register(ECS.FLAG, Kind.U8);

        // ---- transform --------------------------------------------------
        // Two velocities, and the split is the whole point:
        //   `vel`     the velocity the entity is *actually* moving at - `pos` is
        //             advanced by it, every collision is solved against it, and a
        //             seeker may lead on it.  Every mover owns one.
        //   `vel_cmd` the velocity it was *told* to make - a pilot's stick, a
        //             crew's intent, a mode's patrol.  Intent, not physics.
        // `movement` is the only writer of a hull's `vel`; `projectiles` of a
        // round's; `smoke` of a canister's.
        ecs.register("pos", Kind.F, 3, 0.0);
        ecs.register("vel", Kind.F, 3, 0.0);            // the velocity it really has
        ecs.register("vel_cmd", Kind.F, 3, 0.0);        // the velocity it was told to make
        // Wheeled locomotion state - a car has a throttle, not a velocity, and
        // these three are what `movement._vehicle` integrates between ticks.
        ecs.register("wheel_speed", Kind.F);            // m/s along the hull, negative in reverse
        ecs.register("backout_t", Kind.F);              // s of reverse left, nose against something
        ecs.register("blocked_t", Kind.F);              // s the nose has been against something
        ecs.register("yaw", Kind.F);
        ecs.register("pitch", Kind.F);
        ecs.register("leg_yaw", Kind.F);
        ecs.register("turret_yaw", Kind.F);
        // Where the gunner is *looking*, as opposed to where the metal points.
        // For a mech the sight is a free turret on the roof: it answers the view
        // instantly, and `yaw` / `pitch` slew towards it at the machine's own
        // rates (`Systems/Gunnery.cs`), never the other way round.
        ecs.register("sight_yaw", Kind.F);
        ecs.register("sight_pitch", Kind.F);

        // ---- identity ---------------------------------------------------
        // `etype` is the entity's data (hull geometry, hp slots, which arm fires
        // what).  What an entity *is* lives in the marker components below: an
        // entity carries the tags of its type (`Defs.UNIT_DEFS[...]["tags"]`)
        // and every system queries the tag it can handle instead of switching on
        // the type.  A smoke puff has none of them, so no weapon can hit it and
        // no AI can pick it as a target.
        ecs.register("etype", Kind.U8);
        ecs.register("faction", Kind.U8);               // units and rounds only
        ecs.register("owner", Kind.I, 1, -1);           // player id, -1 = AI
        ecs.register("unit", Kind.U8);                  // a hull on the battlefield
        ecs.register("combat", Kind.U8);                // fights, may be fought, holds towns
        ecs.register("lockable", Kind.U8);              // an IR seeker can track it
        ecs.register("moves", Kind.U8);                 // has locomotion
        ecs.register("vehicle", Kind.U8);               // a wheeled hull: steers, does not strafe
        // a launcher that can fire a beam rider: it owns the laser's four channels
        // (`Components.BEAM_COMPS`), which is what a machine that can steer a round
        // has and a machine that cannot has nothing of
        ecs.register("designator", Kind.U8);
        ecs.register("datalink", Kind.U8);               // a vehicle that observes and shares armour contacts
        ecs.register("person", Kind.U8);                // a man on foot: a prox fuse goes off on him
        ecs.register("invulnerable", Kind.U8);          // rounds stop, damage does nothing
        // what it is *called*: an index into `World.names`, 0 for a hull with no
        // name at all (a car, a man, a base - they answer to their type).
        ecs.register("name_id", Kind.U16);
        // a round in the air that can itself be fought (`Systems/FirstHit.cs`,
        // `Systems/Mortality.cs`).  A plain bullet does not carry the tag.
        ecs.register("interceptable", Kind.U8);
        // ...and what a round *flies* as, one tag per kind (`Defs.KIND_TAGS`):
        // the same rule a hull's etype is a tag, so a flight system queries the
        // kind it knows instead of switching on `proj_kind`.
        ecs.register("bullet", Kind.U8);
        ecs.register("unguided_missile", Kind.U8);
        ecs.register("saclos", Kind.U8);
        ecs.register("top_attack", Kind.U8);
        ecs.register("drone", Kind.U8);

        // ---- health -----------------------------------------------------
        // One hull, one pool: `hp` is *the* health of the entity and `hp <= 0` is
        // what kills it.
        ecs.register("hp", Kind.F);
        ecs.register("hpmax", Kind.F);
        // A hull built out of separately damaged modules carries one extra pool
        // per arm, and *only* it does (the mech): the index is the weapon arm.
        ecs.register("arm_hp", Kind.F, 2, 0.0);
        ecs.register("arm_hpmax", Kind.F, 2, 0.0);
        // `dp` / `de`: penetration and blast armour, copied off the type at spawn
        // so the damage path never reads a definition dict.
        ecs.register("armor", Kind.F, 2, 0.0);
        // who put the last *lethal* hit in - the credit for a kill.
        ecs.register("last_hit", Kind.I, 1, -1);
        // the pilot of the round that took the last point off, whoever fired it:
        // -1 once a crew's round lands the point that counts.  `last_hit` keeps a
        // pilot's credit through a crew's finishing hit; this column is the
        // killing blow itself, and it is what the kill feed is announced on.
        ecs.register("last_pid", Kind.I, 1, -1);
        // ...and what killed it, frozen at the hit rather than looked up at the
        // death: the shooter may be a wreck by then.
        ecs.register("last_name", Kind.U16);            // the killer's name id, 0 = none
        ecs.register("last_fac", Kind.U8);              // the killer's side, 255 = unknown
        ecs.register("last_etype", Kind.U8);            // the killer's type, for a nameless one
        ecs.register("last_wid", Kind.U8);              // the weapon that took the point
        // ...and how far it came: metres from that weapon's muzzle to where the
        // round went off, -1 when there is no muzzle to measure from (a debug
        // knob's raw number).  Frozen with the rest, because the round is gone by
        // the time the death is judged (`Combat.HitAttributions`).
        ecs.register("last_dist", Kind.F, 1, -1.0);

        // ---- weapons ----------------------------------------------------
        ecs.register("weapon", Kind.U8, 2, 0);          // 0 = left arm, 1 = right arm
        ecs.register("ammo", Kind.I, 2, 0);
        ecs.register("mag", Kind.I, 2, 0);
        ecs.register("cool", Kind.F, 2, 0.0);
        ecs.register("reload_t", Kind.F, 2, 0.0);
        ecs.register("trigger", Kind.U8);               // bit0 left, bit1 right
        ecs.register("trigger_prev", Kind.U8);          // last tick's bits, for semi auto
        // The elevation the crew's fire control solved for each arm, and the only
        // thing a crew's gun fires at (`Core/FireControl.cs` -> `Weapons.fire`).
        // A pilot has none: his gun holds the sight setting he dialled in.
        ecs.register("aim_elev", Kind.F, 2, 0.0);
        // rearm work: seconds left at the wrench (`Systems/Rearm.cs`).
        ecs.register("work_remaining_time", Kind.F);

        // ---- ai ---------------------------------------------------------
        // Identity, never a type switch: `ai_crew` is put on at spawn by the one
        // `ECS.create` call (`World.spawn_unit(crew:)`) and is what every AI
        // system queries; a pilot's hull does not own it, so it is out of every
        // pass by construction.  The platform tags say how the crew aims, the
        // mission tags say what it is doing (`Systems/AI/Support/Tags.cs`).
        ecs.register("ai_crew", Kind.U8);
        ecs.register("mech_ai", Kind.U8);                // a mech crew: sight on the roof, two arms
        ecs.register("foot_ai", Kind.U8);                // a man: he turns his whole body onto it
        ecs.register("crew_engage", Kind.U8);            // this crew fights ground targets
        ecs.register("front_mission", Kind.U8);          // ...and its mission is the lane
        ecs.register("target", Kind.I, 1, -1);
        ecs.register("ai_state", Kind.U8);               // Systems/AI/Support/Tags.cs::AiState
        ecs.register("ai_timer", Kind.F);
        ecs.register("path_i", Kind.I, 1, 0);            // the driver's cursor along `nav_route`
        ecs.register("lane", Kind.U8);
        // the missile alarm: a round is coming for this hull, so the gun is the
        // intercept's this tick (`Systems/AI/Intercept.cs` and `Engage*`)
        ecs.register("ai_cover", Kind.U8);
        ecs.register("ai_threat", Kind.I, 1, -1);        // the round being fired at
        // the objective a mission is working towards (a town index, 255 = the
        // enemy command base)
        ecs.register("ai_goal", Kind.U8, 1, 255);
        // ---- intent: what the crew wants, never how it is achieved ----------
        // The crews write these four and nothing else that moves; the drivers
        // (`Systems/Movement/`) turn them into `vel_cmd`, wheel speed and
        // position.  `nav_route` is an index into `world.routes` (`Core/Nav.cs`),
        // -1 = steer at the point `nav_x` / `nav_z` instead.
        ecs.register("nav_route", Kind.I, 1, -1);
        ecs.register("nav_x", Kind.F);
        ecs.register("nav_z", Kind.F);
        ecs.register("nav_speed", Kind.F);
        // ---- the driver's answer -------------------------------------------
        // What a mission needs and a driver owns: the way point of the route it
        // really reached this tick (the cursor advanced through a point the hull was
        // inside the acceptance radius of, `Systems/Movement/Support/Drive.cs`).
        // `arr_skip` marks the other way the cursor moves - a detour, a shoved hull,
        // a corner taken wide - which is *not* an arrival and never advances a
        // mission.  The record is one tick's worth: `AiNavigate` reads it and clears
        // it (`Systems/AI/Nav/AiNavigate.cs`).
        ecs.register("arr_route", Kind.I, 1, -1);        // the route the way point belongs to
        ecs.register("arr_leg", Kind.I, 1, -1);          // ...and which point of it (-1 = no record)
        ecs.register("arr_x", Kind.F);                   // where it stands
        ecs.register("arr_z", Kind.F);
        ecs.register("arr_skip", Kind.U8);               // 1 = dropped behind the hull, not reached
        // What the crew *believes* about the hull it is working: [x, y, z, vx, vy,
        // vz, age, etype].  While the sight is clear it is the truth, refreshed
        // every tick; once the sight is cut (smoke, a crest, a house) the point
        // walks at the velocity it was last seen with, exactly like a missile's
        // seeker memory (`Core/Seeker.cs`), so a crew shoots at what it knows.
        // `age` is the seconds since it was actually seen and `etype == 0` means
        // "nothing", so one component carries the whole memory.
        ecs.register("ai_tgt", Kind.F, 8, 0.0);
        // How that belief was last refreshed (`Visibility`): 0 nothing, 1 the crew's
        // own line of sight, 2 the faction datalink.  A hull known only from the
        // datalink is a point on a map, so `Engage.ground_aim` sends the one arm that
        // is a shot at a point and holds the ones that need a sight line.
        ecs.register("ai_src", Kind.U8);
        // the pull the crew has measured on its target, and the state that
        // measurement needs: [ax, az, prev vx, prev vz, age, target id].  The same
        // quantity the client gets off two velocity samples (`net.js`), measured
        // here from the velocity the ECS already holds.
        ecs.register("ai_tacc", Kind.F, 6, 0.0);

        // ---- the crew's task -------------------------------------------------
        // What an AI mech is *doing*, in its own components (`Systems/AI/Tasks/`):
        // one task running, a fixed FIFO of `Defs.AI_TASK_QUEUE` records behind it,
        // and nothing keyed by entity id in any table anywhere.  The current task and
        // a queue entry are the same record shape, so popping is a copy.
        //
        // The task layer owns these columns and nothing else: it never writes `vel`,
        // `vel_cmd` or `trigger`, and the behaviours never write a task.  A mission
        // is a state machine over `ai_task_kind` / `ai_task_phase`, which is a
        // different thing from `ai_state` (the tactical posture a driver produces).
        ecs.register("ai_task_id", Kind.I, 1, 0);        // generation, so a late plan knows it is stale
        ecs.register("ai_task_kind", Kind.U8);           // Systems/AI/Tasks/Tags.cs::TaskKind
        ecs.register("ai_task_phase", Kind.U8);          // ...::TaskPhase
        ecs.register("ai_task_flags", Kind.U8);          // ...::TaskFlag
        ecs.register("ai_task_town", Kind.U8, 1, 255);   // a town index, 255 = none
        ecs.register("ai_task_x", Kind.F);               // the point this task is working
        ecs.register("ai_task_z", Kind.F);
        ecs.register("ai_task_progress", Kind.I, 1, 0);  // semantic progress, read per kind
        ecs.register("ai_task_limit", Kind.F);           // snapshot count, hold time, service time
        // the task the policy wants to run after this one: written when the current
        // task is queued, so a supply queued later cannot cut it out of the line
        ecs.register("ai_next_kind", Kind.U8);
        ecs.register("ai_next_town", Kind.U8, 1, 255);
        ecs.register("ai_next_x", Kind.F);
        ecs.register("ai_next_z", Kind.F);
        ecs.register("ai_next_progress", Kind.I, 1, 0);
        ecs.register("ai_next_limit", Kind.F);
        // the fixed FIFO behind the current task
        ecs.register("ai_q_count", Kind.U8);
        ecs.register("ai_q_kind", Kind.U8, Defs.AI_TASK_QUEUE, 0.0);
        ecs.register("ai_q_town", Kind.U8, Defs.AI_TASK_QUEUE, 0.0);
        ecs.register("ai_q_x", Kind.F, Defs.AI_TASK_QUEUE, 0.0);
        ecs.register("ai_q_z", Kind.F, Defs.AI_TASK_QUEUE, 0.0);
        ecs.register("ai_q_progress", Kind.I, Defs.AI_TASK_QUEUE, 0.0);
        ecs.register("ai_q_limit", Kind.F, Defs.AI_TASK_QUEUE, 0.0);
        ecs.register("ai_q_flags", Kind.U8, Defs.AI_TASK_QUEUE, 0.0);
        // a supply that has been triggered and is waiting for the task in hand to
        // finish (`Systems/AI/Supply/AiSupplyPolicy.cs`), and the mission the policy
        // is working on: the lane cursor a front hull has reached, the town a raider
        // is working (`ai_goal`)
        ecs.register("ai_supply_requested", Kind.U8);
        ecs.register("ai_lane_cursor", Kind.I, 1, 0);
        // the route this mission handed the driver (`world.routes`), and its
        // generation: a detour or a plan that comes back late names an older one and
        // is dropped at the door
        ecs.register("ai_route_id", Kind.I, 1, -1);
        ecs.register("ai_route_seq", Kind.I, 1, 0);
        ecs.register("ai_pub_seq", Kind.I, 1, 0);         // the generation the driver was last handed
        ecs.register("ai_plan_retry", Kind.F);           // s before a failed plan is tried again
        // the far-range manoeuvre (`Systems/AI/Behaviors/AiManeuver.cs`): its own
        // phase of the weave, the seconds and metres of the current progress window,
        // and whether it is switched on at all
        ecs.register("ai_man_phase", Kind.F);
        ecs.register("ai_man_win", Kind.F);
        ecs.register("ai_man_best", Kind.F);
        ecs.register("ai_man_on", Kind.U8);

        // ---- what a crew is looking at -----------------------------------
        // ---- the sight head ----------------------------------------------
        // Two lines, not one: the gun is laid by the fire control (`sight_yaw`,
        // `turret_yaw`, `yaw` - `Systems/AI/Support/Engage.cs`), while the aperture
        // that *finds* things is its own head on its own axis (`Systems/Sight/`).
        // The split is what lets a machine sweep its sight around a lane at 150 deg/s
        // without dragging the hull or the turret with it, and it is why a searching
        // crew holds its gun still.  A pilot has none of this: his eyes are his mouse.
        //
        // A head is the same component set on a machine's roof and in a guided
        // round's nose (`Components.OPTIC_COMPS`): where the window is, which way it
        // points, which way it wants to, how fast it may turn, and what it can make
        // out through it.  Direction is one `F2` per pointing - yaw and pitch are
        // two coordinates of one aim, so they are written together and a reader never
        // sees half a turn.
        ecs.register("gaze", Kind.F, 2, 0.0);            // [yaw, pitch] where it points
        ecs.register("gaze_cmd", Kind.F, 2, 0.0);        // ...and where it was told to
        ecs.register("gaze_eye", Kind.F, 3, 0.0);        // the optical window, in the world
        ecs.register("gaze_rate", Kind.F, 2, 0.0);       // rad/s per axis, fixed at birth
        ecs.register("gaze_fov", Kind.F);                // rad, half angle of the view cone
        ecs.register("gaze_reach", Kind.F);              // m, farthest it picks a hull out at
        ecs.register("gaze_resolve", Kind.F);            // view fraction a hull must fill, 0 = unused
        ecs.register("gaze_state", Kind.U8);             // Systems/Sight/Tags.cs::GazeState
        // a guided round's own answer: this tick it has a stare point to fly at
        ecs.register("stare_ok", Kind.U8);
        // The alarm wheels (`Systems/AI/Support/Wheel.cs`): one number pair per
        // 20-degree slot.  `eye` is the sweep's own freshness and every crew owns it;
        // the three tables that record what is *worth* looking at are instruments on a
        // machine (`Components.ALARM_COMPS`) - a man carries no warning receiver.
        ecs.register("eye", Kind.F, Systems.AI.Wheel.SLOTS, 0.0);        // s since looked at
        ecs.register("alarm", Kind.F, Systems.AI.Wheel.SLOTS * 2, 0.0);  // [left s, weight]
        ecs.register("laser", Kind.F, Systems.AI.Wheel.SLOTS * 2, 0.0);  // [charge s, left s]
        ecs.register("tgt", Kind.F, Systems.AI.Wheel.SLOTS * 2, 0.0);    // [left s, weight]

        // ---- raid (battle mode) -----------------------------------------
        // A raider is a *mission*, not a type: the hulls are ordinary mechs that
        // carry the `raider` tag, which is what takes them out of the lane AI's
        // hands (`Modes/Battle/Raids.cs`) and what `raids.run` queries.
        ecs.register("raider", Kind.U8);
        ecs.register("raid_party", Kind.U8);             // which launch a hull belongs to
        ecs.register("raid_stuck", Kind.F);              // seconds spent pushing at something
        ecs.register("raid_t", Kind.F);                  // seconds left of the HOLD phase

        // ---- misc -------------------------------------------------------
        // a hull a pilot dropped from the console (`debug_spawn`) on a mode whose
        // own units stay passive - a mission marker, not a type.
        ecs.register("range_drone", Kind.U8);
        ecs.register("flags", Kind.U8);
        ecs.register("home_x", Kind.F);                  // wandering civilians
        ecs.register("home_z", Kind.F);

        // ---- debris -----------------------------------------------------
        ecs.register("wreck_t", Kind.F);                 // seconds left before it fades
        ecs.register("wreck_kind", Kind.U8);             // 0 infantry 1 apc 2 mech

        // ---- blast ------------------------------------------------------
        ecs.register("blast", Kind.U8);                  // a burst in the air
        ecs.register("blast_power", Kind.F, 2, 0.0);     // [ed, er]
        ecs.register("blast_t", Kind.F);                 // seconds left (<= dt: one tick)
        ecs.register("blast_friendly", Kind.U8);         // 0 = enemies only, 1 = no sides
        ecs.register("blast_skip", Kind.I, 1, -1);       // already hit directly
        ecs.register("blast_pid", Kind.I, 1, -1);        // credit, resolved at creation
        ecs.register("blast_name", Kind.U16);            // the shooter's name id, 0 = none
        ecs.register("blast_etype", Kind.U8);            // ...and its type, if nameless
        ecs.register("blast_wid", Kind.U8);              // the weapon that left it
        // ...and how far that weapon's round came: the burst is judged a stage
        // after the round itself was destroyed, so the distance is frozen here
        // with the rest of the credit (`Combat.HitAttributions.from_blast`)
        ecs.register("blast_dist", Kind.F, 1, -1.0);

        // ---- smoke ------------------------------------------------------
        // A pull throws a lattice of `canister` entities; each one trades its
        // tag for `smoke` + `smoke_r` + `smoke_t`, an oblate ellipsoid that eats
        // missile lock-on.  Neither has `unit` or `faction`, so nothing can
        // target them and rounds fly straight through.
        ecs.register("canister", Kind.U8);               // in flight, not yet a cloud
        ecs.register("smoke", Kind.U8);                  // deployed puff
        ecs.register("smoke_r", Kind.F, 3, 0.0);         // ellipsoid semiaxes, metres
        ecs.register("smoke_t", Kind.F);                 // seconds to pop / of life left
        ecs.register("smoke_s", Kind.F, 1, 1.0);         // this canister's size factor

        // ---- projectile -------------------------------------------------
        ecs.register("proj_kind", Kind.U8);              // 0 bullet 1 rocket 2 saclos 3 top
        ecs.register("proj_wid", Kind.U8);
        ecs.register("proj_life", Kind.F);
        ecs.register("proj_src", Kind.I, 1, -1);
        // who is *owed* the round, frozen at the muzzle - the hull behind
        // `proj_src` can be a wreck by the time the round lands.
        ecs.register("proj_pid", Kind.I, 1, -1);         // the pilot who fired it
        ecs.register("proj_name", Kind.U16);             // ...the crew it belongs to
        ecs.register("proj_etype", Kind.U8);             // ...or its type, if nameless
        // Where it left the muzzle, frozen at the shot like the credit above: the
        // kill line's "at 812 m" is this point measured to the one it went off at
        // (`Combat.HitAttributions.from_round`).  A round outlives its launch
        // point's hull too, and a hull's `pos` moves.
        ecs.register("proj_origin", Kind.F, 3, 0.0);
        ecs.register("proj_age", Kind.F);
        ecs.register("proj_seed", Kind.F);               // per round, drives the thrust jitter
        // where the round started this tick: the prox fuse solves the leg it
        // just flew, because at 36 m per tick a distance check at the tick
        // boundaries would step clean over a man
        ecs.register("proj_prev", Kind.F, 3, 0.0);
        // metres flown since the muzzle: a wire-guided round has a maximum
        // flight distance and cooks off where it runs out
        ecs.register("proj_trav", Kind.F);

        // ---- first_hit_record -------------------------------------------
        // Where this tick's leg of the round ends.  Every collision system
        // offers its own answer through `if (t < first_hit_t)` and one `Impact`
        // reads the record, so the order the collision systems run in decides
        // the cost of a compare and nothing else.  `FIRST_HIT_ARMED` is
        // re-armed by the round's own flight system, which is the same moment
        // it writes `proj_prev`: `(proj_prev, pos)` is the leg and this is
        // where along it the round stops.
        ecs.register("first_hit_t", Kind.F, 1, Defs.FIRST_HIT_ARMED);
        // where it stops, written as a point by whoever got there first - the
        // fuse bursts a fraction of a metre into a leg and an expiring round
        // bursts where it stands, neither of which is the end of the leg
        ecs.register("first_hit_pos", Kind.F, 3, 0.0);
        ecs.register("first_hit_kind", Kind.U8);          // Defs.HIT_*: what it ran into
        ecs.register("first_hit_unit", Kind.I, 1, -1);    // the hull hit, once structures get ids
        ecs.register("first_hit_mod", Kind.U8);           // which module a hull hit charges
        // the gap the fuse measured, because a missile fused at 2.4 m takes its
        // splash at 2.4 m and not at the burst's own radius
        ecs.register("first_hit_gap", Kind.F);

        // ---- seeker -----------------------------------------------------
        // What the IR seeker is looking at, kept on the round rather than
        // derived from a live target id, because the target does not have to
        // survive the flight: `tgt_mem` is the point it stares at (the deck of
        // the hull it will dive on) and `tgt_vel` the velocity that hull had when
        // it was last seen (`Seeker.cs`).
        ecs.register("tgt_mem", Kind.F, 3, 0.0);
        ecs.register("tgt_vel", Kind.F, 3, 0.0);

        // ---- loitering munition -----------------------------------------
        // Where a loitering round circles, in two rows because the two answers have two
        // writers.  `orbit` is what the round was *told*: the ground its launcher aimed
        // at, or the spot a target of its own vanished from (`Systems/Seeker.cs`).
        // `orbit_act` is where it really circles, which is `orbit` after the side's other
        // rounds have pushed it aside (`Systems/Spacing.cs`) - so the guidance law reads
        // one column and the decision "who loiters where" stays out of it.  The
        // horizontal pair is the whole of both - x and z - because the height a round
        // flies at is the terrain's, not a stored one.
        ecs.register("orbit", Kind.F, 3, 0.0);
        ecs.register("orbit_act", Kind.F, 3, 0.0);
        // ---- the body frame (`Core/Aero.cs`, `Systems/Flights/Body.cs`) --------
        // The loitering munition is the one round on the field whose airframe is a
        // rigid body: it has an attitude, a rate of its own about three axes, and
        // three surfaces an autopilot deflects.  Nothing here carries an angle of
        // attack or a side-slip: those are read off `attitude` and `vel` every step
        // (`AirData.measure`), because they *are* the difference between where the
        // nose points and where the air comes from, and a stored copy could disagree
        // with the two states it is made of.  The network carries none of it either:
        // what a client needs to draw a round is where it is, where it is going and
        // how far it has rolled.
        //
        // `attitude` is a unit quaternion (`Quat`); `body_rate`, `control`, `torque`
        // and `acceleration` are one 3-float row each, *indexed by body axis* - row 0
        // is about the nose (+X), row 1 about the wing's top (+Y), row 2 about the
        // right wing (+Z).  So `body_rate.y` yaws (-Y swings the nose right),
        // `body_rate.z` pitches (+Z lifts the nose), `control.y` is the rudder and
        // `control.z` the elevator.
        ecs.register("attitude", Kind.F, 4, 0.0);
        ecs.register("body_rate", Kind.F, 3, 0.0);      // rad/s, body axes
        ecs.register("control", Kind.F, 3, 0.0);        // aileron, rudder, elevator; -1..1
        ecs.register("torque", Kind.F, 3, 0.0);         // N·m, body axes, this step's sum
        ecs.register("acceleration", Kind.F, 3, 0.0);   // m/s², world axes, this step's sum
        // the guidance's ask, in the units every one of its laws already speaks: a
        // world-frame acceleration it wants the airframe to be making
        ecs.register("demand", Kind.F, 3, 0.0);         // m/s², world axes

        // ---- airframe ---------------------------------------------------
        // The state one tick of a winged round's flight is made of: an acceleration
        // accumulator the force stages add into, the guidance's demand on it, and the
        // derivations every force reads (`Systems/Flights/Airframe.cs`).  They sit on
        // the round for the same reason `tgt_mem` does - they are what this tick's
        // arithmetic produced, and the stages that produce them run in a fixed order
        // before the stages that read them.
        ecs.register("acc", Kind.F, 3, 0.0);              // m/s², the force sum
        ecs.register("a_dir", Kind.F, 3, 0.0);            // unit, the lift direction asked for
        ecs.register("a_want", Kind.F);                   // m/s², the lift magnitude asked for
        ecs.register("vhat", Kind.F, 3, 0.0);             // unit, the flight direction
        ecs.register("q", Kind.F);                        // Pa, dynamic pressure
        ecs.register("cl", Kind.F);                       // the lift coefficient actually made
        ecs.register("nose", Kind.F, 3, 0.0);             // unit, the thrust axis

        // ---- laser designator -------------------------------------------
        // A beam rider is not told where to fly: it flies the laser, and the
        // launcher's fire-control computer is what points the laser.  One component
        // per *channel* - the beam switches between targets fast enough that four
        // lines coexist, and the code in the laser tells the rounds apart - so a
        // channel is: what it is pointed at, where that hull was the last time the
        // sight could see it, and how it was moving.  `Systems/Beams.cs` owns the
        // tracking, `Systems/Locking.cs` the acquisition.
        ecs.register("beam_tgt", Kind.I, 4, -1);          // target id per channel, -1 = free
        ecs.register("beam_age", Kind.F, 4, 0.0);         // s since laid: the FIFO order
        ecs.register("beam_seen", Kind.F, 4, 0.0);        // s since the sight last saw it
        ecs.register("beam_mem", Kind.F, 12, 0.0);        // last aim point x,y,z per channel
        ecs.register("beam_vel", Kind.F, 12, 0.0);        // the velocity it had there
        // the pull measured on it: [ax, az] and the previous sample [vx, vz] the
        // difference is taken against (the same measurement `ai_tacc` makes)
        ecs.register("beam_acc", Kind.F, 8, 0.0);
        ecs.register("beam_pv", Kind.F, 8, 0.0);
        // whether the channel has a live beam this tick: the one thing the designator
        // tells the round beyond the track itself
        ecs.register("beam_ok", Kind.U8, 4, 0);
        // whether that channel's *hull* is the thing the beam is on this tick - in
        // the sight head's window and in sight, i.e. the laser reaching it.  The
        // target's own warning receiver reads it (`Netcode.meta_payload`), because
        // a beam is steered by the launcher's computer and can sit well off the
        // cross the pilot is looking down
        ecs.register("beam_lit", Kind.U8, 4, 0);
        // which channel a beam rider rides (`Systems/Flights/Saclos.cs`): the
        // laser is encoded per round, so four rounds in the air are four lines
        ecs.register("beam_ch", Kind.U8);
    }

    // ---------------------------------------------------------------------
    // the component sets
    // ---------------------------------------------------------------------

    public static readonly string[] UNIT_COMPS = {
        "pos", "vel", "vel_cmd", "wheel_speed", "backout_t", "blocked_t",
        "yaw", "pitch", "leg_yaw", "turret_yaw",
        "sight_yaw", "sight_pitch", "etype", "faction", "name_id",
        "owner", "hp", "hpmax", "armor", "last_hit", "last_pid",
        "last_name", "last_fac", "last_etype", "last_wid", "last_dist",
        "weapon", "ammo", "mag", "cool", "reload_t",
        "trigger", "trigger_prev", "work_remaining_time", "target", "ai_state", "ai_timer",
        "path_i", "lane", "flags",
        "ai_cover", "ai_threat", "ai_goal",
        "nav_route", "nav_x", "nav_z", "nav_speed",
        "arr_route", "arr_leg", "arr_x", "arr_z", "arr_skip",
    };

    /// <summary>The extra pair of pools a modular hull (the mech) carries, added
    /// by the factory when the type declares the `arms` tag.</summary>
    public static readonly string[] ARM_COMPS = { "arm_hp", "arm_hpmax" };

    /// <summary>What an *AI mech* carries on top of its crew: the mission in its own
    /// components (`Systems/AI/Tasks/`, `Systems/AI/Supply/`).  Only a mech: a
    /// carrier and a rifleman keep the lane behaviour they have always had, and a
    /// pilot's machine is not a mission at all.  The task systems query this set, so
    /// "which hulls have tasks" is a query and not a per-row test.</summary>
    public static readonly string[] AI_TASK_COMPS =
    {
        "ai_task_id", "ai_task_kind", "ai_task_phase", "ai_task_flags",
        "ai_task_town", "ai_task_x", "ai_task_z", "ai_task_progress", "ai_task_limit",
        "ai_next_kind", "ai_next_town", "ai_next_x", "ai_next_z",
        "ai_next_progress", "ai_next_limit",
        "ai_q_count", "ai_q_kind", "ai_q_town", "ai_q_x", "ai_q_z",
        "ai_q_progress", "ai_q_limit", "ai_q_flags",
        "ai_supply_requested", "ai_lane_cursor",
        "ai_route_id", "ai_route_seq", "ai_pub_seq", "ai_plan_retry",
        "ai_man_phase", "ai_man_win", "ai_man_best", "ai_man_on",
    };

    public static readonly string[] CIV_COMPS = Cat(UNIT_COMPS, "home_x", "home_z");

    /// <summary>The laser designator: the four channels a launcher that can fire a
    /// beam rider owns, added by the factory when the type declares the
    /// `designator` tag.  A hull without a launcher never carries one.</summary>
    public static readonly string[] BEAM_COMPS = {
        "beam_tgt", "beam_age", "beam_seen", "beam_mem",
        "beam_vel", "beam_acc", "beam_pv", "beam_ok", "beam_lit",
    };

    /// <summary>...and the one byte a beam rider needs to know which line of the
    /// laser it is riding (`Systems/Flights/Saclos.cs`).</summary>
    public static readonly string[] BEAM_ROUND_COMPS = { "beam_ch" };

    /// <summary>What a crew owns on top of its hull: the fire control's answer per
    /// arm, the target's measured pull, what it believes about that target, where that
    /// belief came from, and what its aperture is doing.  A pilot's machine has none of
    /// it - his zero is the dial he set, his lead is solved on his own screen, the
    /// target he sees is the one the wire drew him, and his eyes are his mouse.</summary>
    public static readonly string[] CREW_FCS_COMPS =
    {
        "aim_elev", "ai_tacc", "ai_tgt", "ai_src", "eye",
    };

    /// <summary>What any entity that can *look* owns: the sight head
    /// (`Systems/Sight/`).  A machine crew and a guided round carry the same set, so
    /// one set of systems answers "what is in this aperture" for both; what they look
    /// for and what they do about it is the platform's business.</summary>
    public static readonly string[] OPTIC_COMPS =
    {
        "gaze", "gaze_cmd", "gaze_eye", "gaze_rate", "gaze_fov", "gaze_reach",
        "gaze_resolve", "gaze_state",
    };

    /// <summary>The wheels a machine's crew has and a man does not: a near miss, a
    /// laser held on the hull and a hull that was really seen are all reported by an
    /// instrument on the roof (`Systems/AI/Support/Wheel.cs`).  `eye` is not here:
    /// a rifleman sweeps too, he just has nowhere to write what hit him.</summary>
    public static readonly string[] ALARM_COMPS = { "alarm", "laser", "tgt" };

    /// <summary>a wreck is scenery: it has a place and no velocity.</summary>
    public static readonly string[] DEBRIS_COMPS = {
        "pos", "yaw", "pitch", "leg_yaw", "turret_yaw", "etype", "faction",
        "owner", "hp", "hpmax", "flags", "wreck_t", "wreck_kind",
    };

    public static readonly string[] BLAST_COMPS = {
        "pos", "faction", "blast_power", "blast_t", "blast_friendly",
        "blast_skip", "blast_pid", "blast_name", "blast_etype", "blast_wid", "blast_dist",
        "blast",
    };

    /// <summary>Every round owns a place, a velocity and its `first_hit_record`.
    /// What it *flies* as is a tag from `Defs.KIND_TAGS` (bullet /
    /// unguided_missile / saclos / top_attack), the same rule a hull's type is a
    /// tag; `proj_kind` stays on board as the wire byte and the `Defs.WEAPONS`
    /// key, i.e. the round's `etype`.</summary>
    public static readonly string[] PROJ_COMPS = {
        "pos", "vel", "faction", "proj_kind", "proj_wid", "proj_life", "proj_src",
        "proj_pid", "proj_name", "proj_etype", "proj_origin",
        "proj_age", "proj_seed", "proj_prev", "proj_trav", "target",
        "first_hit_t", "first_hit_pos", "first_hit_kind",
        "first_hit_unit", "first_hit_mod", "first_hit_gap",
    };

    /// <summary>The half of a round that can be fought: a pool of health and its
    /// own armour.  A *different archetype* from a bullet - the same rule the
    /// smoke canister and the puff obey.</summary>
    public static readonly string[] MISSILE_COMPS = Cat(PROJ_COMPS,
        "interceptable", "hp", "hpmax", "armor", "last_hit");

    /// <summary>The seeker's memory, and only the kind that has a seeker:
    /// `tgt_mem` is the point it stares at and `tgt_vel` the velocity that hull
    /// had when it was last seen (`Core/Seeker.cs`).  A rocket and a beam rider
    /// carry no such state.</summary>
    public static readonly string[] SEEKER_COMPS =
        Cat(PROJ_COMPS, "tgt_mem", "tgt_vel", "stare_ok");

    /// <summary>The state a winged round's flight is made of, added by the factory
    /// when the weapon's kind is one of `Defs.AIRFRAME_KINDS`: an acceleration
    /// accumulator, the guidance's demand on it, and the derivations the forces
    /// read (`Systems/Flights/Airframe.cs`).  Handed out at the muzzle in one go,
    /// because a component set is fixed for the life of the entity and every stage
    /// of the flight block relies on its row staying put.</summary>
    public static readonly string[] AIRFRAME_EXTRA = {
        "acc", "a_dir", "a_want", "vhat", "q", "cl", "nose",
    };

    /// <summary>What a loitering round owns beyond its round: the point it was told to
    /// circle, the point it circles (`Systems/Flights/Drone.cs`, `Systems/Spacing.cs`),
    /// and the whole body frame - attitude, rate, the three deflections, and the two
    /// accumulators a step of its physics sums into (`Core/Aero.cs`,
    /// `Systems/Flights/Body.cs`).  The scan phase comes from `proj_age` and the height
    /// from the terrain, so neither is stored.
    ///
    /// This set *replaces* `AIRFRAME_EXTRA` rather than extending it, and that is what
    /// keeps the munition out of the seven flight stages: it owns no `a_dir`, no `a_want`
    /// and no `acc`, so `AoA`, `Lift`, `Drag`, `Thrust` and `Integrate` match no
    /// archetype of it and never run for it, without one branch on its kind.</summary>
    public static readonly string[] MUNITION_COMPS =
    {
        "orbit", "orbit_act", "attitude", "body_rate", "control", "torque",
        "acceleration", "demand",
    };

    public static readonly string[] CANISTER_COMPS = {
        "pos", "vel", "smoke_r", "smoke_t", "smoke_s", "canister",
    };

    public static readonly string[] PUFF_COMPS = {
        "pos", "smoke_r", "smoke_t", "smoke_s", "smoke",
    };

    /// <summary>A component list plus tags: the query a schema is built from
    /// (`Systems/Flights/Columns.cs` appends the round kind to the shared list).</summary>
    public static string[] Cat(string[] a, params string[] b)
    {
        var outv = new string[a.Length + b.Length];
        Array.Copy(a, outv, a.Length);
        Array.Copy(b, 0, outv, a.Length, b.Length);
        return outv;
    }
}
