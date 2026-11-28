using System.Text.Json;
using System.Text.Json.Nodes;
using Homebase.Core;

namespace Homebase.Core.Tests;

/// <summary>A household: Steve and Anna (adults, both drive, work 9-17 weekdays), Mia (12) and Leo (6), Grandma (caregiver).</summary>
public sealed class Household : IDisposable
{
    public InMemoryDocPersistence Persistence { get; } = new();
    public FixedClock Clock { get; } = new(new DateTime(2026, 11, 16, 7, 0, 0)); // Monday
    public CalendarStore Store { get; }
    public ProposalService Proposals { get; }
    public AssistantTools Tools { get; }

    public static readonly DateTime Monday = new(2026, 11, 16);

    public Household(bool work = true)
    {
        Store = new CalendarStore(Persistence, Clock);
        Proposals = new ProposalService(Store);
        Tools = new AssistantTools(Store, Proposals);
        var weekdays = new List<DayOfWeek> { DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday, DayOfWeek.Friday };
        List<WorkBlock> Work() => work ? [new WorkBlock { Days = weekdays, Start = new(9, 0), End = new(17, 0) }] : [];
        Store.SaveMember(new Member { Name = "Steve", Role = Role.Adult, CanDrive = true, WorkHours = Work(), Aliases = ["Dad"] }, Actor.User);
        Store.SaveMember(new Member { Name = "Anna", Role = Role.Adult, CanDrive = true, WorkHours = Work(), Aliases = ["Mom"] }, Actor.User);
        Store.SaveMember(new Member { Name = "Mia", Role = Role.Child, Birthday = new DateOnly(2014, 11, 20) }, Actor.User);
        Store.SaveMember(new Member { Name = "Leo", Role = Role.Child }, Actor.User);
        Store.SaveMember(new Member { Name = "Grandma", Role = Role.Caregiver, CanDrive = true }, Actor.User);
        var home = Store.Home;
        home.TravelFromHome = 0;
        Store.SavePlace(new Place { Name = "Lincoln Elementary", TravelFromHome = 10 }, Actor.User);
        Store.SavePlace(new Place { Name = "North Field", TravelFromHome = 15 }, Actor.User);
        Store.SavePlace(new Place { Name = "Downtown", TravelFromHome = 15 }, Actor.User);
    }

    public CalendarEvent Add(string title, string[] members, DateTime start, DateTime end, Action<CalendarEvent>? configure = null)
    {
        var e = new CalendarEvent { Title = title, Members = members.ToList(), Start = start, End = end };
        configure?.Invoke(e);
        return Store.CreateEvent(e, Actor.User);
    }

    /// <summary>School for both kids, weekdays 08:30-15:00 at Lincoln, dropped off and collected by arrangement.</summary>
    public CalendarEvent School() => Add("School", ["mia", "leo"], Monday.AddHours(8.5), Monday.AddHours(15), e =>
    {
        e.Recurrence = "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR;UNTIL=20270625";
        e.Supervised = true;
        e.PlaceId = "lincoln-elementary";
        e.Transport = Transport.Arranged;
    });

    public Planner Day(DateTime day) => Planner.For(Store, day, day.AddDays(1));

    public JsonObject Call(string tool, string args = "{}")
    {
        var def = Tools.All.Single(t => t.Name == tool);
        return JsonNode.Parse(def.Handler(JsonNode.Parse(args)!.AsObject()))!.AsObject();
    }

    public void Dispose() { }
}

public class RecurrenceTests
{
    [Fact]
    public void Weekdays_until_end_of_term()
    {
        var rule = RecurrenceRule.Parse("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR;UNTIL=20261127");
        var starts = rule.Starts(new DateTime(2026, 11, 16, 8, 30, 0), new DateTime(2026, 12, 31)).ToList();
        Assert.Equal(10, starts.Count);
        Assert.Equal(new DateTime(2026, 11, 27, 8, 30, 0), starts[^1]);
    }

    [Fact]
    public void Second_tuesday_monthly_with_count()
    {
        var rule = RecurrenceRule.Parse("FREQ=MONTHLY;BYDAY=2TU;COUNT=3");
        var starts = rule.Starts(new DateTime(2026, 11, 10, 19, 0, 0), new DateTime(2027, 12, 31)).ToList();
        Assert.Equal([new DateTime(2026, 11, 10, 19, 0, 0), new DateTime(2026, 12, 8, 19, 0, 0), new DateTime(2027, 1, 12, 19, 0, 0)], starts);
    }

    [Fact]
    public void Last_friday_and_every_other_week()
    {
        var last = RecurrenceRule.Parse("FREQ=MONTHLY;BYDAY=-1FR").Starts(new DateTime(2026, 11, 27), new DateTime(2027, 1, 31)).ToList();
        Assert.Equal([new DateTime(2026, 11, 27), new DateTime(2026, 12, 25), new DateTime(2027, 1, 29)], last);
        var biweekly = RecurrenceRule.Parse("FREQ=WEEKLY;INTERVAL=2").Starts(new DateTime(2026, 11, 16), new DateTime(2026, 12, 31)).ToList();
        Assert.Equal(4, biweekly.Count);
        Assert.Equal(new DateTime(2026, 11, 30), biweekly[1]);
    }

    [Fact]
    public void Exdates_cancel_occurrences()
    {
        var e = new CalendarEvent { Id = "s", Title = "School", Start = new DateTime(2026, 11, 16, 8, 30, 0), End = new DateTime(2026, 11, 16, 15, 0, 0), Recurrence = "FREQ=DAILY;COUNT=5" };
        e.ExDates.Add(new DateTime(2026, 11, 18, 8, 30, 0));
        var occ = RecurrenceRule.Expand(e, new DateTime(2026, 11, 1), new DateTime(2026, 12, 1)).ToList();
        Assert.Equal(4, occ.Count);
        Assert.DoesNotContain(occ, o => o.Start.Day == 18);
        Assert.Equal("s@20261117T0830", occ[1].OccurrenceId);
    }
}

public class StoreTests
{
    [Fact]
    public void Events_need_members_and_a_valid_range()
    {
        using var h = new Household();
        Assert.Contains("missing member", Assert.Throws<StoreException>(() => h.Add("Nobody", [], Household.Monday, Household.Monday.AddHours(1))).Message);
        Assert.Contains("unknown member", Assert.Throws<StoreException>(() => h.Add("Ghost", ["bob"], Household.Monday, Household.Monday.AddHours(1))).Message);
        Assert.Contains("invalid range", Assert.Throws<StoreException>(() => h.Add("Backwards", ["mia"], Household.Monday.AddHours(2), Household.Monday)).Message);
    }

    [Fact]
    public void Care_events_and_drivers_are_checked()
    {
        using var h = new Household();
        Assert.Throws<StoreException>(() => h.Add("Care", ["grandma"], Household.Monday, Household.Monday.AddHours(1), e => e.Kind = EventKind.Care));
        Assert.Throws<StoreException>(() => h.Add("Soccer", ["mia"], Household.Monday, Household.Monday.AddHours(1), e => e.DriverOut = "leo"));
        h.Add("Care", ["grandma", "leo"], Household.Monday, Household.Monday.AddHours(1), e => e.Kind = EventKind.Care);
    }

    [Fact]
    public void Editing_one_occurrence_creates_an_exception_and_undo_restores()
    {
        using var h = new Household();
        var school = h.School();
        var wed = $"{school.Id}@20261118T0830";
        var single = h.Store.UpdateEvent(wed, "occurrence", new JsonObject { ["end"] = "2026-11-18T12:00:00" }, Actor.User);
        Assert.Equal(school.Id, single.ParentId);
        var occ = h.Store.Occurrences(Household.Monday, Household.Monday.AddDays(5));
        Assert.Equal(5, occ.Count);
        Assert.Contains(occ, o => o.Start.Day == 18 && o.End.Hour == 12);

        var create = h.Store.Changes().First(c => c.EntityId == single.Id);
        var parentChange = h.Store.Changes().First(c => c.EntityId == school.Id && c.Action == "update");
        h.Store.Undo(create.Seq, Actor.User);
        h.Store.Undo(parentChange.Seq, Actor.User);
        Assert.Contains(h.Store.Occurrences(Household.Monday, Household.Monday.AddDays(5)), o => o.Start.Day == 18 && o.End.Hour == 15);
    }

    [Fact]
    public void Store_survives_a_restart()
    {
        using var h = new Household();
        h.School();
        h.Store.AppendNote("Soccer is always at the north field", Actor.User);
        var again = new CalendarStore(h.Persistence, h.Clock);
        Assert.Equal(5, again.Members.Count);
        Assert.Single(again.Events);
        Assert.Contains("north field", again.Notes);
    }

    [Fact]
    public void Members_on_events_cannot_be_deleted()
    {
        using var h = new Household();
        h.School();
        Assert.Throws<StoreException>(() => h.Store.DeleteMember("leo", Actor.User));
    }
}

public class CoverageTests
{
    [Fact]
    public void Free_adult_covers_the_kids()
    {
        using var h = new Household(work: false);
        Assert.Empty(h.Day(Household.Monday).CareGaps());
    }

