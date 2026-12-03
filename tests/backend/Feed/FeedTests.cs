// The kill line as text: the sentence the server writes to its terminal, and the
// one the HUD paints, are the same words about the same record.
//
// The failure this file is here to prevent is drift between the two readings of
// one freeze - the record carries plain names and the sentence has to put the
// `[bot]` back on each end a crew is driving, the range arrives in metres and the
// line prints kilometres - so every case below is a line a pilot can actually read
// on screen.

using Mech.Server;
using Mech.Server.Systems;

namespace Mech.Tests;

public static class FeedTests
{
    private static KillFeed.KillRecord kill(string killer, int ketype, bool kplayer, bool kbot,
                                            string victim, int vetype, bool vplayer, bool vbot,
                                            string weapon, float distance) =>
        new(victim: victim, victim_etype: vetype, victim_is_player: vplayer,
            victim_is_bot: vbot, killer: killer, killer_etype: ketype,
            killer_is_player: kplayer, killer_is_bot: kbot,
            weapon: weapon, distance: distance);

    /// <summary>A pilot's kill of an uncrewed hull, with the weapon's table name
    /// shouted and the range in metres: both come back the way the HUD writes them.</summary>
    [Test]
    public static void A_pilot_kill_reads_like_the_hud_line()
    {
        var rec = kill("leo", Defs.ETYPE_MECH, true, false, "COMMAND BASE", Defs.ETYPE_BASE,
                       false, false, "30mm AUTOCANNON", 810f);
        Assert.True(KillFeed.line(rec) ==
                    "leo killed COMMAND BASE with 30mm autocannon from 0.81 km away",
                    KillFeed.line(rec));
    }

    /// <summary>A hull with no pilot name is called by its type, and a crew driving it
    /// still marks it: a car is not a pilot, and the line says which it is.</summary>
    [Test]
    public static void A_crew_marks_the_hull_it_drives_even_with_no_name()
    {
        var rec = kill("APC", Defs.ETYPE_APC, false, true, "leo", Defs.ETYPE_MECH,
                       true, false, "APC ATGM", 300f);
        Assert.True(KillFeed.line(rec) ==
                    "APC[bot] killed leo with apc atgm from 0.30 km away",
                    KillFeed.line(rec));
    }

    /// <summary>A crew's pilot name gets the `[bot]` suffix the record leaves out, and
    /// a range past a kilometre prints one decimal.</summary>
    [Test]
    public static void A_crew_kill_names_the_bot_and_writes_whole_kilometres()
    {
        var rec = kill("Char Aznable", Defs.ETYPE_MECH, false, true, "jack", Defs.ETYPE_MECH,
                       true, false, "SACLOS", 2600f);
        Assert.True(KillFeed.line(rec) ==
                    "Char Aznable[bot] killed jack with saclos from 2.6 km away",
                    KillFeed.line(rec));
    }

    /// <summary>No weapon and no muzzle to measure from (a debug knob's raw damage):
    /// the sentence keeps the clauses it has and stops.</summary>
    [Test]
    public static void A_blow_with_no_weapon_and_no_range_keeps_two_clauses()
    {
        var rec = kill("jack", Defs.ETYPE_MECH, true, false, "APC", Defs.ETYPE_APC,
                       false, true, "", -1f);
        Assert.True(KillFeed.line(rec) == "jack killed APC[bot]", KillFeed.line(rec));
    }
}
