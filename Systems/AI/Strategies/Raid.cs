// The raiding parties: one mech per lane, sent round the back (`Systems/AI/`).
//
// The lanes are a grind.  Every hull in the battle walks down one of them, so the
// fighting happens where the lanes meet and the winner is whoever feeds the front
// faster.  The answer to that is to stop feeding it: `Waves.front_town` only counts
// towns still **connected to the command base**, so a town taken out of the enemy's
// rear silences the lane beyond it - which is exactly what a raider is for.  Every
// `RAID_INTERVAL` a side sends out `RAID_SIZE` mechs, **one per lane, the lanes drawn
// at random**: a raider crosses the open field *off* the lanes (the lanes are where
// the fighting is), takes a town behind the enemy front on its own lane, and when it
// is ours the raider picks the next weak spot on that lane and carries on.
//
// `RAID_SIZE` raiders, `RAID_SIZE` lanes - that is the whole idea.  A single party
// walking to the one weakest town across the map is a party that can be met: two
// hulls heading for two different lanes cannot be, and whichever lane they leave
// alone is the lane the enemy got lucky with.
//
// This file is the *map* half of the mission and the clock that launches it:
//
//   * **where** - `_pick_town` takes the enemy town *on this raider's lane* with the
//     lowest force gradient at it (the fewest guns that could shoot a hull standing in
//     the square), plus a mild term per kilometre of march so a raider does not cross
//     half the map to shave one defender off the score;
//   * **how** - `_astar` over a 128 m node grid whose cost is openness plus that same
//     gradient, so the route bends *round* the fighting instead of through it, and the
//     last few hundred metres into the streets are planned on the terrain's own facets
//     (`Systems/AI/Nav/`);
//   * **when** - one party per `RAID_INTERVAL` per side, staggered, up to `RAID_MAX`
//     hulls on the mission.
//
// What a raider *does* with all of that is a task in its own components: the policy
// queues `CAPTURE_TOWN` and the executor stands in the ring (`Systems/AI/Tasks/`).
// Nothing about a mission lives in a table here any more - no per-party routes, no
// per-hull retry clocks - so a party that dies leaves nothing behind, and a hull whose
// id is handed to a reinforcement inherits no plan.
//
// Nothing here is a new kind of unit: a raider is a `combat` hull, so it holds ground,
// can be locked, can be shot and its wreck goes up like anyone else's.  Both halves of
// its plan are pure functions of the map and of the enemy's positions.

using System.Runtime.CompilerServices;

namespace Mech.Server.Systems.AI;

/// <summary>Everything a round's raiding parties keep between ticks, keyed by the
/// world it belongs to (Python keeps the same four fields on the world).</summary>
public sealed class RaidState
{
    /// <summary>faction -> seconds until its next party leaves.</summary>
    public readonly Dictionary<int, float> raid_timer = new();
    /// <summary>launch counter: the party number is this modulo 256.</summary>
    public int raid_serial;
}

public static class Raid
{
    public const float RAID_INTERVAL = 120.0f;   // s between two parties, per faction
    public const float RAID_FIRST = 60.0f;       // s into the round the first one leaves
    public const float RAID_STAGGER = 10.0f;     // s between the two sides' clocks (one plan per tick)
    public const int RAID_SIZE = 2;              // raiders per party: one per lane, lanes drawn at random
    public const int RAID_MAX = 6;               // hulls on the mission before the base stops sending

    public const float RAID_HOLD = 90.0f;        // s a raider holds the town it took before moving on