    [Fact]
    public void Both_parents_at_a_work_dinner_leaves_a_gap_including_travel()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22), e => e.PlaceId = "downtown");
        var gap = Assert.Single(h.Day(sat).CareGaps());
        Assert.Equal(sat.AddHours(18).AddMinutes(45), gap.Start);
        Assert.Equal(sat.AddHours(22).AddMinutes(15), gap.End);
        Assert.Equal(["leo", "mia"], gap.Children);
        Assert.Single(gap.OccurrenceIds);
    }

    [Fact]
    public void A_friend_is_in_events_but_never_covers_drives_or_clashes()
    {
        using var h = new Household(work: false);
        var friend = h.Store.SaveMember(new Member { Name = "Zoe", Role = Role.Friend, CanDrive = true, WorkHours = [new WorkBlock { Days = [DayOfWeek.Saturday], Start = new(9, 0), End = new(17, 0) }] }, Actor.User);
        Assert.False(friend.CanDrive);
        Assert.Empty(friend.WorkHours);

        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22), e => e.PlaceId = "downtown");
        h.Add("Sleepover", ["mia", "leo", "zoe"], sat.AddHours(19), sat.AddHours(22));
        h.Add("Zoe's party", ["zoe"], sat.AddHours(20), sat.AddHours(21));
        var day = h.Day(sat);
        Assert.Equal(["leo", "mia"], Assert.Single(day.CareGaps()).Children);
        Assert.DoesNotContain(day.Overlaps(), p => p.Members.Contains("zoe"));
    }

    [Fact]
    public void School_covers_school_hours_and_work_leaves_the_afternoon()
    {
        using var h = new Household();
        h.School();
        var gaps = h.Day(Household.Monday).CareGaps();
        var gap = Assert.Single(gaps);
        // Covered on the way home (10 min), then nobody is home until work ends.
        Assert.Equal(Household.Monday.AddHours(15).AddMinutes(10), gap.Start);
        Assert.Equal(Household.Monday.AddHours(17), gap.End);
    }

    [Fact]
    public void No_school_day_shows_a_full_day_gap()
    {
        using var h = new Household();
        var school = h.School();
        h.Add("After-school club", ["mia", "leo"], Household.Monday.AddHours(15), Household.Monday.AddHours(17), e =>
        {
            e.Recurrence = "FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR";
            e.Supervised = true;
            e.PlaceId = "lincoln-elementary";
            e.Transport = Transport.Arranged;
        });
        var tue = Household.Monday.AddDays(1);
        Assert.Empty(h.Day(tue).CareGaps());
        h.Store.DeleteEvent($"{school.Id}@20261117T0830", "occurrence", Actor.User);
        var gap = Assert.Single(h.Day(tue).CareGaps());
        Assert.Equal(tue.AddHours(9), gap.Start);
        Assert.Equal(tue.AddHours(14).AddMinutes(50), gap.End); // on the way to the club from 14:50
    }

    [Fact]
    public void Care_event_and_can_stay_alone_cover_children()
    {
        using var h = new Household();
        h.School();
        h.Add("Grandma has Leo", ["grandma", "leo"], Household.Monday.AddHours(15), Household.Monday.AddHours(17), e => e.Kind = EventKind.Care);
        var mia = h.Store.GetMember("mia")!;
        mia.CanStayAlone = true;
        h.Store.SaveMember(mia, Actor.User);
        Assert.Empty(h.Day(Household.Monday).CareGaps());
    }

    [Fact]
    public void An_adult_in_the_childs_event_covers_them_without_kids_along()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work shift", ["anna"], sat.AddHours(9), sat.AddHours(17), e => e.PlaceId = "downtown");
        h.Add("Soccer practice", ["steve", "leo"], sat.AddHours(10), sat.AddHours(11), e => e.PlaceId = "downtown");
        var gaps = h.Day(sat).CareGaps();
        Assert.DoesNotContain(gaps, g => g.Children.Contains("leo"));
        Assert.Contains(gaps, g => g.Children.Contains("mia")); // Mia isn't at soccer, so she's alone while Steve is out
    }

    [Fact]
    public void Unsupervised_practice_is_a_gap_from_drop_off_to_pick_up()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work shift", ["anna"], sat.AddHours(9), sat.AddHours(17), e => e.PlaceId = "downtown");
        h.Add("Soccer practice", ["leo"], sat.AddHours(10), sat.AddHours(11), e =>
        {
            e.PlaceId = "downtown";
            e.DriverOut = "steve";
            e.DriverBack = "steve";
        });
        // Steve is free at home during practice, but Leo isn't with him; Steve has him on the drives.
        var gap = Assert.Single(h.Day(sat).CareGaps(), g => g.Children.Contains("leo"));
        Assert.Equal(sat.AddHours(10), gap.Start);
        Assert.Equal(sat.AddHours(11), gap.End);
    }

    [Fact]
    public void Children_at_home_ride_along_on_a_pickup()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work shift", ["anna"], sat.AddHours(9), sat.AddHours(17), e => e.PlaceId = "downtown");
        h.Add("Practice", ["leo"], sat.AddHours(10), sat.AddHours(11), e =>
        {
            e.PlaceId = "downtown";
            e.Supervised = true;
            e.DriverOut = "steve";
            e.DriverBack = "steve";
        });
        // Steve is the only adult home; Mia comes with him on both drives.
        Assert.Empty(h.Day(sat).CareGaps());
    }

    [Fact]
    public void Kids_along_covers_them()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Family dinner", ["steve", "anna", "mia", "leo"], sat.AddHours(18), sat.AddHours(20), e => { e.KidsAlong = true; e.PlaceId = "downtown"; });
        Assert.Empty(h.Day(sat).CareGaps());
    }

    [Fact]
    public void All_day_trip_away_while_the_other_adult_works_is_a_gap()
    {
        using var h = new Household();
        var anna = h.Store.GetMember("anna")!;
        anna.WorkHours.Clear();
        h.Store.SaveMember(anna, Actor.User);
        var tue = Household.Monday.AddDays(1);
        h.Add("Day in the city", ["anna"], tue, tue.AddDays(1), e => { e.AllDay = true; e.Busy = true; });
        var gap = Assert.Single(h.Day(tue).CareGaps());
        Assert.Equal(tue.AddHours(9), gap.Start); // Steve covers until work starts, and again after it ends
        Assert.Equal(tue.AddHours(17), gap.End);
        Assert.Single(gap.OccurrenceIds);
    }

    [Fact]
    public void Unmarked_all_day_events_follow_the_setting_not_the_location()
    {
        using var h = new Household(work: false);
        var tue = Household.Monday.AddDays(1);
        h.Add("Pajama day", ["steve", "anna"], tue, tue.AddDays(1), e => e.AllDay = true);
        h.Add("Conference", ["steve", "anna"], tue, tue.AddDays(1), e => { e.AllDay = true; e.PlaceId = "downtown"; });
        h.Add("Dentist", ["anna"], tue.AddHours(10), tue.AddHours(11));
        Assert.Empty(h.Day(tue).CareGaps());
        Assert.Empty(h.Day(tue).Problems());
    }

    [Fact]
    public void All_day_busy_mark_overrides_the_fallbacks()
    {
        using var h = new Household(work: false);
        var tue = Household.Monday.AddDays(1);
        // Marked busy with no place: both parents away leaves the kids uncovered.
        h.Add("Away", ["steve", "anna"], tue, tue.AddDays(1), e => { e.AllDay = true; e.Busy = true; });
        Assert.Single(h.Day(tue).CareGaps());
        // Marked free with a place: a reminder, not an absence.
        var wed = tue.AddDays(1);
        h.Add("Bake sale", ["steve", "anna"], wed, wed.AddDays(1), e => { e.AllDay = true; e.Busy = false; e.PlaceId = "lincoln-elementary"; });
        Assert.Empty(h.Day(wed).CareGaps());
    }

    [Fact]
    public void Assistant_must_say_whether_an_all_day_event_is_busy()
    {
        using var h = new Household();
        var reader = new DraftReader(h.Store);
        var missing = Assert.Throws<StoreException>(() => reader.ReadEvent(JsonNode.Parse("""{"title":"Rockettes","members":["anna"],"start":"2026-12-10","all_day":true}""")!.AsObject()));
        Assert.Contains("busy", missing.Message);
        Assert.Contains("propose_holiday", missing.Message);
        var e = reader.ReadEvent(JsonNode.Parse("""{"title":"Rockettes","members":["anna"],"start":"2026-12-10","all_day":true,"busy":true}""")!.AsObject());
        Assert.True(e.Busy);
        Assert.Throws<StoreException>(() => reader.ReadChanges(JsonNode.Parse("""{"all_day":true}""")!.AsObject()));
        Assert.False(reader.ReadChanges(JsonNode.Parse("""{"all_day":true,"busy":false}""")!.AsObject())["busy"]!.GetValue<bool>());
        // Timed events don't need it.
        Assert.Null(reader.ReadEvent(JsonNode.Parse("""{"title":"Call","members":["steve"],"start":"2026-11-21T15:00"}""")!.AsObject()).Busy);
    }

    [Fact]
    public void Pto_clears_repeating_work_meetings_but_not_one_offs()
    {
        using var h = new Household(work: false);
        var thu = Household.Monday.AddDays(3);
        h.Add("Away", ["anna"], thu, thu.AddDays(1), e => { e.AllDay = true; e.Busy = true; });
        h.Add("Steve meetings", ["steve"], Household.Monday.AddHours(13.5), Household.Monday.AddHours(14.5), e =>
        {
            e.Recurrence = "FREQ=WEEKLY;BYDAY=MO,WE,TH";
            e.Category = "work";
        });
        Assert.Single(h.Day(thu).CareGaps()); // the meeting leaves nobody with the kids
        h.Store.SaveHoliday(new Holiday { Name = "Steve PTO", Start = DateOnly.FromDateTime(thu), End = DateOnly.FromDateTime(thu), Off = ["steve"] }, Actor.User);
        var day = h.Day(thu);
        Assert.Empty(day.CareGaps());
        Assert.Equal(["steve"], day.OffFor(h.Store.Occurrences(thu, thu.AddDays(1)).Single(o => o.Event.Title == "Steve meetings")));
        // A one-off meeting booked on the PTO day still counts.
        h.Add("Vendor call", ["steve"], thu.AddHours(16), thu.AddHours(17), e => e.Category = "work");
        Assert.Single(h.Day(thu).CareGaps());
    }

    [Fact]
    public void Overnight_trip_is_a_gap()
    {
        using var h = new Household(work: false);
        var fri = new DateTime(2026, 11, 20);
        h.Add("Weekend away", ["steve", "anna"], fri.AddHours(18), fri.AddDays(2).AddHours(12));
        var gaps = Planner.For(h.Store, fri, fri.AddDays(3)).CareGaps();
        var gap = Assert.Single(gaps);
        Assert.Equal(fri.AddHours(18), gap.Start);
        Assert.Equal(fri.AddDays(2).AddHours(12), gap.End);
    }

    [Fact]
    public void Accepted_gaps_come_back_resolved()
    {
        using var h = new Household();
        h.School();
        h.Store.AcceptGap(new AcceptedGap { Children = ["mia", "leo"], Start = Household.Monday.AddHours(15), End = Household.Monday.AddHours(17), Note = "At the neighbours'" }, Actor.User);
        var gap = Assert.Single(h.Day(Household.Monday).CareGaps());
        Assert.True(gap.Resolved);
        Assert.Equal("At the neighbours'", gap.ResolutionNote);
    }

    [Fact]
    public void Late_pickup_is_a_ride_gap()
    {
        using var h = new Household();
        var tue = Household.Monday.AddDays(1);
        h.Store.SaveMember(new Member { Id = "mia", Name = "Mia", Role = Role.Child, CanStayAlone = true }, Actor.User);
        h.Add("Soccer practice", ["mia"], tue.AddHours(15.5), tue.AddHours(16.5), e => { e.PlaceId = "north-field"; e.Supervised = true; });
        var rides = h.Day(tue).RideGaps();
        Assert.Equal(2, rides.Count);
        Assert.All(rides, r => Assert.Contains("Nobody free to drive Mia", r.Message));

        // Once Anna is free, supervised practice still needs a named driver for each leg.
        var anna = h.Store.GetMember("anna")!;
        anna.WorkHours[0].End = new TimeOnly(15, 0);
        h.Store.SaveMember(anna, Actor.User);
        var unset = h.Day(tue).RideGaps();
        Assert.Equal(2, unset.Count);
        Assert.All(unset, r => Assert.Contains("No driver set for Mia", r.Message));
        Assert.All(unset, r => Assert.Contains("free: Anna", r.Message));

        // Assigning Anna fixes both legs; a busy assigned driver is flagged.
        var e = h.Store.Events.Single(x => x.Title == "Soccer practice");
        h.Store.UpdateEvent(e.Id, "series", new JsonObject { ["driverOut"] = "anna", ["driverBack"] = "anna" }, Actor.User);
        Assert.Empty(h.Day(tue).RideGaps());
        h.Store.UpdateEvent(e.Id, "series", new JsonObject { ["driverBack"] = "steve" }, Actor.User);
        var busy = Assert.Single(h.Day(tue).RideGaps());
        Assert.Equal("back", busy.Leg);
        Assert.Contains("Steve is driving", busy.Message);
    }

    [Fact]
    public void Driving_caregiver_counts_only_while_on_duty()
    {
        using var h = new Household(); // Grandma can drive; Steve and Anna work 9-17
        var tue = Household.Monday.AddDays(1);
        h.Add("Party", ["leo"], tue.AddHours(14), tue.AddHours(15), e => e.PlaceId = "downtown");
        Assert.Equal(2, h.Day(tue).RideGaps().Count);

        h.Add("Grandma has Leo", ["grandma", "leo"], tue.AddHours(13), tue.AddHours(17), e => e.Kind = EventKind.Care);
        Assert.Empty(h.Day(tue).RideGaps());

        // A caregiver who doesn't drive is no help.
        var grandma = h.Store.GetMember("grandma")!;
        grandma.CanDrive = false;
        h.Store.SaveMember(grandma, Actor.User);
        Assert.Equal(2, h.Day(tue).RideGaps().Count);
    }

        [Fact]
    public void Working_from_home_allows_short_drives()
    {
        using var h = new Household(); // Steve and Anna work 9-17; Grandma has no care event, so can't drive
        var tue = Household.Monday.AddDays(1);
        h.Add("Dentist", ["leo"], tue.AddHours(14), tue.AddHours(15), e => e.PlaceId = "lincoln-elementary"); // 10 min away
        Assert.Equal(2, h.Day(tue).RideGaps().Count);

        // Anna works from home: a 20-minute round trip fits (default limit 20).
        var anna = h.Store.GetMember("anna")!;
        anna.WorkHours[0].FromHome = true;
        h.Store.SaveMember(anna, Actor.User);
        Assert.Empty(h.Day(tue).RideGaps());

        // North Field is 15 min each way: 30 min away is too long.
        h.Add("Practice", ["mia"], tue.AddHours(16), tue.AddHours(16.5), e => e.PlaceId = "north-field");
        Assert.Equal(2, h.Day(tue).RideGaps().Count(r => r.Message.Contains("Practice")));

        // The limit is a household setting; 0 turns it off.
        var settings = h.Store.Settings;
        settings.WfhDriveMinutes = 0;
        h.Store.SaveSettings(settings, Actor.User);
        Assert.Equal(4, h.Day(tue).RideGaps().Count);
    }

    [Fact]
    public void Unsupervised_events_only_flag_rides_nobody_can_do()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Party", ["leo"], sat.AddHours(14), sat.AddHours(16), e => e.PlaceId = "downtown");
        Assert.Empty(h.Day(sat).RideGaps());
    }

    [Fact]
    public void Supervised_event_without_a_place_still_needs_drivers()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Swim lesson", ["leo"], sat.AddHours(10), sat.AddHours(11), e => e.Supervised = true);
        Assert.Equal(["out", "back"], h.Day(sat).RideGaps().Select(r => r.Leg));

        // Arranged transport (carpool, bus) or a parent going along needs no driver.
        var e = h.Store.Events.Single(x => x.Title == "Swim lesson");
        h.Store.UpdateEvent(e.Id, "series", new JsonObject { ["transport"] = "arranged" }, Actor.User);
        Assert.Empty(h.Day(sat).RideGaps());
        h.Add("Swim lesson 2", ["leo", "anna"], sat.AddHours(12), sat.AddHours(13), e => e.Supervised = true);
        Assert.Empty(h.Day(sat).RideGaps());
    }

    [Fact]
    public void Overlaps_and_travel_infeasible()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Haircut", ["steve"], sat.AddHours(10), sat.AddHours(11), e => e.PlaceId = "downtown");
        h.Add("Coffee", ["steve"], sat.AddHours(10.5), sat.AddHours(11.5));
        h.Add("Match", ["steve"], sat.AddHours(13), sat.AddHours(14), e => e.PlaceId = "downtown");
        h.Add("Practice", ["steve"], sat.AddHours(14).AddMinutes(5), sat.AddHours(15), e => e.PlaceId = "north-field");
        var places = h.Store.GetPlace("downtown")!;
        places.TravelTo["north-field"] = 20;
        h.Store.SavePlace(places, Actor.User);
        var problems = h.Day(sat).Overlaps();
        Assert.Contains(problems, p => p.Kind == "overlap" && p.Message.Contains("Haircut"));
        Assert.Contains(problems, p => p.Kind == "travel_infeasible" && p.Message.Contains("20 min needed, 5 min between"));
    }
}

