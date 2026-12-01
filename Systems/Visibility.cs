namespace Mech.Server.Systems;

public enum VisibilitySource
{
    None,
    Direct,
    Datalink,
}

/// <summary>Knowledge visibility.  Physical propagation keeps calling `Sight.clear`
/// directly; this gate never makes a laser, seeker or warning receiver see through
/// cover.
///
/// `Datalink` answers "the side knows about it" in the table's own terms: a contact is
/// that while anything on the side is still looking at it *or* while the side still
/// remembers where it was (`Datalink.MEMORY`, 30 s).  A consumer that needs a position
/// takes the hull's own when the source is `Direct` and the table's last known point when
/// it is `Datalink` - the memory is a place, not an eye.
///
/// The eye is the caller's, because the caller is the one that knows which window it
/// is asking about: a crew passes its sight head's (`gaze_eye`), and a guided round
/// passes its own nose.  The two-argument form below asks the same question of a
/// hull's gun sight, which is what the shooter's own seeding asks
/// (`Systems/Weapons.cs`).</summary>
public static class Visibility
{
    public static VisibilitySource source(World world, Vec3 eye, int faction, int target,
                                          Vec3 point)
    {
        var e = world.ecs;
        if (!e.is_alive(target)) return VisibilitySource.None;
        if (Sight.clear(world, eye, point)) return VisibilitySource.Direct;
        return Datalink.remember(world, faction, target) is not null
            ? VisibilitySource.Datalink : VisibilitySource.None;
    }

    public static VisibilitySource source(World world, int observer, int target, Vec3 point)
    {
        var e = world.ecs;
        if (!e.is_alive(observer) || !e.is_alive(target)) return VisibilitySource.None;
        var (eye, _, _) = Weapons.aim_of(world, observer);
        return source(world, eye, e.uv("faction")[observer], target, point);
    }
}