    public const float THREAT_KM = 0.15f;        // score added per km of march (two empty towns, pick the near one)
    public const float NAV_CELL = 128.0f;        // m per navigation node (8 tiles, and 16 km / 128 m is exact)
    public const float WOOD_COST = 8.0f;         // extra cost of a node that is all trees
    public const float WALL_COST = 8.0f;         // extra cost of a node that is all buildings
    // Extra cost per unit of enemy force on a node - the whole "do not cross the
    // enemy" rule, and the one number here that was measured rather than reasoned.
    // A raider sent to a town behind the blue front (seed 11, six minutes in) walks
    // a straight line of 13.8 km through an average force of 6.0: it crosses the
    // army itself.  At 0.35 that becomes 15.5 km (1.13x, 310 s at 50 m/s) through
    // 1.9 - the route slides to where the line is thinnest.  Past ~0.5 the answer
    // flips over to "go round the whole army": 25.8 km (1.87x, 516 s) through 0.3,
    // which is nine minutes of marching to avoid a crossing that costs a raider
    // nothing it cannot shoot back at.  So this stays on the near side of that
    // cliff: bend round the thick of it, use the thin spot, arrive.
    public const float GRADIENT_COST = 0.35f;    // extra cost per unit of enemy force gradient on a node
    public const float GRADIENT_CAP = 12.0f;     // gradient above this is all the same: it is the front
    // A* heuristic weight.  A node costs 1 on empty ground and up to `GRADIENT_CAP`
    // in front of the enemy, so an unscaled octile estimate is so optimistic that
    // the search expands half the map before it commits: 32 ms for the longest
    // route measured.  Weighting it by 1.6 (standard weighted A*) brings that to
    // 20 ms and found the same routes in the calibration - bend 1.22x the straight
    // line round the enemy instead of 1.25x, through a third of the fire.
    public const float ASTAR_WEIGHT = 1.6f;
    public const float HANDOVER = 400.0f;        // m from the town middle where the navmesh takes over
    public const float TOWN_STOP = 150.0f;       // m from the town middle: inside the 170 m capture ring,
                                                 // but at its edge - a raider does not drive into the
                                                 // blocks of a town it is taking (300-650 m of houses)
    public const float PLAN_GAP = 0.35f;         // s between two hulls of a party getting their orders

    /// <summary>What one hull is worth in the force gradient (`_gradient`).  The
    /// gradient is "how much of the enemy army would see a raider standing here",
    /// so a mech that outguns and outranges a carrier counts triple a rifleman's
    /// nuisance value - and the command base, which has no guns of its own, counts
    /// for nothing (it is filtered out by its empty weapon anyway: the table only
    /// names the shooters).</summary>
    public static readonly Dictionary<int, float> FORCE_WEIGHT = new()
    {
        [Defs.ETYPE_MECH] = 3.0f,
        [Defs.ETYPE_APC] = 2.0f,
        [Defs.ETYPE_INF_ROCKET] = 1.0f,
        [Defs.ETYPE_INF_RIFLE] = 0.5f,
    };

    public const float STUCK_RATE = 0.25f;       // rolling slower than this share of the command is "pushing"
    public const float STUCK_FAST = 8.0f;        // m/s - above that a hull is going somewhere, whatever it was asked
    public const float STUCK_SKIP = 2.0f;        // s against something before the way point is abandoned

    public const int NO_TOWN = 255;              // `ai_goal`: there is nothing to take, so go for the base

    /// <summary>The components a raider carries on top of its type's bundle: the
    /// mission tag and the plan it is executing (`Ecs/Components.cs`).</summary>
    public static readonly string[] _COMPS =
        { "raider", "crew_engage", "raid_party", "raid_stuck", "raid_t" };

    private static readonly (int di, int dj)[] _NEIGH =
        { (1, 0), (-1, 0), (0, 1), (0, -1), (1, 1), (1, -1), (-1, 1), (-1, -1) };
    private static readonly float _ROOT2 = MathF.Sqrt(2f);
    private static readonly int[] _factions = { Defs.FACTION_RED, Defs.FACTION_BLUE };

    private static readonly ConditionalWeakTable<World, RaidState> _states = new();

    /// <summary>The raid state of this round (`world.raid_*` in Python).</summary>
    public static RaidState state_of(World world) => _states.GetValue(world, _ => new RaidState());

    /// <summary>Give the round its raid clock: one per faction, staggered by
    /// `RAID_STAGGER` so the two sides never plan in the same tick.
    ///
    /// The *plan* is not kept here any more.  It belongs to a hull - the raiders of
    /// one launch walk to two different lanes and are kilometres apart when the next
    /// launch gets its orders - so it lives in that hull's own task components
    /// (`Systems/AI/Tasks/AiTaskRaid.cs`, `ai_route_id` / `ai_plan_retry`).  What
    /// stays on the mode is the launch rhythm and the party number, which is
    /// scheduling and not a mission.</summary>
    public static void bind(World world)
    {
        var st = state_of(world);
        st.raid_timer.Clear();
        foreach (int f in _factions) st.raid_timer[f] = RAID_FIRST + f * RAID_STAGGER;
        st.raid_serial = 0;
    }

    public static void run(World world, float dt)
    {
        if (world.winner >= 0) return;
        _launch(world, dt);
    }

    // ------------------------------------------------------------------
    // the clock
    // ------------------------------------------------------------------
    /// <summary>The faction's raiders, alive (a query: a wreck carries no tags at
    /// all).</summary>
    public static int[] _raiders(World world, int faction)
    {
        var ids = world.raiders();
        if (ids.Length == 0) return ids;
        var fac = world.ecs.uv("faction");
        int n = 0;
        foreach (int eid in ids) if (fac[eid] == faction) n++;
        var outv = new int[n];
        n = 0;
        foreach (int eid in ids) if (fac[eid] == faction) outv[n++] = eid;
        return outv;
    }