public class QueryTests
{
    [Fact]
    public void Free_time_for_everyone_skips_work_and_school()
    {
        using var h = new Household();
        h.School();
        var slots = Planner.For(h.Store, Household.Monday, Household.Monday.AddDays(1))
            .FreeTime(["steve", "anna", "mia", "leo"], TimeSpan.FromMinutes(60));
        var slot = Assert.Single(slots);
        Assert.Equal(Household.Monday.AddHours(17), slot.Start);
        Assert.Equal(Household.Monday.AddHours(21), slot.End);
    }

    [Fact]
    public void Important_dates_include_birthdays_flags_and_categories()
    {
        using var h = new Household();
        h.Add("Dentist", ["leo"], Household.Monday.AddDays(2).AddHours(16), Household.Monday.AddDays(2).AddHours(17), e => e.Category = "medical");
        h.Add("Recital", ["mia"], Household.Monday.AddDays(3).AddHours(18), Household.Monday.AddDays(3).AddHours(19), e => e.Important = true);
        h.Add("Groceries", ["steve"], Household.Monday.AddDays(3).AddHours(10), Household.Monday.AddDays(3).AddHours(11));
        var dates = Planner.For(h.Store, Household.Monday, Household.Monday.AddDays(14)).ImportantDates(h.Clock.Now);
        Assert.Equal(["Dentist", "Recital", "Mia's birthday (12)"], dates.Select(d => d.Title));
    }
}

public class RideEventTests
{
    [Fact]
    public void A_pickup_event_with_the_driver_and_child_is_the_ride_not_a_clash()
    {
        using var h = new Household(work: false);
        var tue = Household.Monday.AddDays(1);
        h.Add("Leo â€“ Preschool", ["leo"], tue.AddHours(9), tue.AddHours(11).AddMinutes(20), e =>
        {
            e.Recurrence = "FREQ=WEEKLY;BYDAY=TU,TH";
            e.Supervised = true;
            e.PlaceId = "lincoln-elementary";
            e.DriverOut = "steve";
            e.DriverBack = "anna";
        });
        h.Add("Preschool pickup â€“ Anna & Leo", ["anna", "leo"], tue.AddHours(11).AddMinutes(14), tue.AddHours(11).AddMinutes(26), e =>
        {
            e.Recurrence = "FREQ=WEEKLY;BYDAY=TU,TH";
            e.Kind = EventKind.Care;
        });
        var planner = h.Day(tue);
        Assert.Empty(planner.Overlaps());
        Assert.Empty(planner.RideGaps());

        // On a holiday with Leo off, preschool is skipped and so is its pickup: Anna isn't driving or busy.
        h.Store.SaveHoliday(new Holiday { Name = "Teacher day", Start = DateOnly.FromDateTime(tue), Off = ["leo"] }, Actor.User);
        var off = h.Day(tue);
        var pickup = off.Occurrences.First(o => o.Event.Title.StartsWith("Preschool pickup") && o.Start.Date == tue);
        Assert.Equal(["anna", "leo"], off.OffFor(pickup));
        Assert.DoesNotContain(off.Timeline("anna"), t => t.Occurrence.OccurrenceId == pickup.OccurrenceId);
        Assert.Empty(off.Problems());
        h.Store.DeleteHoliday(h.Store.Holidays[0].Id, Actor.User);

        // A different event for the driver at pick-up time is still a real problem.
        h.Add("Dentist", ["anna"], tue.AddHours(11), tue.AddHours(12), e => e.PlaceId = "downtown");
        Assert.Contains(h.Day(tue).RideGaps(), r => r.Message.Contains("Anna is driving Leo"));
    }

    [Fact]
    public void Conflicts_can_be_marked_fine_for_a_day_or_every_time()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        var a = h.Add("Coaching", ["steve"], sat.AddHours(10), sat.AddHours(11), e => e.Recurrence = "FREQ=WEEKLY;BYDAY=SA");
        var b = h.Add("Phone call", ["steve"], sat.AddHours(10.5), sat.AddHours(11), e => e.Recurrence = "FREQ=WEEKLY;BYDAY=SA");
        var p = Assert.Single(h.Day(sat).Problems());
        Assert.False(p.Resolved);

        h.Store.AcceptProblem(new AcceptedProblem { Kind = "overlap", EventIds = [a.Id, b.Id], Date = DateOnly.FromDateTime(sat), Note = "Call from the sideline" }, Actor.User);
        Assert.True(Assert.Single(h.Day(sat).Problems()).Resolved);
        Assert.False(Assert.Single(h.Day(sat.AddDays(7)).Problems()).Resolved); // only that day

        var every = h.Store.AcceptProblem(new AcceptedProblem { Kind = "overlap", EventIds = [b.Id, a.Id], Note = "Always fine" }, Actor.User);
        var next = Assert.Single(h.Day(sat.AddDays(7)).Problems());
        Assert.True(next.Resolved);
        Assert.Equal(every.Id, next.AcceptedProblemId);
        Assert.Equal("Always fine", next.ResolutionNote);

        h.Store.DeleteAcceptedProblem(every.Id, Actor.User);
        Assert.False(Assert.Single(h.Day(sat.AddDays(7)).Problems()).Resolved);
        Assert.Throws<StoreException>(() => h.Store.AcceptProblem(new AcceptedProblem { Kind = "care_gap", EventIds = [a.Id], Note = "x" }, Actor.User));
    }
}

