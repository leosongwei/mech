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
/// A row carries two stamps, because a row has two kinds of witness.  A vehicle that
/// looks at a hull says what it sees *now* (`eye`): the moment nothing on the side is
/// looking, the contact is gone, and that exactness is what every crew's aim is built on.
/// A guided round reports the hull it holds (`look`): that report is written a stage
/// after the AI block reads the picture, so it stays valid for `Datalink.LIFE` ticks
/// after the last one.  One row, both witnesses, and no consumer has to know which of
/// them saw it.</summary>
public sealed class LinkRow
{
    public int faction;
    public Vec3 pos;
    public Vec3 vel;
    public LinkKind kind;
    /// <summary>The tick a vehicle last looked at it: exact, valid for that tick only.</summary>
    public int eye = -1;
    /// <summary>The tick a guided round last reported it: valid for `Datalink.LIFE`
    /// ticks, because the report is one stage behind the picture.</summary>
    public int look = -1;
    /// <summary>The freshest of the two.</summary>
    public int seen => eye > look ? eye : look;
    /// <summary>The loitering munitions assigned to this contact, at most
    /// `Targeting.PER_TARGET` of them (`Systems/Targeting.cs`).</summary>
    public readonly List<int> drones = new();

    public bool is_hull => kind != LinkKind.missile;

    public void write(int faction, LinkKind kind, Vec3 pos, Vec3 vel, int tick, bool eye)
    {
        this.faction = faction;
        this.kind = kind;
        this.pos = pos;
        this.vel = vel;
        if (eye) this.eye = tick;
        else look = tick;
    }
}

/// <summary>One side's picture: a row per contact, keyed by entity id.</summary>
public sealed class LinkTable
{
    public readonly Dictionary<int, LinkRow> rows = new();

    public bool has(int eid) => rows.ContainsKey(eid);

    public LinkRow? get(int eid) => rows.TryGetValue(eid, out var row) ? row : null;

    /// <summary>Write a report, creating the row if this is the first one.  `eye` is
    /// which of the two witnesses the report is from.</summary>
    public LinkRow write(int eid, int faction, LinkKind kind, Vec3 pos, Vec3 vel, int tick,
                         bool eye)
    {
        if (!rows.TryGetValue(eid, out var row))
        {
            row = new LinkRow();
            rows[eid] = row;
        }
        row.write(faction, kind, pos, vel, tick, eye);
        return row;
    }

    public void forget(int eid)
    {
        if (rows.Remove(eid, out var row)) row.drones.Clear();
    }
}