    public static void _launch(World world, float dt)
    {
        var e = world.ecs;
        var st = state_of(world);
        foreach (int faction in _factions)
        {
            st.raid_timer[faction] -= dt;
            if (st.raid_timer[faction] > 0f) continue;
            st.raid_timer[faction] = RAID_INTERVAL;
            if (_raiders(world, faction).Length >= RAID_MAX)
                continue;                  // the ones already out are still working
            var lanes = world.rng.sample(_lane_ids(world), Math.Min(RAID_SIZE, world.lanes.Count));
            int party = st.raid_serial % 256;
            st.raid_serial += 1;
            var (bx, bz) = world.terrain.bases[faction];
            for (int n = 0; n < lanes.Count; n++)
            {
                int lane = lanes[n];
                var (x, z) = _spawn_near(world, bx, bz, 90f, 200f);
                // the party's second hull gets its plan a beat later: two A* runs and
                // two enemy pictures in one tick is 45 ms of a 33 ms frame, and a third
                // of a second between two hulls getting their orders is invisible
                // (`Systems/AI/Tasks/AiTaskRaid.cs` queues the task, `AiPlan` waits out
                // this timer before planning it)
                float retry = n > 0 ? PLAN_GAP * n : 0f;
                world.spawn_unit(Defs.ETYPE_MECH, faction, x, z, lane: lane,
                                 extra: _COMPS, init: eid =>
                {
                    e.uv("raider")[eid] = 1;
                    e.uv("raid_party")[eid] = (byte)party;
                    e.uv("ai_goal")[eid] = NO_TOWN;
                    e.iv("path_i")[eid] = 0;
                    e.fv("raid_stuck")[eid] = 0f;
                    e.fv("raid_t")[eid] = RAID_HOLD;
                    e.uv("ai_state")[eid] = AiState.ADVANCE;
                    if (n > 0) e.fv("ai_plan_retry")[eid] = retry;
                });
            }
        }
    }

    /// <summary>A free spot in the ring around (x, z); the same rule the waves use.</summary>
    public static (float x, float z) _spawn_near(World world, float x, float z, float r0, float r1)
    {
        for (int k = 0; k < 16; k++)
        {
            float ang = world.rng.random() * MathUtil.TAU;
            float r = world.rng.uniform(r0, r1);
            float sx = x + MathF.Cos(ang) * r, sz = z + MathF.Sin(ang) * r;
            if (world._clear_spot(sx, sz)) return (sx, sz);
        }
        return (x, z);
    }

    // ------------------------------------------------------------------
    // the mission
    // ------------------------------------------------------------------
    /// <summary>This raider's weak spot: the enemy town on its lane with the least of
    /// his army about it (`Systems/AI/Tasks/AiTaskRaid.cs` queues the task, and the
    /// choice is re-made whenever the town it was working stops being worth it).</summary>
    public static int choose_town(World world, int faction, int lane)
    {
        var (nav, force) = picture(world, faction);
        return _pick_town(world, faction, lane, nav, force);
    }

    /// <summary>Way points from where the hull stands to the town it is taking (or to
    /// the enemy command base, when there is no town left to cut).</summary>
    public static List<(float x, float z)> plan_to(World world, int faction, float sx, float sz,
                                                   int goal)
    {
        var (nav, _) = picture(world, faction);
        (float x, float z) end;
        if (goal == NO_TOWN || goal >= world.towns.Count)
            end = world.terrain.bases[1 - faction];
        else
            end = (world.towns[goal].x, world.towns[goal].z);
        var start = (x: sx, z: sz);
        return _route(world.terrain, nav, start, end,
                      goal == NO_TOWN ? null : _handover(start, end));
    }

    /// <summary>This tick's enemy picture: the force gradient and the node grid built
    /// over it.  It is built once per side per tick and shared, because every raider of
    /// a launch reads the same map and a second build would be 6 ms for nothing.</summary>
    private static (FieldNav nav, float[] force) picture(World world, int faction)
    {
        if (_pict is { } p && ReferenceEquals(p.world, world) && p.tick == world.tick
            && p.faction == faction)
            return (p.nav, p.force);
        var (nav, force) = _nav(world, faction);
        _pict = (world, world.tick, faction, nav, force);
        return (nav, force);
    }

    private static (World world, int tick, int faction, FieldNav nav, float[] force)? _pict;