public class CaregiverTests
{
    [Fact]
    public void Care_gaps_say_which_caregivers_are_free()
    {
        using var h = new Household(); // Grandma is a caregiver
        h.School();
        var gap = Assert.Single(h.Day(Household.Monday).CareGaps());
        var grandma = Assert.Single(gap.Caregivers);
        Assert.True(grandma.Free);

        // A caregiver-only event marks them unavailable, without creating a gap or covering anyone.
        h.Add("Grandma away", ["grandma"], Household.Monday.AddHours(14), Household.Monday.AddHours(18));
        gap = Assert.Single(h.Day(Household.Monday).CareGaps());
        Assert.False(gap.Caregivers[0].Free);
        Assert.Equal("Grandma away", gap.Caregivers[0].BusyWith);

        var found = h.Call("find_care_gaps", """{"from":"2026-11-16","to":"2026-11-16"}""");
        Assert.Equal("Grandma away", found["gaps"]![0]!["caregivers_busy"]![0]!["with"]!.ToString());
    }
}

public class HolidayTests
{
    private static readonly DateOnly Mon = DateOnly.FromDateTime(Household.Monday);

    [Fact]
    public void Kids_off_school_while_parents_work_is_a_care_gap()
    {
        using var h = new Household(); // Steve and Anna work 9-17
        h.School();
        var before = Assert.Single(h.Day(Household.Monday).CareGaps());
        Assert.Equal(Household.Monday.AddHours(15).AddMinutes(10), before.Start); // normally once they're home from school

        h.Store.SaveHoliday(new Holiday { Name = "Teacher work day", Start = Mon, Off = ["mia", "leo"] }, Actor.User);
        var planner = h.Day(Household.Monday);
        var school = planner.Occurrences.First(o => o.Event.Title == "School" && o.Start.Date == Household.Monday);
        Assert.Equal(["mia", "leo"], planner.OffFor(school));
        var gap = Assert.Single(planner.CareGaps());
        Assert.Equal(Household.Monday.AddHours(9), gap.Start);
        Assert.Equal(Household.Monday.AddHours(17), gap.End);

        // Tuesday is a normal school day.
        Assert.Equal(Household.Monday.AddDays(1).AddHours(15).AddMinutes(10), Assert.Single(h.Day(Household.Monday.AddDays(1)).CareGaps()).Start);
    }

    [Fact]
    public void A_parent_off_covers_the_kids_and_one_off_events_still_happen()
    {
        using var h = new Household();
        h.School();
        h.Add("Soccer match", ["mia"], Household.Monday.AddHours(10), Household.Monday.AddHours(11), e => { e.Supervised = true; e.PlaceId = "north-field"; });
        h.Store.SaveHoliday(new Holiday { Name = "Thanksgiving", Start = Mon, End = Mon.AddDays(1), Off = ["mia", "leo", "steve"] }, Actor.User);

        var planner = h.Day(Household.Monday);
        Assert.Empty(planner.CareGaps()); // Steve is off work
        Assert.Contains(planner.Timeline("mia"), t => t.Occurrence.Event.Title == "Soccer match");
        Assert.DoesNotContain(planner.Timeline("mia"), t => t.Occurrence.Event.Title == "School");
        Assert.DoesNotContain(planner.RideGaps(), r => r.Message.Contains("School"));
        // Anna still works; Steve has no work hours on the holiday.
        Assert.DoesNotContain(planner.Busy("steve"), b => b.Start.Date == Household.Monday);
        Assert.Contains(planner.Busy("anna"), b => b.Start.Date == Household.Monday);
    }

    [Fact]
    public void Assistant_proposes_holidays_with_the_gaps_they_cause()
    {
        using var h = new Household();
        h.School();
        // 'off' lists are refused: everyone is off unless named as an exception.
        Assert.Contains("not_off", Assert.Throws<StoreException>(() => h.Call("propose_holiday", """{"name":"Teacher work day","start":"2026-11-17","off":["Mia"]}""")).Message);
        var p = h.Call("propose_holiday", """{"name":"Teacher work day","start":"2026-11-17","not_off":["Steve","Mom"]}""")["proposals"]![0]!;
        Assert.Equal("Holiday: Teacher work day, Tue 17 Nov (off: Leo, Mia)", p["summary"]!.ToString());
        Assert.Contains(p["new_problems"]!.AsArray(), x => x!["kind"]!.ToString() == "care_gap");
        Assert.Empty(h.Store.Holidays);
        h.Proposals.Review([p["proposal_id"]!.ToString()], []);
        var holiday = Assert.Single(h.Store.Holidays);

        // Changing it without not_off keeps who is off.
        var moved = h.Call("propose_holiday", $$$"""{"holiday_id":"{{{holiday.Id}}}","name":"Teacher work day","start":"2026-11-18"}""")["proposals"]![0]!;
        Assert.Contains("off: Leo, Mia", moved["summary"]!.ToString());

        // A personal day off names just that person; mixing the two modes is refused.
        var pto = h.Call("propose_holiday", """{"name":"Steve PTO","start":"2026-11-25","only_off":["Dad"]}""")["proposals"]![0]!;
        Assert.EndsWith("(off: Steve)", pto["summary"]!.ToString());
        Assert.Throws<StoreException>(() => h.Call("propose_holiday", """{"name":"x","start":"2026-11-25","only_off":["steve"],"not_off":["anna"]}"""));

        // A new holiday has to say which kind it is.
        Assert.Contains("not_off", Assert.Throws<StoreException>(() => h.Call("propose_holiday", """{"name":"Christmas","start":"2026-12-25"}""")).Message);

        // No exceptions: every adult and child is off (not caregivers).
        var all = h.Call("propose_holiday", """{"name":"Christmas","start":"2026-12-25","not_off":[]}""")["proposals"]![0]!;
        Assert.Contains("off: Anna, Steve, Leo, Mia", all["summary"]!.ToString());

        var context = h.Call("get_context");
        Assert.Equal("Teacher work day", context["holidays"]![0]!["name"]!.ToString());
        var del = h.Call("propose_delete_holiday", $$$"""{"holiday_id":"{{{holiday.Id}}}"}""")["proposals"]![0]!;
        Assert.Contains(del["fixes"]!.AsArray(), x => x!["kind"]!.ToString() == "care_gap");
    }

    [Fact]
    public void A_couple_of_hours_of_pto_covers_the_kids_then()
    {
        using var h = new Household(); // Steve and Anna work 9-17
        h.School();
        Assert.Single(h.Day(Household.Monday).CareGaps()); // from when they're home from school
        h.Add("Steve standup", ["steve"], Household.Monday.AddHours(15.5), Household.Monday.AddHours(16), e => { e.Recurrence = "FREQ=WEEKLY;BYDAY=MO"; e.Category = "work"; });
        h.Add("Steve review", ["steve"], Household.Monday.AddHours(10), Household.Monday.AddHours(11), e => { e.Recurrence = "FREQ=WEEKLY;BYDAY=MO"; e.Category = "work"; });

        h.Store.SaveHoliday(new Holiday { Name = "Steve PTO", Start = Mon, End = Mon, Off = ["steve"], StartTime = new(15, 0), EndTime = new(17, 0) }, Actor.User);
        var planner = h.Day(Household.Monday);
        Assert.Empty(planner.CareGaps());
        // Labelled simply "Off", whatever name it was given.
        Assert.Equal(Holiday.OffName, h.Store.Holidays[0].Name);
        Assert.True(planner.OffIsPartDay(planner.Occurrences.First(o => o.Event.Title == "Steve standup")));
        // Work hours before the PTO still count; the meeting in the window is skipped, the morning one isn't.
        Assert.Contains(planner.Busy("steve"), b => b.Start == Household.Monday.AddHours(9) && b.End == Household.Monday.AddHours(15));
        Assert.DoesNotContain(planner.Busy("steve"), b => b.Overlaps(new Span(Household.Monday.AddHours(15), Household.Monday.AddHours(17))));
        Assert.Contains(planner.Timeline("steve"), t => t.Occurrence.Event.Title == "Steve review");
        Assert.DoesNotContain(planner.Timeline("steve"), t => t.Occurrence.Event.Title == "Steve standup");
        // School isn't affected: Steve's off, not the kids.
        Assert.Contains(planner.Timeline("mia"), t => t.Occurrence.Event.Title == "School");

        // Too short a window leaves the rest of the gap.
        h.Store.SaveHoliday(new Holiday { Id = h.Store.Holidays[0].Id, Name = "Steve PTO", Start = Mon, Off = ["steve"], StartTime = new(15, 0), EndTime = new(16, 0) }, Actor.User);
        Assert.Equal(Household.Monday.AddHours(16), Assert.Single(h.Day(Household.Monday).CareGaps()).Start);

        Assert.Throws<StoreException>(() => h.Store.SaveHoliday(new Holiday { Name = "Bad", Start = Mon, End = Mon.AddDays(1), Off = ["steve"], StartTime = new(15, 0), EndTime = new(17, 0) }, Actor.User));
        Assert.Throws<StoreException>(() => h.Store.SaveHoliday(new Holiday { Name = "Bad", Start = Mon, Off = ["steve"], StartTime = new(17, 0), EndTime = new(15, 0) }, Actor.User));
        Assert.Throws<StoreException>(() => h.Store.SaveHoliday(new Holiday { Name = "Bad", Start = Mon, Off = ["steve"], StartTime = new(15, 0) }, Actor.User));
    }

    [Fact]
    public void Checklist_items_are_ticked_per_occurrence_of_a_repeating_event()
    {
        using var h = new Household();
        var swim = h.Add("Swim", ["mia"], Household.Monday.AddHours(16), Household.Monday.AddHours(17), e =>
        {
            e.Recurrence = "FREQ=WEEKLY;BYDAY=MO";
            e.Checklist = [new() { Text = " Goggles " }, new() { Text = "Towel" }, new() { Text = "" }, new() { Text = "Wet kit bag", Leg = "BACK" }];
        });
        Assert.Equal(["Goggles", "Towel", "Wet kit bag"], swim.Checklist.Select(i => i.Text));
        Assert.Equal(["out", "out", "back"], swim.Checklist.Select(i => i.Leg));
        Assert.All(swim.Checklist, i => Assert.StartsWith("c_", i.Id));
        var goggles = swim.Checklist[0].Id;

        var thisWeek = $"{swim.Id}@20261116T1600";
        h.Store.TickChecklist(thisWeek, goggles, true, Actor.User);
        var planner = Planner.For(h.Store, Household.Monday, Household.Monday.AddDays(14));
        var occs = planner.Occurrences.Where(o => o.Event.Title == "Swim").OrderBy(o => o.Start).ToList();
        Assert.True(occs[0].Checklist().Single(c => c.Item.Id == goggles).Done);
        Assert.False(occs[1].Checklist().Single(c => c.Item.Id == goggles).Done); // next week starts fresh

        // Editing the list keeps ticks on items that stay; "checked" can't be overwritten by an edit.
        var kept = h.Store.GetEvent(swim.Id)!.Checklist.Take(2).ToList();
        h.Store.UpdateEvent(swim.Id, "series", new JsonObject { ["checklist"] = JsonSerializer.SerializeToNode(kept, Json.Web), ["checked"] = new JsonArray() }, Actor.User);
        Assert.Contains(goggles, Assert.Single(h.Store.GetEvent(swim.Id)!.Checked));
        h.Store.TickChecklist(thisWeek, goggles, false, Actor.User);
        Assert.Empty(h.Store.GetEvent(swim.Id)!.Checked);
        Assert.Throws<StoreException>(() => h.Store.TickChecklist(thisWeek, "c_gone", true, Actor.User));
    }

