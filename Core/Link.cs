// A side's picture of the battlefield: one table per faction, `eid -> LinkRow`.
//
// The picture used to live on the entities - two bytes of "somebody on my side has
// looked at this" plus two ticks - which answered exactly one question ("is this
// contact current?") and had no room for anything else.  A row is the *report*: who
// the contact is, where it was, how it was moving, what kind of thing it is, and
// which loitering munitions have been sent after it.  That last one is why the table
// is global: an assignment is a decision about the side's whole stock of rounds, and
// a round cannot hold it in a component it does not own.
//
// Two tables, never one: RED's picture of BLUE and BLUE's picture of RED are built
// from different eyes and must not be readable through each other (`Datalink.run`).
// A row lives as long as something keeps reporting it (`Systems/Datalink.cs`).

namespace Mech.Server;

/// <summary>What a row is a row of.  A hull's kind is its own tags - `vehicle` or
/// not - and a round on the link is a round, whatever it was fired from.</summary>
public enum LinkKind : byte
{
    vehicle = 1,
    mech = 2,
    missile = 3,
}

/// <summary>One contact: the report, plus who has been told to go and kill it.
///
/// A row is the *last known* state, not a claim about now.  `stale` is how long ago
/// anything on the side last looked at it: the look that saw it writes zero, every tick
/// after that adds the step, and at `Datalink.MEMORY` the row is gone.  A contact that is
/// still being looked at therefore never ages, and one nobody has looked at for half a
/// minute is forgotten - which is the whole of the memory this table has.
/// </summary>
public sealed class LinkRow
{
    public int faction;
    public Vec3 pos;
    public Vec3 vel;
    public LinkKind kind;
    /// <summary>Seconds since the last look at it.  Written to zero by the eye that saw
    /// it (a vehicle's, or a guided round's), summed with the step every tick otherwise.</summary>
    public float stale;
    /// <summary>The loitering munitions assigned to this contact, at most
    /// `Targeting.PER_TARGET` of them (`Systems/Targeting.cs`).</summary>
    public readonly List<int> drones = new();
    /// <summary>Seconds this contact has been waiting for its next round.  It counts up
    /// while the contact has room for one and goes back to zero when one is sent, so a
    /// hull under a flight of munitions is answered one round per `Targeting.ALLOC`
    /// instead of by a volley in a single tick (`Systems/Targeting.cs`).</summary>
    public float alloc_timer;

    public bool is_hull => kind != LinkKind.missile;

    /// <summary>Write what the eye saw.  The row is as fresh as it can be.</summary>
    public void write(int faction, LinkKind kind, Vec3 pos, Vec3 vel)
    {
        this.faction = faction;
        this.kind = kind;
        this.pos = pos;
        this.vel = vel;
        stale = 0f;
    }
}

/// <summary>One side's picture: a row per contact, keyed by entity id.</summary>
public sealed class LinkTable
{
    public readonly Dictionary<int, LinkRow> rows = new();

    public bool has(int eid) => rows.ContainsKey(eid);

    public LinkRow? get(int eid) => rows.TryGetValue(eid, out var row) ? row : null;

    /// <summary>Write a report, creating the row if this is the first one.</summary>
    public LinkRow write(int eid, int faction, LinkKind kind, Vec3 pos, Vec3 vel)
    {
        if (!rows.TryGetValue(eid, out var row))
        {
            row = new LinkRow();
            rows[eid] = row;
        }
        row.write(faction, kind, pos, vel);
        return row;
    }

    public void forget(int eid)
    {
        if (rows.Remove(eid, out var row)) row.drones.Clear();
    }
}