    // ------------------------------------------------------------------
    // planning: the enemy picture, the choice of town, the route
    // ------------------------------------------------------------------
    /// <summary>The node grid both planners read: what a hull may cross and what it
    /// would rather not.
    ///
    /// `cost` is the static half of the route cost - one for open ground, more for
    /// woods or buildings - and `open` is what A* is allowed to stand on at all.
    /// `FieldNav` is the only implementation left: the 128 m strategic picture.
    /// Everything below it - the town approach, the way out of a court - is planned
    /// on facets, in `Systems/AI/Nav/`.
    /// </summary>
    public abstract class GridNav
    {
        public int cw, cd;
        public float cell_m, x0, z0;
        public bool[] open = Array.Empty<bool>();
        public float[] cost = Array.Empty<float>();

        public (int i, int j) cell(float x, float z)
        {
            int i = MathUtil.clamp((int)((x - x0) / cell_m), 0, cw - 1);
            int j = MathUtil.clamp((int)((z - z0) / cell_m), 0, cd - 1);
            return (i, j);
        }

        public (float x, float z) at(int i, int j) =>
            (x0 + (i + 0.5f) * cell_m, z0 + (j + 0.5f) * cell_m);
    }

    /// <summary>A 128 m node grid over the tile map: what a raider may cross and
    /// what it would rather not.
    ///
    /// `cost` is the static half of the route cost - one for open ground, more for
    /// woods or buildings - and `open` is what A* is allowed to stand on at all.
    /// It is rebuilt per plan, not per tick: the map does not change (the debug
    /// tree knob repaints tiles, and the next plan is the earliest anything could
    /// know).
    ///
    /// A node is ground a *chassis* has to cross, so `open` answers the same two
    /// questions the facet layer does, at 128 m instead of 16: is there a wall in it
    /// (`STEEP_SHARE` of it is not), and can the machine climb what is there.  A
    /// stand of trees costs and a face it cannot climb closes the node - the one
    /// difference is that a node is a *block*, and a block with a cliff across part
    /// of it is still crossable round the cliff.  So the test is a share, not a
    /// worst case: `steep` of a node's facets over the profile's limit and the node
    /// is a wall for that chassis.</summary>
    public sealed class FieldNav : GridNav
    {
        /// <summary>The share of a node's facets a chassis may find too steep before
        /// the node closes.  A quarter: a cliff band across a 128 m block leaves
        /// three quarters of it to weave through, and one steep facet in an
        /// otherwise gentle node costs nothing.  Read off the map: a node holds 128
        /// facets, and the blocks this closes are the ones with a real face in them,
        /// not the ones that happen to touch a crease (`--check nav` prints the
        /// census).</summary>
        public const float STEEP_SHARE = 0.25f;

        /// <summary>Tiles between the facets the share is measured on: every other
        /// one, so a node is judged on a 32 m lattice and the build stays near the
        /// 6 ms it was (it is 12 ms of the launch tick with it, 24 without).  A face
        /// steep enough to stop a chassis is a whole 16 m triangle wide, so the
        /// halved lattice reads the same picture of a node: measured, the mech's
        /// census and the node that closes are the same either way.</summary>
        private const int SAMPLE = 2;

        /// <summary>Nodes the last build shut, and why: walls, and the chassis' own
        /// climb limit.  `--check nav` reads them, together with `worst_steep` - the
        /// steepest share any node on the map reached, which is how close the ground
        /// came to being closed at all.</summary>
        public int closed_wall, closed_steep;
        public float worst_steep;