    [Fact]
    public void Assistant_sets_and_changes_a_checklist()
    {
        using var h = new Household();
        var p = h.Call("propose_events", """{"events":[{"title":"Swim","members":["Mia"],"start":"2026-11-23T16:00","duration_minutes":60,"checklist":[{"text":"Goggles"},"Towel",{"text":"Wet kit bag","leg":"back"}]}]}""")["proposals"]![0]!;
        h.Proposals.Review([p["proposal_id"]!.ToString()], []);
        var swim = h.Store.Events.Single(e => e.Title == "Swim");
        Assert.Equal(["Goggles", "Towel", "Wet kit bag"], swim.Checklist.Select(i => i.Text));
        h.Store.TickChecklist(swim.Id, swim.Checklist[0].Id, true, Actor.User);

        var shown = h.Call("get_event", $$"""{"event_id":"{{swim.Id}}"}""")["checklist"]!.AsArray();
        Assert.True(shown[0]!["done"]!.GetValue<bool>());

        // Replacing the list, keeping Goggles by its id: its tick stays.
        var u = h.Call("propose_update", $$$"""{"event_id":"{{{swim.Id}}}","changes":{"checklist":[{"id":"{{{swim.Checklist[0].Id}}}","text":"Goggles"},{"text":"Snack"}]}}""")["proposals"]![0]!;
        h.Proposals.Review([u["proposal_id"]!.ToString()], []);
        var after = h.Store.GetEvent(swim.Id)!;
        Assert.Equal(["Goggles", "Snack"], after.Checklist.Select(i => i.Text));
        Assert.Equal([swim.Checklist[0].Id], after.Checked);
    }

    [Fact]
    public void Leave_reminders_count_whats_left_on_the_checklist()
    {
        using var h = new Household();
        var swim = h.Add("Swim", ["mia", "anna"], Household.Monday.AddHours(16), Household.Monday.AddHours(17), e =>
        {
            e.TravelIn = 20; // leave 3:40
            e.DriverBack = "steve";
            e.Checklist = [new() { Text = "Goggles" }, new() { Text = "Towel" }, new() { Text = "Wet kit bag", Leg = "back" }];
        });
        var leave = Assert.Single(Notifications.Due(h.Store, Household.Monday.AddHours(15).AddMinutes(30), "anna", null, 15));
        Assert.Equal("Leave in 10 min (3:40pm) · 2 on the list", leave.Title);
        Assert.EndsWith("\n☐ Goggles, Towel", leave.Body);

        h.Store.TickChecklist(swim.Id, swim.Checklist[0].Id, true, Actor.User);
        Assert.Equal("Leave in 10 min (3:40pm) · 1 on the list", Notifications.Due(h.Store, Household.Monday.AddHours(15).AddMinutes(30), "anna", null, 15).Single().Title);
        Assert.Contains("1 on the list", Notifications.Morning(h.Store, Household.Monday, "anna").Body);

        // Before leaving the place: for those there and whoever picks up, before the end.
        Assert.Empty(Notifications.Due(h.Store, Household.Monday.AddHours(16).AddMinutes(44), "anna", null, 15));
        var back = Assert.Single(Notifications.Due(h.Store, Household.Monday.AddHours(16).AddMinutes(45), "anna", null, 15));
        Assert.Equal("Swim ends in 15 min · 1 on the list", back.Title);
        Assert.Equal("Before leaving: Wet kit bag", back.Body);
        Assert.Single(Notifications.Due(h.Store, Household.Monday.AddHours(16).AddMinutes(50), "steve", null, 15));
        h.Store.TickChecklist(swim.Id, swim.Checklist[2].Id, true, Actor.User);
        Assert.Empty(Notifications.Due(h.Store, Household.Monday.AddHours(16).AddMinutes(50), "anna", null, 15));

        // No travel time: a list still gets a reminder before it starts.
        h.Add("Bake sale", ["anna"], Household.Monday.AddHours(19), Household.Monday.AddHours(20), e => e.Checklist = [new() { Text = "Cookies" }]);
        Assert.Equal("Bake sale in 15 min · 1 on the list", Notifications.Due(h.Store, Household.Monday.AddHours(18).AddMinutes(45), "anna", null, 15).Single().Title);
    }

    [Fact]
    public void Morning_summary_covers_me_and_the_kids_once_its_time()
    {
        using var h = new Household(); // Steve and Anna work 9-17
        h.School();
        h.Add("Dentist", ["steve"], Household.Monday.AddHours(18), Household.Monday.AddHours(19), e => e.TravelIn = 20);
        h.Add("Anna call", ["anna"], Household.Monday.AddHours(12), Household.Monday.AddHours(13));
        var seven = new TimeOnly(7, 0);

        Assert.Empty(Notifications.Due(h.Store, Household.Monday.AddHours(6.9), "steve", seven, null));
        var morning = Assert.Single(Notifications.Due(h.Store, Household.Monday.AddHours(7), "steve", seven, null));
        Assert.Equal("morning:2026-11-16", morning.Key);
        Assert.Equal("Today · Mon 16 Nov", morning.Title);
        Assert.Contains("8:30am School · Mia, Leo", morning.Body);
        Assert.Contains("6pm Dentist · you (leave 5:40pm)", morning.Body);
        Assert.DoesNotContain("Anna call", morning.Body);
        Assert.Contains("⚠", morning.Body); // nobody has the kids from 3 to 5
        // Still sent a little late (the PC was asleep), not at lunchtime.
        Assert.Single(Notifications.Due(h.Store, Household.Monday.AddHours(9.5), "steve", seven, null));
        Assert.Empty(Notifications.Due(h.Store, Household.Monday.AddHours(10.5), "steve", seven, null));
        // Not linked to a person: everyone's day.
        Assert.Contains("Anna call", Notifications.Morning(h.Store, Household.Monday, null).Body);
        // Nothing on today, but gaps coming up: sent, to say so.
        var sunday = Notifications.Morning(h.Store, Household.Monday.AddDays(-1), "steve");
        Assert.False(sunday.Silent);
        Assert.Contains("gaps in the next 7 days, first Mon 16 Nov", sunday.Body);
        // Nothing on and nothing coming up: recorded, not sent.
        using var quiet = new Household(work: false);
        Assert.True(Notifications.Morning(quiet.Store, Household.Monday, "steve").Silent);
    }

    [Fact]
    public void Leave_reminder_comes_15_minutes_before_leave_time_for_my_events_and_drives()
    {
        using var h = new Household();
        h.Add("Dentist", ["steve"], Household.Monday.AddHours(18), Household.Monday.AddHours(19), e => e.TravelIn = 20); // leave 5:40
        h.Add("Swim", ["mia"], Household.Monday.AddHours(19.5), Household.Monday.AddHours(20.5), e => { e.TravelIn = 10; e.DriverOut = "anna"; }); // leave 7:20

        Assert.Empty(Notifications.Due(h.Store, Household.Monday.AddHours(17).AddMinutes(24), "steve", null, 15));
        var leave = Assert.Single(Notifications.Due(h.Store, Household.Monday.AddHours(17).AddMinutes(25), "steve", null, 15));
        Assert.Equal("Leave in 15 min (5:40pm)", leave.Title);
        Assert.StartsWith("Dentist at 6pm", leave.Body);
        Assert.True(leave.Urgent);
        Assert.Equal("Leave in 3 min (5:40pm)", Assert.Single(Notifications.Due(h.Store, Household.Monday.AddHours(17).AddMinutes(37), "steve", null, 15)).Title);
        Assert.Empty(Notifications.Due(h.Store, Household.Monday.AddHours(17).AddMinutes(40), "steve", null, 15));
        // Not Anna's event, and no reminders without a linked person.
        Assert.Empty(Notifications.Due(h.Store, Household.Monday.AddHours(17).AddMinutes(30), "anna", null, 15));
        Assert.Empty(Notifications.Due(h.Store, Household.Monday.AddHours(17).AddMinutes(30), null, null, 15));

        // Anna drives Mia to swim.
        var drive = Assert.Single(Notifications.Due(h.Store, Household.Monday.AddHours(19).AddMinutes(10), "anna", null, 15));
        Assert.Contains("you drive Mia", drive.Body);
        // Keyed by the leave time, so a moved event reminds again.
        Assert.EndsWith(":20261116T1740", leave.Key);
    }

    [Fact]
    public void Travel_typed_on_an_event_without_a_place_still_counts()
    {
        using var h = new Household();
        h.Add("Dentist", ["steve"], Household.Monday.AddHours(18), Household.Monday.AddHours(19), e => { e.TravelIn = 20; e.TravelOut = 15; });
        h.Add("Call", ["anna"], Household.Monday.AddHours(18), Household.Monday.AddHours(19));
        var planner = h.Day(Household.Monday);
        var dentist = Assert.Single(planner.Timeline("steve"), t => t.Occurrence.Event.Title == "Dentist");
        Assert.Equal((20, 15), (dentist.TravelIn, dentist.TravelOut));
        Assert.Equal(Household.Monday.AddHours(17).AddMinutes(40), dentist.BusyStart);
        Assert.Equal(Household.Monday.AddHours(19).AddMinutes(15), dentist.BusyEnd);
        var call = Assert.Single(planner.Timeline("anna"), t => t.Occurrence.Event.Title == "Call");
        Assert.Equal((0, 0), (call.TravelIn, call.TravelOut));
    }

    [Fact]
    public void Assistant_proposes_a_few_hours_of_pto()
    {
        using var h = new Household();
        h.School();
        var p = h.Call("propose_holiday", """{"name":"Steve PTO","start":"2026-11-18","only_off":["Steve"],"start_time":"15:00","end_time":"17:00"}""")["proposals"]![0]!;
        Assert.Equal("Off: Steve, Wed 18 Nov 3–5pm", p["summary"]!.ToString());
        Assert.Contains(p["fixes"]!.AsArray(), x => x!["kind"]!.ToString() == "care_gap");
        h.Proposals.Review([p["proposal_id"]!.ToString()], []);
        var pto = Assert.Single(h.Store.Holidays);
        Assert.Equal(new TimeOnly(15, 0), pto.StartTime);
        Assert.Equal("15:00", h.Call("list_holidays")["holidays"]![0]!["start_time"]!.ToString());

        // A change that doesn't mention times keeps them; a range of days drops them.
        var renamed = h.Call("propose_holiday", $$$"""{"holiday_id":"{{{pto.Id}}}","name":"Steve covering pickup","start":"2026-11-18"}""")["proposals"]![0]!;
        Assert.Contains("3–5pm", renamed["summary"]!.ToString());
        Assert.Throws<StoreException>(() => h.Call("propose_holiday", """{"name":"x","start":"2026-11-18","end":"2026-11-19","only_off":["Steve"],"start_time":"15:00","end_time":"17:00"}"""));
        Assert.Throws<StoreException>(() => h.Call("propose_holiday", """{"name":"x","start":"2026-11-18","only_off":["Steve"],"start_time":"15:00"}"""));
    }

