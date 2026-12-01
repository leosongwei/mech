// What the side has just been told: current datalink contacts, written onto the
// sighting wheel so a crew has somewhere to look.
//
// This is the shared picture's only entry into the aperture.  `Datalink.run` has
// rebuilt the faction's observation union for this tick a few passes earlier, so a
// contact that is *not* visible directly but *is* on the link is a bearing worth
// checking - and it is written as a bearing, never as an id: the wheel holds
// directions, and `AI.Sense` is still the only writer of `ai_tgt`.
//
// Two conditions decide who gets the bearings, and both are about what the crew can
// do with one.  It must own a wheel, because a man has no instrument to write to
// (`Components.ALARM_COMPS`), and it must carry a round it can fire at a contact it
// cannot see (`Crew.fires_on_link`): a crew whose guns want a sight line has no use
// for a point behind a hill, and a head turned at one is a head not sweeping.
//
// A guided round has no wheel at all - no warning receiver, no laser alarm, no
// "which way is hot" - so this pass never touches one.  The traffic runs the other
// way: a round's own sighting enters the union at its end (`Systems/Seeker.cs`) and
// crews are the consumers.

namespace Mech.Server.Systems.AI;

public static class Link
{
    /// <summary>Seed the sighting wheel with the current datalink contacts this crew
    /// cannot see directly.  Runs before `Watch`, so the aperture's decision this tick
    /// reads this tick's contacts.</summary>
    public static void run(World world)
    {
        var e = world.ecs;
        var etype = e.uv("etype");
        int[] ids = Array.Empty<int>();
        float[] points = Array.Empty<float>();
        foreach (var g in e.groups(SenseColumns.OnSense))
        {
            var c = new SenseColumns(g);
            foreach (var r in c)
            {
                if (c.tgt is null || r.timer > 0f || !Crew.fires_on_link(r)) continue;
                var own = Defs.UNIT_DEFS[r.etype];
                var want = own.targets;
                float range = Math.Min(own.sight, Datalink.RANGE);
                var (ci, cj) = world.grid.cell_of(r.eye.x, r.eye.z);
                int n = world.grid.box_into(ci, cj, (int)(range * world.grid.inv) + 1,
                                            ref ids, ref points);
                for (int k = 0; k < n; k++)
                {
                    int target = ids[k];
                    if (!e.is_alive(target) || r.faction == Scan.faction_of(world, target)
                        || Datalink.remember(world, r.faction, target) is not { } row) continue;
                    int type = etype[target];
                    if (want != null && Array.IndexOf(want, type) < 0) continue;
                    // the bearing is to the point the side has: the hull itself while
                    // somebody is looking at it, the place it was last seen while it is only
                    // remembered
                    var tpos = Datalink.known(world, r.faction, target)
                        ? new Vec3(points[k * 3], points[k * 3 + 1], points[k * 3 + 2])
                        : row.pos;
                    float h = Head.height_of(world, target);
                    float dx = tpos.x - r.eye.x, dy = tpos.y + h * Head.CENTRE_FRAC - r.eye.y;
                    float dz = tpos.z - r.eye.z;
                    float ds = MathF.Sqrt(dx * dx + dy * dy + dz * dz);
                    if (!(ds <= range)) continue;
                    float worth = ThreatScore.of(type, ds, own.sight);
                    if (worth <= 0f) continue;
                    var at = new Vec3(tpos.x, tpos.y + h * Head.CAST_FRAC, tpos.z);
                    if (Visibility.source(world, r.eye, r.faction, target, at)
                        != VisibilitySource.Datalink) continue;
                    Wheel.mark(c.tgt, r.index, Wheel.slot_of(MathF.Atan2(dz, dx)),
                               Wheel.TGT_LIFE, Wheel.TGT_W * worth * Sense.DATALINK_THREAT);
                }
            }
        }
    }
}