        public FieldNav(Terrain terrain, float[] force, NavProfile profile)
        {
            int k = (int)(NAV_CELL / Terrain.TILE);
            int nw = terrain.w / k, nd = terrain.d / k;
            cw = nw;
            cd = nd;
            cell_m = NAV_CELL;
            x0 = 0f;
            z0 = 0f;
            open = new bool[cd * cw];
            cost = new float[cd * cw];
            float inv = 1f / (k * k);
            float lim = Sq(profile.max_grad * Terrain.TILE);
            for (int j = 0; j < cd; j++)
            {
                for (int i = 0; i < cw; i++)
                {
                    int solid_n = 0, wood_n = 0, build_n = 0, steep_n = 0, facets = 0;
                    for (int jj = 0; jj < k; jj++)
                    {
                        int rowbase = (j * k + jj) * terrain.w + i * k;
                        bool sample_row = jj % SAMPLE == 0;
                        // the corner heights one row down, and the two facets each
                        // tile carries (`NavRegion` measures them the same way)
                        int tj = Math.Min(terrain.d - 2, j * k + jj);
                        for (int ii = 0; ii < k; ii++)
                        {
                            byte t = terrain.tiles[rowbase + ii];
                            if (t == Terrain.TILE_BUILDING || t == Terrain.TILE_ROCK ||
                                t == Terrain.TILE_SOLID || t == Terrain.TILE_BASE) solid_n++;
                            if (t == Terrain.TILE_TREE || t == Terrain.TILE_FOREST) wood_n++;
                            if (t == Terrain.TILE_BUILDING) build_n++;
                            if (!sample_row || ii % SAMPLE != 0) continue;
                            int ti = Math.Min(terrain.w - 2, i * k + ii);
                            int hk = tj * terrain.w + ti;
                            float a = terrain.h[hk], b = terrain.h[hk + 1];
                            float c = terrain.h[hk + terrain.w], d = terrain.h[hk + terrain.w + 1];
                            // a facet is over the limit when its two sides are, so
                            // the test is on the squares and the whole grid costs no
                            // square root at all (`lim` is `max_grad` in metres of
                            // rise across one tile)
                            if (Sq(b - a) + Sq(c - a) > lim) steep_n++;
                            if (Sq(c - d) + Sq(b - d) > lim) steep_n++;
                            facets += 2;
                        }
                    }
                    float solid = solid_n * inv, wood = wood_n * inv, build = build_n * inv;
                    int n = j * cw + i;
                    // drivable unless half of the node is wall, or a quarter of its
                    // ground is a face this chassis cannot climb
                    bool walled = solid >= 0.5f;
                    float share = (float)steep_n / facets;
                    if (share > worst_steep) worst_steep = share;
                    bool steep = share > STEEP_SHARE;
                    if (walled) closed_wall++;
                    else if (steep) closed_steep++;
                    bool is_open = !walled && !steep;
                    open[n] = is_open;
                    cost[n] = is_open
                        ? 1f + WOOD_COST * wood + WALL_COST * build
                          + GRADIENT_COST * MathF.Min(GRADIENT_CAP, force[n])
                        : float.PositiveInfinity;
                }
            }
        }

        private static float Sq(float v) => v * v;
    }

    public static (FieldNav nav, float[] force) _nav(World world, int faction)
    {
        var force = _gradient(world, faction);
        // a raiding party is mechs (`RAID_SIZE` of them, all `ETYPE_MECH`), so the
        // grid asks the mech's own climb limit what it may cross
        return (new FieldNav(world.terrain, force, NavProfile.of(Defs.ETYPE_MECH)), force);
    }

    /// <summary>The enemy force gradient: how much of his army would see a hull
    /// here.
    ///
    /// Not a count of hulls in a box - that weights a rifleman 700 m away the same
    /// as a mech on top of you.  Each hull is spread over the ground its own weapons
    /// can see (`UnitDef.sight`) with a triangular falloff, weighted by what it is
    /// worth (`FORCE_WEIGHT`), so a node reads "defenders that could shoot me here"
    /// and the value fades with distance the way a threat does.  The sum over the
    /// map *is* the shape of the enemy's position: a ridge of high ground along the
    /// front, thin in his rear - the two things a raider has to read off it.
    ///
    /// One binned count per hull type, four box filters: the whole field costs a few
    /// milliseconds, which is why the route cost and the choice of town can both be
    /// an array index.</summary>
    public static float[] _gradient(World world, int faction)
    {
        int k = (int)(NAV_CELL / Terrain.TILE);
        var terrain = world.terrain;
        int cw = terrain.w / k, cd = terrain.d / k;
        var force = new float[cd * cw];
        var e = world.ecs;
        var all = world.combat_units();
        if (all.Length == 0) return force;
        var etype = e.uv("etype");
        var pos = e.fv("pos");
        // the enemy's hulls only
        int m = 0;
        var ids = new int[all.Length];
        foreach (int eid in all)
            if (e.uv("faction")[eid] == 1 - faction) ids[m++] = eid;
        if (m == 0) return force;
        var seen = new bool[256];
        for (int q = 0; q < m; q++) seen[etype[ids[q]]] = true;
        for (int t = 0; t < 256; t++)
        {
            if (!seen[t]) continue;
            if (!Defs.UNIT_DEFS.TryGetValue(t, out var d)) continue;
            float reach = d.sight;
            if (reach <= 0f || d.weapons[0] == Defs.WID_NONE)
                continue;                      // no guns, no threat: the command base
            var count = new float[cd * cw];
            for (int q = 0; q < m; q++)
            {
                int eid = ids[q];
                if (etype[eid] != t) continue;
                var p = pos.get3(eid);
                int i = MathUtil.clamp((int)(p.x * (1f / NAV_CELL)), 0, cw - 1);
                int j = MathUtil.clamp((int)(p.z * (1f / NAV_CELL)), 0, cd - 1);
                count[j * cw + i] += 1f;
            }
            var spread = _spread(count, reach, cd, cw);
            float w = FORCE_WEIGHT.TryGetValue(t, out float fw) ? fw : 1f;
            for (int q = 0; q < force.Length; q++) force[q] += w * spread[q];
        }
        return force;
    }