    [Fact]
    public void Holidays_can_be_undone()
    {
        using var h = new Household();
        h.Store.SaveHoliday(new Holiday { Name = "Day off", Start = Mon, Off = ["steve"] }, Actor.User);
        h.Store.Undo(h.Store.Changes().First().Seq, Actor.User);
        Assert.Empty(h.Store.Holidays);
        Assert.Throws<StoreException>(() => h.Store.SaveHoliday(new Holiday { Name = "Bad", Start = Mon, End = Mon.AddDays(-1) }, Actor.User));
        Assert.Throws<StoreException>(() => h.Store.SaveHoliday(new Holiday { Name = "Bad", Start = Mon, Off = ["nobody"] }, Actor.User));
    }
}

public class ProposalTests
{
    [Fact]
    public void Member_update_marks_work_from_home_and_reports_the_ride_it_fixes()
    {
        using var h = new Household(); // Steve and Anna work 9-17 weekdays
        var tue = Household.Monday.AddDays(1);
        h.Add("Dentist", ["leo"], tue.AddHours(14), tue.AddHours(15), e => e.PlaceId = "lincoln-elementary"); // 10 min away

        var context = h.Call("get_context");
        Assert.Equal(20, context["wfh_drive_minutes"]!.GetValue<int>());
        var annaHours = context["members"]!.AsArray().Single(m => m!["id"]!.ToString() == "anna")!["work_hours"]![0]!;
        Assert.False(annaHours["from_home"]!.GetValue<bool>());

        var result = h.Call("propose_member_update", """
            {"member":"Mom","changes":{"work_hours":[{"days":["mon","tue","wed","thu","fri"],"start":"09:00","end":"17:00","from_home":true}]}}
            """);
        var p = result["proposals"]![0]!;
        Assert.Equal("pending", p["status"]!.ToString());
        Assert.Equal("Change Anna: work hours", p["summary"]!.ToString());
        Assert.Contains(p["fixes"]!.AsArray(), f => f!["kind"]!.ToString() == "ride_gap");
        Assert.False(h.Store.GetMember("anna")!.WorkHours[0].FromHome); // nothing changes before review

        h.Proposals.Review([p["proposal_id"]!.ToString()], []);
        var anna = h.Store.GetMember("anna")!;
        Assert.True(anna.WorkHours[0].FromHome);
        Assert.Equal(5, anna.WorkHours[0].Days.Count);
        Assert.Empty(h.Day(tue).RideGaps());
    }

    [Fact]
    public void Member_update_can_turn_driving_off_for_a_caregiver_and_rejects_bad_changes()
    {
        using var h = new Household();
        var p = h.Call("propose_member_update", """{"member":"grandma","changes":{"can_drive":false}}""")["proposals"]![0]!;
        h.Proposals.Review([p["proposal_id"]!.ToString()], []);
        Assert.False(h.Store.GetMember("grandma")!.CanDrive);

        Assert.Throws<StoreException>(() => h.Call("propose_member_update", """{"member":"leo","changes":{"can_drive":true}}"""));
        Assert.Throws<StoreException>(() => h.Call("propose_member_update", """{"member":"leo","changes":{"color":"#000"}}"""));
    }

    [Fact]
    public void Settings_proposal_changes_allowed_settings_only()
    {
        using var h = new Household();
        var p = h.Call("propose_settings", """{"changes":{"wfh_drive_minutes":30,"waking_start":"7:00"}}""")["proposals"]![0]!;
        Assert.Equal("Change settings: wfh drive minutes, waking start", p["summary"]!.ToString());
        Assert.Equal(20, h.Store.Settings.WfhDriveMinutes);
        h.Proposals.Review([p["proposal_id"]!.ToString()], []);
        Assert.Equal(30, h.Store.Settings.WfhDriveMinutes);
        Assert.Equal(new TimeOnly(7, 0), h.Store.Settings.WakingStart);

        // The assistant can't grant itself auto-accept or change sign-in details.
        Assert.Throws<StoreException>(() => h.Call("propose_settings", """{"changes":{"trusted_actions":["event_notes"]}}"""));
        Assert.Throws<StoreException>(() => h.Call("propose_settings", """{"changes":{"public_url":"https://evil.example"}}"""));
        Assert.Throws<StoreException>(() => h.Call("propose_settings", """{"changes":{"wfh_drive_minutes":-5}}"""));
    }

    [Fact]
    public void A_gap_another_proposal_takes_care_of_is_covered_not_a_conflict()
    {
        using var h = new Household(work: false);
        var gala = h.Call("propose_events", """
            {"events":[{"title":"Gala","members":["Mom","Dad"],"start":"2026-12-05T19:00","end":"2026-12-05T23:00","location":"Downtown"}]}
            """)["proposals"]![0]!["proposal_id"]!.ToString();
        var gap = Assert.Single(h.Proposals.List(ProposalStatus.Pending).Single(p => p.Id == gala).Problems, x => x.Kind == "care_gap");
        Assert.Null(gap.CoveredById);

        // Grandma for the whole gap, proposed separately: the gala's gap is now taken care of, and Claude is told so.
        var sitter = h.Call("propose_events", $$"""
            {"events":[{"title":"Grandma babysits","members":["grandma","mia","leo"],"start":"{{gap.Start:yyyy-MM-ddTHH:mm}}","end":"{{gap.End:yyyy-MM-ddTHH:mm}}"}]}
            """)["proposals"]![0]!["proposal_id"]!.ToString();
        var galaNow = h.Proposals.List(ProposalStatus.Pending).Single(p => p.Id == gala);
        var covered = Assert.Single(galaNow.Problems, x => x.Kind == "care_gap");
        Assert.Equal(sitter, covered.CoveredById);
        Assert.Equal("Grandma babysits", covered.CoveredBy?.Split(',')[0]);

        // Without the sitter, it's a conflict again.
        h.Proposals.Review([], [sitter]);
        Assert.Null(Assert.Single(h.Proposals.List(ProposalStatus.Pending).Single(p => p.Id == gala).Problems, x => x.Kind == "care_gap").CoveredById);
    }

    [Fact]
    public void Proposals_carry_new_care_gaps_and_apply_on_accept()
    {
        using var h = new Household(work: false);
        var result = h.Call("propose_events", """
            {"events":[{"title":"Gala","members":["Mom","Dad"],"start":"2026-12-05T19:00","end":"2026-12-05T23:00","location":"Downtown","source_snippet":"Gala Dec 5, 7pm"}]}
            """);
        var p = result["proposals"]![0]!;
        Assert.Equal("pending", p["status"]!.ToString());
        Assert.Equal("care_gap", p["new_problems"]![0]!["kind"]!.ToString());
        Assert.Empty(h.Store.Events);
        Assert.NotEmpty(h.Proposals.Ghosts(new DateTime(2026, 12, 5), new DateTime(2026, 12, 6)));

        var outcome = h.Proposals.Review([p["proposal_id"]!.ToString()], []);
        Assert.Single(outcome.Accepted);
        Assert.StartsWith("[Homebase] Proposal review: 1 of 1 accepted: 'Gala, ", outcome.Notice());
        Assert.Contains($"(event_id {outcome.Accepted[0].ResultId})", outcome.Notice());
        var e = Assert.Single(h.Store.Events);
        Assert.Equal(["anna", "steve"], e.Members.Order());
        Assert.Equal("assistant", e.Source);
        Assert.Equal(Actor.Assistant, h.Store.Changes().First().Actor);
    }

    [Fact]
    public void Event_reminders_go_to_the_people_in_it_at_their_time()
    {
        using var h = new Household(work: false);
        // Leo's dentist Tue 4pm, reminded the evening before at 7pm (21 hours) and an hour before.
        h.Add("Dentist", ["leo"], Household.Monday.AddDays(1).AddHours(16), Household.Monday.AddDays(1).AddHours(17), e => e.RemindMinutes = [60, 1260]);
        h.Add("Haircut", ["anna"], Household.Monday.AddDays(1).AddHours(10), Household.Monday.AddDays(1).AddHours(11), e => e.RemindMinutes = [30]);

        var evening = Household.Monday.AddHours(19).AddMinutes(5);
        var due = Notifications.Reminders(h.Store, evening, "steve").ToList();
        var n = Assert.Single(due); // a kids-only event reminds every adult; Anna's haircut isn't Steve's
        Assert.Equal("Dentist tomorrow at 4pm", n.Title);
        Assert.Contains("Leo", n.Body);
        Assert.Empty(Notifications.Reminders(h.Store, Household.Monday.AddHours(19).AddMinutes(40), "steve")); // past the grace

        Assert.Equal("Dentist in 1 hr", Notifications.Reminders(h.Store, Household.Monday.AddDays(1).AddHours(15), "anna").Single().Title);
        Assert.Equal("Haircut in 30 min", Notifications.Reminders(h.Store, Household.Monday.AddDays(1).AddHours(9).AddMinutes(30), "anna").Single().Title);
        Assert.Empty(Notifications.Reminders(h.Store, Household.Monday.AddDays(1).AddHours(9).AddMinutes(30), "steve"));
        // Not linked to a member: every reminder.
        Assert.Single(Notifications.Reminders(h.Store, Household.Monday.AddDays(1).AddHours(9).AddMinutes(30), null));
        // Sent with the rest, whatever the morning and leave settings.
        Assert.Single(Notifications.Due(h.Store, evening, "steve", null, null));
    }

    [Fact]
    public void All_day_reminders_can_be_on_the_day_and_bad_ones_are_refused()
    {
        using var h = new Household(work: false);
        h.Add("Spirit day", ["mia"], Household.Monday.AddDays(2), Household.Monday.AddDays(3), e => { e.AllDay = true; e.Busy = false; e.RemindMinutes = [-480, 300]; });
        Assert.Equal("Spirit day tomorrow", Notifications.Reminders(h.Store, Household.Monday.AddDays(1).AddHours(19), "anna").Single().Title);
        Assert.Equal("Spirit day today", Notifications.Reminders(h.Store, Household.Monday.AddDays(2).AddHours(8), "anna").Single().Title);

        Assert.Throws<StoreException>(() => h.Add("Late", ["anna"], Household.Monday.AddHours(10), Household.Monday.AddHours(11), e => e.RemindMinutes = [-5]));
        Assert.Throws<StoreException>(() => h.Add("Far", ["anna"], Household.Monday.AddHours(10), Household.Monday.AddHours(11), e => e.RemindMinutes = [30000]));
        Assert.Contains("BEGIN:VALARM", IcsWriter.Write(h.Store));
        Assert.Contains("TRIGGER:PT480M", IcsWriter.Write(h.Store));
    }