    /// <summary>A binned count spread over the ground of `reach` metres around it.
    ///
    /// A triangle, made by convolving a box with itself, because that is what an
    /// integral image can do in one pass: a hull sitting on a node reads 1.0 there
    /// and 0 at `reach`, so the gradient has a slope instead of a cliff at the edge
    /// of a window.</summary>
    public static float[] _spread(float[] count, float reach, int cd, int cw)
    {
        int h = Math.Max(1, (int)MathF.Round(reach / (2f * NAV_CELL)));
        int w = 2 * h + 1;
        var a = _box(count, cd, cw, h);
        var b = _box(a, cd, cw, h);
        float inv = 1f / (w * w);
        for (int q = 0; q < b.Length; q++) b[q] *= inv;
        return b;
    }

    /// <summary>Sum of `a` over a (2r+1) square window, through one integral image.
    /// (`cd` / `cw` are what numpy read off `a.shape`.)</summary>
    public static float[] _box(float[] a, int cd, int cw, int r)
    {
        int pw = cw + 1;
        var p = new float[(cd + 1) * pw];
        for (int j = 0; j < cd; j++)
        {
            float run = 0f;
            for (int i = 0; i < cw; i++)
            {
                run += a[j * cw + i];
                p[(j + 1) * pw + (i + 1)] = p[j * pw + (i + 1)] + run;
            }
        }
        var outv = new float[cd * cw];
        for (int j = 0; j < cd; j++)
        {
            int j0 = MathUtil.clamp(j - r, 0, cd);
            int j1 = MathUtil.clamp(j + r + 1, 0, cd);
            for (int i = 0; i < cw; i++)
            {
                int i0 = MathUtil.clamp(i - r, 0, cw);
                int i1 = MathUtil.clamp(i + r + 1, 0, cw);
                outv[j * cw + i] = p[j1 * pw + i1] - p[j0 * pw + i1]
                                 - p[j1 * pw + i0] + p[j0 * pw + i0];
            }
        }
        return outv;
    }

    /// <summary>The enemy town on this raider's lane with the least of his army
    /// about it.
    ///
    /// The rear is where he is thin - the front is where his hulls are - so the
    /// weakest town is the one behind his line, and taking it cuts the chain that
    /// feeds the front (`Waves.front_town`).  The score is the force gradient *at
    /// the town* (`_gradient`: defenders that could shoot a hull standing there),
    /// plus `THREAT_KM` per kilometre of march so two towns that are equally empty
    /// do not send a raider across the map for nothing.
    ///
    /// A lane with nothing left to cut on it hands the raider the weakest town of
    /// *any* lane instead - a hull sent out with no target is a hull wasted - and
    /// only when the enemy holds no towns at all does it go for the command
    /// base.</summary>
    public static int _pick_town(World world, int faction, int lane, GridNav nav, float[] force)
    {
        var (bx, bz) = world.terrain.bases[faction];
        int best = NO_TOWN, other = NO_TOWN;
        float best_score = float.PositiveInfinity;    // on the raider's own lane
        float other_score = float.PositiveInfinity;   // anywhere
        for (int k = 0; k < world.towns.Count; k++)
        {
            var town = world.towns[k];
            if (town.owner != 1 - faction) continue;
            var (i, j) = nav.cell(town.x, town.z);
            float score = force[j * nav.cw + i]
                        + THREAT_KM * _d(town.x, town.z, bx, bz) / 1000f;
            if (score < other_score)
            {
                other = k;
                other_score = score;
            }
            if (town.lane == lane && score < best_score)
            {
                best = k;
                best_score = score;
            }
        }
        return best != NO_TOWN ? best : other;
    }

    /// <summary>Way points from `start` to `end`, planned at two scales.
    ///
    /// The strategic grid carries the raider across the open field to `street`
    /// (`_handover`), and from there the facet navmesh takes it the last few hundred
    /// metres into the town - one plan, one list of way points, and the driver does
    /// not need to know which half it is on.</summary>
    public static List<(float x, float z)> _route(Terrain terrain, GridNav nav,
                                                  (float x, float z) start, (float x, float z) end,
                                                  (float x, float z)? street = null)
    {
        if (street is null) return _legs(terrain, nav, start, end);
        var pts = _legs(terrain, nav, start, street.Value);
        var legs = Paths.plan(terrain, NavProfile.of(Defs.ETYPE_MECH),
                              street.Value.x, street.Value.z, end.x, end.z);
        if (legs.Count == 0) return pts;
        var outv = new List<(float x, float z)>(pts.Count + legs.Count);
        for (int i = 0; i + 1 < pts.Count; i++) outv.Add(pts[i]);
        outv.AddRange(legs);
        return outv;
    }