    [Fact]
    public void Subscription_feed_puts_who_is_in_each_event_in_its_title()
    {
        using var h = new Household(work: false);
        var day = new DateTime(2026, 11, 23);
        h.Add("Dentist", ["mia"], day.AddHours(16), day.AddHours(17));
        h.Add("Soccer", ["leo", "steve"], day.AddHours(18), day.AddHours(19));
        h.Add("Family dinner", ["steve", "anna", "mia", "leo"], day.AddHours(19), day.AddHours(20));
        h.Add("Zoo", h.Store.Members.Select(m => m.Id).ToArray(), day.AddHours(10), day.AddHours(12));

        var feed = IcsWriter.Write(h.Store, TimeSpan.FromMinutes(15), whoInTitle: true);
        Assert.Contains("SUMMARY:Dentist (Mia)", feed);
        Assert.Contains("SUMMARY:Soccer (Leo\\, Steve)", feed);
        Assert.Contains("SUMMARY:Family dinner (Everyone)", feed);
        Assert.Contains("SUMMARY:Zoo (Everyone\\, Grandma)", feed);
        Assert.Contains("REFRESH-INTERVAL;VALUE=DURATION:PT15M", feed);
        // The export keeps the plain titles.
        Assert.Contains("SUMMARY:Dentist\r\n", IcsWriter.Write(h.Store));
    }

    [Fact]
    public void Subscription_feed_leaves_out_repeating_supervised_events_and_those_set_off_it()
    {
        using var h = new Household(work: false);
        h.School();
        h.Add("Swim lesson", ["mia"], Household.Monday.AddHours(17), Household.Monday.AddHours(18), e => e.Supervised = true);
        h.Add("Piano", ["leo"], Household.Monday.AddHours(16), Household.Monday.AddHours(17), e => e.Recurrence = "FREQ=WEEKLY;BYDAY=MO");

        h.Add("Surprise party planning", ["anna"], Household.Monday.AddHours(20), Household.Monday.AddHours(21), e => e.InFeed = false);
        h.Add("Choir", ["mia"], Household.Monday.AddHours(18), Household.Monday.AddHours(19), e => { e.Supervised = true; e.Recurrence = "FREQ=WEEKLY;BYDAY=MO"; e.InFeed = true; });

        var feed = IcsWriter.Write(h.Store, TimeSpan.FromMinutes(15), whoInTitle: true, feedOnly: true, appUrl: "https://home.example/");
        Assert.Contains("URL;VALUE=URI:https://home.example/#event=", feed);
        Assert.Contains("Edit in Homebase: https://home.example/#event=", feed);
        Assert.DoesNotContain("SUMMARY:School", feed);
        Assert.DoesNotContain("SUMMARY:Surprise party", feed);
        Assert.Contains("SUMMARY:Swim lesson", feed);
        Assert.Contains("SUMMARY:Piano", feed);
        Assert.Contains("SUMMARY:Choir", feed);
        Assert.Contains("SUMMARY:School", IcsWriter.Write(h.Store));
    }

    [Fact]
    public void Problems_feed_lists_open_care_gaps_until_they_are_covered()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22), e => e.PlaceId = "downtown");

        var feed = IcsWriter.WriteProblems(h.Store, h.Clock.Now, TimeSpan.FromMinutes(15));
        Assert.Contains("SUMMARY:⚠ Care gap: ", feed);
        Assert.Contains("X-WR-CALNAME:", feed);
        Assert.Equal(1, feed.Split("BEGIN:VEVENT").Length - 1);

        h.Add("Grandma has the kids", ["grandma", "mia", "leo"], sat.AddHours(18).AddMinutes(30), sat.AddHours(22).AddMinutes(30), e => e.Kind = EventKind.Care);
        Assert.DoesNotContain("BEGIN:VEVENT", IcsWriter.WriteProblems(h.Store, h.Clock.Now));
        Assert.Empty(IcsWriter.Gaps(h.Store, h.Clock.Now).Gaps);
    }

    [Fact]
    public void Gaps_report_for_the_widget_names_who_and_how_far_it_looked()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22), e => e.PlaceId = "downtown");
        var report = IcsWriter.Gaps(h.Store, h.Clock.Now);
        var gap = Assert.Single(report.Gaps);
        Assert.Equal("care_gap", gap.Kind);
        Assert.StartsWith("Care gap: ", gap.Title);
        Assert.Equal(h.Clock.Now.Date + IcsWriter.ProblemsAhead, report.Through);
    }

    [Fact]
    public void Morning_summary_counts_gaps_coming_up()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22), e => e.PlaceId = "downtown");
        var notice = Notifications.Morning(h.Store, Household.Monday, null);
        Assert.Contains("1 gap in the next 7 days", notice.Body);
        Assert.False(notice.Silent);
    }

    [Fact]
    public void Proposals_carry_card_pointers_and_follow_ups()
    {
        using var h = new Household(work: false);
        var ids = h.Call("propose_events", """
            {"events":[
              {"title":"Dentist","members":["leo"],"start":"2026-12-03T16:00","pointers":["End time? Guessed 1 hour"]},
              {"title":"Swim","members":["leo"],"start":"2026-12-04T16:00"}],
             "pointers":["Who drives?"," ",""],"after_accept":["Make it weekly","Add a reminder","Add a packing list","One too many"]}
            """)["proposals"]!.AsArray().Select(p => p!["proposal_id"]!.ToString()).ToList();
        var dentist = h.Store.GetProposal(ids[0])!;
        var swim = h.Store.GetProposal(ids[1])!;
        Assert.Equal(["End time? Guessed 1 hour"], dentist.Pointers); // its own beat the call's
        Assert.Equal(["Who drives?"], swim.Pointers);
        Assert.Equal(["Make it weekly", "Add a reminder", "Add a packing list"], swim.AfterAccept);

        // Every propose_* tool takes them.
        var note = h.Call("propose_note", """{"text":"Soccer is at the north field","after_accept":["Add the season"]}""")["proposals"]![0]!;
        Assert.Equal(["Add the season"], h.Store.GetProposal(note["proposal_id"]!.ToString())!.AfterAccept);
    }

    [Fact]
    public void A_follow_up_question_stays_on_the_event_until_cleared()
    {
        using var h = new Household(work: false);
        var result = h.Call("propose_events", """
            {"events":[{"title":"Dentist","members":["leo"],"start":"2026-12-03T16:00","end":"2026-12-03T17:00","follow_up":" What time does it end? "}]}
            """);
        h.Proposals.Review([result["proposals"]![0]!["proposal_id"]!.ToString()], []);
        var e = Assert.Single(h.Store.Events);
        Assert.Equal("What time does it end?", e.FollowUp);
        Assert.Equal("What time does it end?", h.Call("get_event", $$$"""{"event_id":"{{{e.Id}}}"}""")["follow_up"]!.ToString());

        var update = h.Call("propose_update", $$$"""{"event_id":"{{{e.Id}}}","changes":{"end":"2026-12-03T16:45","follow_up":null}}""");
        h.Proposals.Review([update["proposals"]![0]!["proposal_id"]!.ToString()], []);
        Assert.Null(h.Store.GetEvent(e.Id)!.FollowUp);
        Assert.Null(h.Call("get_event", $$$"""{"event_id":"{{{e.Id}}}"}""")["follow_up"]);
    }

    [Fact]
    public void Auto_mode_applies_proposals_and_revert_undoes_them()
    {
        using var h = new Household();
        h.Proposals.AutoApply = true;
        var made = h.Call("propose_events", """{"events":[{"title":"Swim","members":["Mia"],"start":"2026-11-23T16:00","duration_minutes":60}]}""")["proposals"]![0]!;
        Assert.Equal("applied", made["status"]!.ToString());
        var eventId = made["result_id"]!.ToString();
        Assert.NotNull(h.Store.GetEvent(eventId));

        h.Proposals.Revert(made["proposal_id"]!.ToString(), Actor.User);
        Assert.Null(h.Store.GetEvent(eventId));
        Assert.Equal(ProposalStatus.Reverted, h.Store.GetProposal(made["proposal_id"]!.ToString())!.Status);
        Assert.Throws<StoreException>(() => h.Proposals.Revert(made["proposal_id"]!.ToString(), Actor.User));
    }

    [Fact]
    public void Reverting_a_one_off_change_to_a_series_restores_the_series()
    {
        using var h = new Household();
        var school = h.School();
        var before = h.Store.Events.Count;
        h.Proposals.AutoApply = true;
        var occ = h.Store.Occurrences(Household.Monday.AddDays(1), Household.Monday.AddDays(2)).Single(o => o.EventId == school.Id);
        var made = h.Call("propose_update", $$$"""{"event_id":"{{{occ.OccurrenceId}}}","scope":"occurrence","changes":{"notes":"Early pick-up"}}""")["proposals"]![0]!;
        Assert.Equal("applied", made["status"]!.ToString());
        Assert.Equal(before + 1, h.Store.Events.Count); // the exception for that day

        h.Proposals.Revert(made["proposal_id"]!.ToString(), Actor.User);
        Assert.Equal(before, h.Store.Events.Count);
        Assert.Empty(h.Store.GetEvent(school.Id)!.ExDates);
    }

    [Fact]
    public void Auto_mode_still_asks_about_care_plans()
    {
        using var h = new Household(work: false);
        h.Proposals.AutoApply = true;
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22));
        var p = h.Call("propose_care_plan", """
            {"gap":{"children":["mia","leo"],"start":"2026-11-21T19:00","end":"2026-11-21T22:00"},
             "plan":{"type":"care_event","event":{"title":"Grandma babysits","members":["grandma","mia","leo"]}}}
            """)["proposals"]![0]!;
        Assert.Equal("pending", p["status"]!.ToString());
        Assert.DoesNotContain(h.Store.Events, e => e.Title == "Grandma babysits");
    }

    [Fact]
    public void Auto_mode_applies_a_care_plan_the_user_spelled_out()
    {
        using var h = new Household(work: false);
        h.Proposals.AutoApply = true;
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22));
        var p = h.Call("propose_care_plan", """
            {"gap":{"children":["mia","leo"],"start":"2026-11-21T19:00","end":"2026-11-21T22:00"},
             "plan":{"type":"care_event","event":{"title":"Grandma babysits","members":["grandma","mia","leo"]}},
             "user_specified":true}
            """)["proposals"]![0]!;
        Assert.Equal("applied", p["status"]!.ToString());
        Assert.Contains(h.Store.Events, e => e.Title == "Grandma babysits");

        h.Proposals.Revert(p["proposal_id"]!.ToString(), Actor.User);
        Assert.DoesNotContain(h.Store.Events, e => e.Title == "Grandma babysits");
    }

    [Fact]
    public void User_specified_care_plan_still_waits_outside_auto_mode()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22));
        var p = h.Call("propose_care_plan", """
            {"gap":{"children":["mia","leo"],"start":"2026-11-21T19:00","end":"2026-11-21T22:00"},
             "plan":{"type":"care_event","event":{"title":"Grandma babysits","members":["grandma","mia","leo"]}},
             "user_specified":true}
            """)["proposals"]![0]!;
        Assert.Equal("pending", p["status"]!.ToString());
    }

    [Fact]
    public void Care_plan_fixes_the_gap()
    {
        using var h = new Household(work: false);
        var sat = new DateTime(2026, 11, 21);
        h.Add("Work dinner", ["steve", "anna"], sat.AddHours(19), sat.AddHours(22));
        var result = h.Call("propose_care_plan", """
            {"gap":{"children":["mia","leo"],"start":"2026-11-21T19:00","end":"2026-11-21T22:00"},
             "plan":{"type":"care_event","event":{"title":"Grandma babysits","members":["grandma","mia","leo"]}}}
            """);
        var p = result["proposals"]![0]!;
        Assert.True(p["care_plan"]!.GetValue<bool>());
        Assert.Null(p["new_problems"]);
        Assert.Equal("care_gap", p["fixes"]![0]!["kind"]!.ToString());
    }

    [Fact]
    public void Trusted_note_edits_are_auto_accepted()
    {
        using var h = new Household();
        var e = h.Add("Dentist", ["leo"], Household.Monday.AddDays(2).AddHours(16), Household.Monday.AddDays(2).AddHours(17));
        var pending = h.Call("propose_update", $$$"""{"event_id":"{{{e.Id}}}","changes":{"notes":"Bring insurance card"}}""");
        Assert.Equal("pending", pending["proposals"]![0]!["status"]!.ToString());

        var s = h.Store.Settings;
        s.TrustedActions = ["event_notes", "event_important"];
        h.Store.SaveSettings(s, Actor.User);
        var auto = h.Call("propose_update", $$$"""{"event_id":"{{{e.Id}}}","changes":{"important":true}}""");
        Assert.Equal("auto_accepted", auto["proposals"]![0]!["status"]!.ToString());
        Assert.True(h.Store.GetEvent(e.Id)!.Important);

        var notTrusted = h.Call("propose_update", $$$"""{"event_id":"{{{e.Id}}}","changes":{"notes":"x","start":"2026-11-18T15:00"}}""");
        Assert.Equal("pending", notTrusted["proposals"]![0]!["status"]!.ToString());
    }

    [Fact]
    public void Proposals_expire_when_their_event_starts_or_after_14_days()
    {
        using var h = new Household();
        h.Call("propose_events", """{"events":[{"title":"Soon","members":["mia"],"start":"2026-11-16T09:00"}]}""");
        h.Call("propose_events", """{"events":[{"title":"Later","members":["mia"],"start":"2027-03-01T09:00"}]}""");
        h.Call("propose_note", """{"text":"Soccer is always at the north field"}""");
        h.Clock.Now = new DateTime(2026, 11, 16, 10, 0, 0);
        Assert.Equal(["Soon"], h.Proposals.List(ProposalStatus.Expired).Select(p => p.Draft!.Title));
        h.Clock.Now = new DateTime(2026, 12, 1, 8, 0, 0);
        Assert.Equal(3, h.Proposals.List(ProposalStatus.Expired).Count);
        Assert.Empty(h.Proposals.List(ProposalStatus.Pending));
    }

    [Fact]
    public void All_day_proposals_last_until_their_day_ends()
    {
        using var h = new Household();
        h.Clock.Now = new DateTime(2026, 11, 17, 7, 0, 0);
        h.Call("propose_events", """{"events":[{"title":"Field trip","members":["mia"],"start":"2026-11-17","all_day":true,"busy":true}]}""");
        h.Call("propose_holiday", """{"name":"Teacher work day","start":"2026-11-17","not_off":["Steve","Mom"]}""");
        h.Call("propose_holiday", """{"name":"Steve PTO","start":"2026-11-17","start_time":"13:00","end_time":"17:00","only_off":["Dad"]}""");
        // Today's all-day event and holiday can still be accepted; the afternoon off until it starts.
        Assert.Equal(3, h.Proposals.List(ProposalStatus.Pending).Count);
        h.Clock.Now = new DateTime(2026, 11, 17, 13, 0, 0);
        Assert.Equal(2, h.Proposals.List(ProposalStatus.Pending).Count);
        h.Clock.Now = new DateTime(2026, 11, 18, 0, 0, 0);
        Assert.Empty(h.Proposals.List(ProposalStatus.Pending));
        Assert.Contains(h.Proposals.List(ProposalStatus.Expired), p => p.Reason == "its day has passed");
    }

    [Fact]
    public void Members_are_proposed_before_their_events()
    {
        using var h = new Household();
        var bad = Assert.Throws<StoreException>(() => h.Call("propose_events", """{"events":[{"title":"Babysit","members":["Sara"],"start":"2026-11-21T19:00"}]}"""));
        Assert.Contains("propose_member", bad.Message);
        Assert.Throws<StoreException>(() => h.Call("propose_member", """{"name":"Sara"}"""));
        var r = h.Call("propose_member", """{"name":"Sara","role":"caregiver","can_drive":true}""");
        h.Proposals.Review([r["proposals"]![0]!["proposal_id"]!.ToString()], []);
        Assert.NotNull(h.Store.GetMember("sara"));
        h.Call("propose_events", """{"events":[{"title":"Babysit","members":["Sara","leo"],"kind":"care","start":"2026-11-21T19:00"}]}""");
    }

    [Fact]
    public void No_school_day_as_a_cancelled_occurrence()
    {
        using var h = new Household();
        var school = h.School();
        var r = h.Call("propose_delete", $$"""{"event_ids":["{{school.Id}}@20261127T0830"]}""");
        var p = r["proposals"]![0]!;
        Assert.Contains("care_gap", p["new_problems"]!.AsArray().Select(x => x!["kind"]!.ToString()));
        h.Proposals.Review([p["proposal_id"]!.ToString()], []);
        Assert.Equal(4, h.Store.Occurrences(new DateTime(2026, 11, 23), new DateTime(2026, 11, 28)).Count);
    }
}