    /// <summary>Way points for one leg: A* on `grid`, then shortened through open
    /// ground.</summary>
    public static List<(float x, float z)> _legs(Terrain terrain, GridNav grid,
                                                 (float x, float z) start, (float x, float z) end)
    {
        var a = _drivable(grid, grid.cell(start.x, start.z));
        var b = _drivable(grid, grid.cell(end.x, end.z));
        if (a is null || b is null) return new List<(float x, float z)>();
        var cells = _astar(grid, a.Value, b.Value);
        if (cells.Count == 0) return new List<(float x, float z)>();
        var pts = new List<(float x, float z)>(cells.Count);
        foreach (var (i, j) in cells) pts.Add(grid.at(i, j));
        pts[0] = start;
        pts[^1] = end;
        return _shortcut(terrain, NavProfile.of(Defs.ETYPE_MECH), pts);
    }

    /// <summary>Where the navmesh takes over from the strategic grid.
    ///
    /// `HANDOVER` metres out from the town middle, on the line the raider arrives
    /// along: far enough out that the strategic grid's last decision is made in open
    /// country, close enough that the street plan sees the town's edge and the ring
    /// it has to hold.</summary>
    public static (float x, float z) _handover((float x, float z) start, (float x, float z) end)
    {
        float d = _d(start.x, start.z, end.x, end.z);
        if (d <= HANDOVER + 1f) return start;
        float f = (d - HANDOVER) / d;
        return (start.x + (end.x - start.x) * f, start.z + (end.z - start.z) * f);
    }

    /// <summary>The nearest node A* may stand on: a base's own tiles are not
    /// drivable, and a raider starts and ends its plan in the middle of one.</summary>
    public static (int i, int j)? _drivable(GridNav nav, (int i, int j) cell, int reach = 6)
    {
        var (i0, j0) = cell;
        for (int r = 0; r <= reach; r++)
        {
            (int i, int j)? best = null;
            float best_d = 1e18f;
            for (int j = Math.Max(0, j0 - r); j < Math.Min(nav.cd, j0 + r + 1); j++)
            {
                for (int i = Math.Max(0, i0 - r); i < Math.Min(nav.cw, i0 + r + 1); i++)
                {
                    if (r != 0 && Math.Max(Math.Abs(i - i0), Math.Abs(j - j0)) != r)
                        continue;              // only the ring of this radius
                    if (!nav.open[j * nav.cw + i]) continue;
                    float d = (i - i0) * (i - i0) + (j - j0) * (j - j0);
                    if (d < best_d)
                    {
                        best = (i, j);
                        best_d = d;
                    }
                }
            }
            if (best is not null) return best;
        }
        return null;
    }

    /// <summary>The cheapest node route between two cells, 8-connected and weighted.
    ///
    /// A node diagonal only counts when both of its shared edges are drivable, so a
    /// route can never slip through the corner between two buildings.  The cost
    /// array is read straight out of the grid (Python turned it into a plain list
    /// first: this loop runs tens of thousands of steps and a numpy scalar costs
    /// more to read than the arithmetic around it - a C# float array is already
    /// that cheap).</summary>
    public static List<(int i, int j)> _astar(GridNav nav, (int i, int j) start, (int i, int j) goal)
    {
        int cw = nav.cw, cd = nav.cd;
        var cost = nav.cost;
        int n_nodes = cw * cd;
        int s = start.j * cw + start.i, g = goal.j * cw + goal.i;
        var outv = new List<(int i, int j)>();
        if (s == g)
        {
            outv.Add(start);
            return outv;
        }
        int gx = goal.i, gy = goal.j;
        float diag = _ROOT2 - 1f;
        var gs = new float[n_nodes];
        var prev = new int[n_nodes];
        var done = new bool[n_nodes];
        Array.Fill(gs, float.PositiveInfinity);
        Array.Fill(prev, -1);
        gs[s] = 0f;

        // octile estimate, weighted (`ASTAR_WEIGHT`): static, so the search loop
        // allocates nothing
        static float h(int i, int j, int gx, int gy, float diag)
        {
            int dx = i - gx, dy = j - gy;
            dx = dx >= 0 ? dx : -dx;
            dy = dy >= 0 ? dy : -dy;
            int lo = dx > dy ? dy : dx;
            int hi = dx > dy ? dx : dy;
            return ASTAR_WEIGHT * (hi + diag * lo);
        }

        var heap = new PriorityQueue<int, (float f, int n)>();
        heap.Enqueue(s, (h(start.i, start.j, gx, gy, diag), s));
        while (heap.Count > 0)
        {
            int n = heap.Dequeue();
            if (done[n]) continue;
            done[n] = true;
            if (n == g) break;
            int ni = n % cw, nj = n / cw;
            float base_g = gs[n];
            foreach (var (di, dj) in _NEIGH)
            {
                int i2 = ni + di, j2 = nj + dj;
                if (i2 < 0 || j2 < 0 || i2 >= cw || j2 >= cd) continue;
                int m = j2 * cw + i2;
                float c = cost[m];
                if (float.IsInfinity(c) || done[m]) continue;
                if (di != 0 && dj != 0 && (float.IsInfinity(cost[nj * cw + i2])
                                           || float.IsInfinity(cost[j2 * cw + ni])))
                    continue;                  // no corner cutting between two walls
                float ng = base_g + c * (di != 0 && dj != 0 ? _ROOT2 : 1f);
                if (ng < gs[m])
                {
                    gs[m] = ng;
                    prev[m] = n;
                    heap.Enqueue(m, (ng + h(i2, j2, gx, gy, diag), m));
                }
            }
        }
        if (!done[g]) return outv;
        int node = g;
        while (node >= 0)
        {
            outv.Add((node % cw, node / cw));
            node = prev[node];
        }
        outv.Reverse();
        return outv;
    }

    /// <summary>Straighten the node route into a line a hull can drive.
    ///
    /// A* answers a staircase of 128 m nodes; driven as given, a mech would walk the
    /// staircase.  So each way point is dropped when the one `look` ahead of it is
    /// still in a straight line of open ground - and "open" here excludes woods as
    /// well as walls, because crossing the fields is the whole point of the route
    /// (`_open_line`).  The look-ahead is short on purpose: the grid route is
    /// already diagonal wherever the ground is, and every extra point costs a line
    /// test of a kilometre through the tile map.</summary>
    public static List<(float x, float z)> _shortcut(Terrain terrain, in NavProfile p,
                                                     List<(float x, float z)> pts, int look = 4)
    {
        if (pts.Count <= 2) return new List<(float x, float z)>(pts);
        var outv = new List<(float x, float z)> { pts[0] };
        int k = 0;
        while (k < pts.Count - 1)
        {
            int n = Math.Min(pts.Count - 1, k + look);
            while (n > k + 1 && !_open_line(terrain, p, pts[k], pts[n])) n -= 1;
            outv.Add(pts[n]);
            k = n;
        }
        return outv;
    }

    /// <summary>A straight run of ground a raider may cross: no wall, no trunk, no
    /// wood, and no climb past the chassis' own limit - the same three rules the
    /// node grid answered, tested along the line the shortcut would take instead of
    /// over a block of ground.
    ///
    /// The climb test is `Integrate.too_steep`'s, uphill only and against the same
    /// `max_grad`: a shortcut that cuts a corner over a face the machine cannot walk
    /// up would undo everything the planner did to route round it.</summary>
    public static bool _open_line(Terrain terrain, in NavProfile p,
                                  (float x, float z) a, (float x, float z) b)
    {
        float dx = b.x - a.x, dz = b.z - a.z;
        float span = _d(a.x, a.z, b.x, b.z);
        int n = Math.Max(1, (int)(span / Terrain.TILE));
        float run = span / n;
        float ph = terrain.height_at(a.x, a.z);
        for (int k = 1; k < n; k++)
        {
            float x = a.x + dx * k / n, z = a.z + dz * k / n;
            if (terrain.blocked(x, z)) return false;
            if (terrain.trunk_blocked(x, z, p.radius)) return false;
            int t = terrain.tile_type(x, z);
            if (t == Terrain.TILE_TREE || t == Terrain.TILE_FOREST) return false;
            float h = terrain.height_at(x, z);
            if (h - ph > p.max_grad * run + 0.02f) return false;
            ph = h;
        }
        return true;
    }

    private static List<int> _lane_ids(World world)
    {
        var ids = new List<int>(world.lanes.Count);
        for (int i = 0; i < world.lanes.Count; i++) ids.Add(i);
        return ids;
    }

    private static float _d(float ax, float az, float bx, float bz)
    {
        float dx = ax - bx, dz = az - bz;
        return MathF.Sqrt(dx * dx + dz * dz);
    }
}