public class ToolTests
{
    [Fact]
    public void Context_and_reads_return_json()
    {
        using var h = new Household();
        h.School();
        h.Store.AppendNote("Soccer is always at the north field", Actor.User);
        var ctx = h.Call("get_context");
        Assert.Equal(5, ctx["members"]!.AsArray().Count);
        Assert.Contains("north field", ctx["notes"]!.ToString());
        var events = h.Call("list_events", """{"from":"2026-11-16","to":"2026-11-20","members":["Leo"]}""");
        Assert.Equal(5, events["count"]!.GetValue<int>());
        Assert.NotNull(events["events"]![0]!["leave_by"]);
        var gaps = h.Call("find_care_gaps", """{"from":"2026-11-16","to":"2026-11-16"}""");
        Assert.Equal(1, gaps["count"]!.GetValue<int>());
        var coverage = h.Call("get_coverage", """{"from":"2026-11-16T14:00","to":"2026-11-16T18:00","children":["leo"]}""");
        Assert.Equal(3, coverage["segments"]!.AsArray().Count);
        var changes = h.Call("list_changes", """{"actor":"user","limit":3}""");
        Assert.Equal(3, changes["changes"]!.AsArray().Count);
        var free = h.Call("find_free_time", """{"members":["steve","mia"],"from":"2026-11-16","to":"2026-11-16","min_duration":60}""");
        Assert.Single(free["slots"]!.AsArray());
    }

    [Fact]
    public void Times_with_offsets_are_converted_to_household_time()
    {
        using var h = new Household();
        var s = h.Store.Settings;
        s.TimeZone = "Eastern Standard Time";
        h.Store.SaveSettings(s, Actor.User);
        var r = h.Call("check_draft", """{"events":[{"title":"Call","members":["steve"],"start":"2026-11-21T15:00:00Z","duration_minutes":30}]}""");
        Assert.True(r["ok"]!.GetValue<bool>());
        var e = new DraftReader(h.Store).ReadEvent(JsonNode.Parse("""{"title":"Call","members":["steve"],"start":"2026-11-21T15:00:00Z"}""")!.AsObject());
        Assert.Equal(new DateTime(2026, 11, 21, 10, 0, 0), e.Start);
    }

    [Fact]
    public void Context_lists_upcoming_one_off_events()
    {
        using var h = new Household();
        h.School();
        var dec10 = new DateTime(2026, 12, 10);
        h.Add("Rockettes in NYC", ["anna", "grandma"], dec10, dec10.AddDays(1), e => { e.AllDay = true; e.Address = "Radio City Music Hall"; });
        h.Add("Dentist", ["mia"], Household.Monday.AddDays(3).AddHours(10), Household.Monday.AddDays(3).AddHours(11));
        h.Add("Far off", ["mia"], Household.Monday.AddDays(200), Household.Monday.AddDays(200).AddHours(1));
        var events = h.Call("get_context")["upcoming_events"]!["events"]!.AsArray();
        Assert.Equal(["Dentist", "Rockettes in NYC"], events.Select(e => e!["title"]!.ToString()));
        var show = events[1]!;
        Assert.Equal("2026-12-10", show["start"]!.ToString());
        Assert.True(show["all_day"]!.GetValue<bool>());
        Assert.Null(show["busy"]);
        Assert.Equal("Radio City Music Hall", show["location"]!.ToString());

        var school = Assert.Single(h.Call("get_context")["repeating_events"]!.AsArray())!;
        Assert.Equal("School", school["title"]!.ToString());
        Assert.Equal("08:30-15:00", school["time"]!.ToString());
        Assert.Equal("Lincoln Elementary", school["location"]!.ToString());
        Assert.True(school["supervised"]!.GetValue<bool>());
        Assert.StartsWith("FREQ=WEEKLY;BYDAY=MO,TU,WE,TH,FR", school["repeats"]!.ToString());
    }

    [Fact]
    public void Ui_tools_raise_commands()
    {
        using var h = new Household();
        string? seen = null;
        h.Tools.UiCommand += (type, _) => seen = type;
        h.Call("show_date", """{"date":"2026-12-24"}""");
        Assert.Equal("show_date", seen);
    }
}
