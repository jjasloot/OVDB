#nullable disable
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol;
using Moq;
using OV_DB.Hubs;
using OV_DB.Mcp;
using OV_DB.Mcp.Tools;
using OV_DB.Services;
using OVDB_database.Database;
using OVDB_database.Models;
using static OV_DB.Tests.McpTestData;

namespace OV_DB.Tests;

public class McpJourneyTests
{
    private static async Task<JourneyResult> JourneyAsync(string date = null, int[] tripIds = null, int userId = Me)
    {
        var context = await SeedAsync();
        var tools = await TripToolsAsync(context);
        return await tools.GetJourney(As(userId), date, tripIds);
    }

    [Fact]
    public async Task ADayComesOutInTheOrderItWasRidden_WithTheTransfersBetween()
    {
        var journey = await JourneyAsync("2025-05-03");

        Assert.Equal("2025-05-03", journey.Date);
        Assert.Equal([1, 3, 4], journey.Legs.Select(l => l.TripId));
        Assert.Equal([1, 2, 3], journey.Legs.Select(l => l.Leg));

        // Utrecht–Arnhem arrives 09:38, Arnhem–Zutphen leaves 09:51, Zutphen–Winterswijk leaves 10:31 after a 10:20 arrival.
        Assert.Null(journey.Legs[0].ConnectsAt);
        Assert.Equal("Arnhem Centraal", journey.Legs[1].ConnectsAt);
        Assert.Equal(13, journey.Legs[1].TransferMin);
        Assert.Equal("Zutphen", journey.Legs[2].ConnectsAt);
        Assert.Equal(11, journey.Legs[2].TransferMin);

        Assert.Equal(3, journey.Summary.Legs);
        Assert.Equal(131, journey.Summary.Km);
        Assert.Equal("2025-05-03T09:02", journey.Summary.FirstDeparture);
        Assert.Equal("2025-05-03T11:15", journey.Summary.LastArrival);
        Assert.Equal(24, journey.Summary.TransferMin);
    }

    [Fact]
    public async Task ADayWithoutTripsIsAnAnswer_NotAnError()
    {
        var journey = await JourneyAsync("2025-05-05");

        Assert.Empty(journey.Legs);
        Assert.Contains("No trips on this day", journey.Note);
    }

    [Fact]
    public async Task TripsWithoutTimesGoLast_AndAreNotGivenATransferTime()
    {
        // Trip 2 (2024) and trip 5 (2023) have no times; trip 6 has.
        var journey = await JourneyAsync(tripIds: [2, 6, 5]);

        Assert.Equal([6, 5, 2], journey.Legs.Select(l => l.TripId));
        Assert.All(journey.Legs, leg => Assert.Null(leg.TransferMin));
        Assert.Equal(2, journey.Summary.LegsWithoutTimes);
        // By id there is no single day, so each leg says its own.
        Assert.Null(journey.Date);
        Assert.Equal("2025-06-14", journey.Legs[0].Date);
    }

    [Fact]
    public async Task ARouteRiddenTheOtherWayStillConnects()
    {
        // The tram route's ends are "Utrecht Centraal – P+R Science Park"; the train's are
        // "Utrecht Centraal – Arnhem Centraal". Whichever way each was ridden, they share Utrecht.
        var journey = await JourneyAsync(tripIds: [7, 1]);

        Assert.Equal("Utrecht Centraal", journey.Legs.Single(l => l.Leg == 2).ConnectsAt);
    }

    [Fact]
    public async Task SomeoneElsesTripIsReportedAsUnknown_NotShown()
    {
        var journey = await JourneyAsync(tripIds: [1, 90, 424242]);

        Assert.Equal([1], journey.Legs.Select(l => l.TripId));
        Assert.Equal([90, 424242], journey.UnknownTripIds);
    }

    [Fact]
    public async Task ItTakesADateOrTrips_NotBothAndNotNeither()
    {
        await Assert.ThrowsAsync<McpException>(() => JourneyAsync());
        await Assert.ThrowsAsync<McpException>(() => JourneyAsync("2025-05-03", [1]));
        await Assert.ThrowsAsync<McpException>(() => JourneyAsync("yesterday"));
        await Assert.ThrowsAsync<McpException>(() => JourneyAsync(tripIds: Enumerable.Range(1, TripTools.MaxJourneyTrips + 1).ToArray()));
    }
}

public class McpAchievementTests
{
    private static async Task<(AchievementTools Tools, OVDBDatabaseContext Context)> SetUpAsync(string visibility)
    {
        var context = await SeedAsync();
        var features = new FeatureService(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string> { ["Features:Achievements"] = visibility })
            .Build());
        return (new AchievementTools(context, new AchievementService(context), features, Lookups(context)), context);
    }

    [Fact]
    public async Task AchievementsAreNamedAsTheAppNamesThem_WithTheNextTierToAimFor()
    {
        var (tools, _) = await SetUpAsync("On");

        var result = await tools.GetAchievements(As(Me));

        Assert.Equal("Kaart", result.Map);
        var distance = result.Families.Single(f => f.Key == "DISTANCE");
        Assert.Equal("Distance travelled", distance.Name);
        Assert.Equal("Total kilometres across every trip", distance.Description);
        Assert.Equal("km", distance.Unit);
        Assert.Equal(343.4, distance.Value);
        Assert.Equal(1000, distance.Next.Threshold);
        Assert.Equal(656.6, distance.Next.ToGo);
        Assert.Equal(34, distance.Next.ProgressPercent);
        Assert.Null(distance.Reached);
    }

    [Fact]
    public async Task EveryFamilyHasANameAModelCanRead()
    {
        // The names live in the frontend's translations, which are embedded in the backend. A new
        // achievement without a translation would come out as its bare key; this notices.
        var (tools, context) = await SetUpAsync("On");

        var english = await tools.GetAchievements(As(Me));
        (await context.Users.FindAsync(Me)).PreferredLanguage = OVDB_database.Enums.PreferredLanguage.Dutch;
        await context.SaveChangesAsync();
        var (dutchTools, _) = (new AchievementTools(context, new AchievementService(context),
            new FeatureService(new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string> { ["Features:Achievements"] = "On" }).Build()),
            Lookups(context)), 0);
        var dutch = await dutchTools.GetAchievements(As(Me));

        Assert.NotEmpty(english.Families);
        Assert.All(english.Families.Concat(dutch.Families), family =>
        {
            Assert.False(string.IsNullOrWhiteSpace(family.Name));
            Assert.False(string.IsNullOrWhiteSpace(family.Description), $"{family.Key} has no description");
        });
        Assert.NotNull(AchievementTexts.Family("DISTANCE", dutch: false));
        Assert.Null(AchievementTexts.Family("NOT_AN_ACHIEVEMENT", dutch: false));
        Assert.Equal("Afgelegde afstand", dutch.Families.Single(f => f.Key == "DISTANCE").Name);
    }

    [Fact]
    public async Task AnotherMapOfTheUsersCanBeAsked_ButNotSomeoneElses()
    {
        var (tools, _) = await SetUpAsync("On");

        var trams = await tools.GetAchievements(As(Me), TramMap);

        Assert.Equal("Trams", trams.Map);
        Assert.Equal(2, trams.Families.Single(f => f.Key == "TRIPS").Value);
        await Assert.ThrowsAsync<McpException>(() => tools.GetAchievements(As(Me), TheirMap));
    }

    [Theory]
    [InlineData("On", Me, true)]
    [InlineData("On", Someone, true)]
    [InlineData("Admin", Me, true)]        // Me is an administrator in the app
    [InlineData("Admin", Someone, false)]
    [InlineData("Off", Me, false)]
    public async Task TheFeatureSwitchIsHonoured_FromTheAccountNotTheToken(string visibility, int userId, bool allowed)
    {
        var (tools, _) = await SetUpAsync(visibility);

        // The principal an MCP token produces never carries the admin claim, exactly like this one.
        var call = () => tools.GetAchievements(As(userId));

        if (allowed)
        {
            Assert.NotNull(await call());
        }
        else
        {
            await Assert.ThrowsAsync<McpException>(call);
        }
    }
}

public class McpTraewellingInboxTests
{
    private const string CheckInJson = """
        {
            "id": 123456,
            "uuid": "1671deca-ce69-448d-967e-83911020a66a",
            "body": "Window seat",
            "createdAt": "2026-08-01T10:00:00+02:00",
            "checkin": {
                "category": "regional",
                "number": "RE 1234",
                "lineName": "RE 5",
                "distance": 52000,
                "duration": 45,
                "operator": { "id": 1, "name": "DB Regio AG Nord" },
                "origin": {
                    "station": { "id": 4711, "name": "Karlsruhe Hbf", "latitude": 48.993207, "longitude": 8.400977 },
                    "departurePlanned": "2026-08-01T10:05:00+02:00",
                    "departureReal": "2026-08-01T10:12:00+02:00"
                },
                "destination": {
                    "station": { "id": 4712, "name": "Stuttgart Hbf", "latitude": 48.784084, "longitude": 9.181635 },
                    "arrivalPlanned": "2026-08-01T10:50:00+02:00",
                    "arrivalReal": "2026-08-01T10:50:00+02:00"
                }
            }
        }
        """;

    /// <summary>
    /// The real service over the seeded data, with a Träwelling API client that fails the test if
    /// it is touched at all: reading the inbox through MCP must never act on the user's account.
    /// </summary>
    private static async Task<(TraewellingTools Tools, OVDBDatabaseContext Context)> SetUpAsync(bool connected = true)
    {
        var context = await SeedAsync();
        var me = await context.Users.FindAsync(Me);
        if (connected)
        {
            me.TrawellingAccessToken = "token";
            me.TrawellingUsername = "gertrud";
            me.TrawellingLastSweepAt = new DateTime(2026, 8, 2, 6, 30, 0, DateTimeKind.Utc);
        }
        await context.SaveChangesAsync();

        var service = new TrawellingService(
            new Mock<ITraewellingApiClient>(MockBehavior.Strict).Object,
            new TraewellingTripMapper(new TimezoneService(), NullLogger<TraewellingTripMapper>.Instance),
            new TimezoneService(),
            context,
            NullLogger<TrawellingService>.Instance,
            new MemoryCache(new MemoryCacheOptions()),
            new Mock<IHubContext<TraewellingHub>>().Object);
        return (new TraewellingTools(context, service, Lookups(context)), context);
    }

    private static TrawellingInboxStatus Row(int userId, int statusId, TrawellingInboxState state, string payload = CheckInJson, string departure = "2026-08-01T08:12:00") => new()
    {
        UserId = userId,
        TrawellingStatusId = statusId,
        PayloadJson = payload,
        State = state,
        DepartureAt = DateTime.Parse(departure, System.Globalization.CultureInfo.InvariantCulture),
        ReceivedAt = new DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc),
        LastEventAt = new DateTime(2026, 8, 1, 9, 0, 0, DateTimeKind.Utc)
    };

    [Fact]
    public async Task UnimportedCheckInsComeFromWhatIsStored_InStationLocalTime()
    {
        var (tools, context) = await SetUpAsync();
        context.TrawellingInboxStatuses.Add(Row(Me, 123456, TrawellingInboxState.Pending));
        context.TrawellingInboxStatuses.Add(Row(Someone, 999, TrawellingInboxState.Pending));
        await context.SaveChangesAsync();

        var result = await tools.TraewellingInbox(As(Me), "unimported");

        Assert.True(result.Connected);
        Assert.Equal("gertrud", result.Username);
        Assert.Equal("2026-08-02T06:30Z", result.LastSyncUtc);
        Assert.Equal(1, result.Total);
        var checkIn = Assert.Single(result.Unimported);
        Assert.Equal("RE 5", checkIn.Line);
        Assert.Equal("Karlsruhe Hbf", checkIn.From);
        Assert.Equal("Stuttgart Hbf", checkIn.To);
        // 10:12 at the station (+02:00), not the 08:12 UTC it was sent as; the timetable said 10:05.
        Assert.Equal("2026-08-01T10:12", checkIn.Departure);
        Assert.Equal("2026-08-01T10:05", checkIn.DepartureScheduled);
        Assert.Equal("2026-08-01T10:50", checkIn.Arrival);
        Assert.Null(checkIn.ArrivalScheduled);   // on time: nothing to add
        Assert.Equal(52, checkIn.Km);
        Assert.Equal(45, checkIn.Minutes);
        Assert.Equal("Window seat", checkIn.Note);
        Assert.StartsWith("https://ovdb.example/", result.Link);
    }

    [Fact]
    public async Task ACheckInsStopsAreTiedToOvdbStationsByWhereTheyAre()
    {
        var (tools, context) = await SetUpAsync();
        // Arnhem where OVDB has it; Utrecht Centraal about 450 m off but with the same name; and a
        // stop 200 m from Zutphen under another name. Karlsruhe has no OVDB station at all.
        var nearby = CheckInJson
            .Replace("\"Karlsruhe Hbf\", \"latitude\": 48.993207, \"longitude\": 8.400977", "\"Arnhem Centraal\", \"latitude\": 51.985, \"longitude\": 5.899")
            .Replace("\"Stuttgart Hbf\", \"latitude\": 48.784084, \"longitude\": 9.181635", "\"Utrecht Centraal\", \"latitude\": 52.093, \"longitude\": 5.110");
        var renamed = CheckInJson
            .Replace("\"Karlsruhe Hbf\", \"latitude\": 48.993207, \"longitude\": 8.400977", "\"Zutphen, Busstation\", \"latitude\": 52.1465, \"longitude\": 6.1955");
        context.TrawellingInboxStatuses.AddRange(
            Row(Me, 1, TrawellingInboxState.Pending, nearby, "2026-08-01T08:00:00"),
            Row(Me, 2, TrawellingInboxState.Pending, renamed, "2026-07-01T08:00:00"),
            Row(Me, 3, TrawellingInboxState.Pending, CheckInJson, "2026-06-01T08:00:00"));
        await context.SaveChangesAsync();

        var result = await tools.TraewellingInbox(As(Me), "unimported");

        Assert.Equal((Arnhem, 5), (result.Unimported[0].FromStationId, result.Unimported[0].ToStationId));
        Assert.Equal(Zutphen, result.Unimported[1].FromStationId);
        Assert.Null(result.Unimported[1].ToStationId);
        Assert.Equal((null, null), (result.Unimported[2].FromStationId, result.Unimported[2].ToStationId));
    }

    [Fact]
    public async Task CheckInsOfSeveralDaysAreAskedForWithFromAndTo()
    {
        var (tools, context) = await SetUpAsync();
        // The check-in departs 10:12 local on the day of its row; rows on 30 Jul, 1 Aug and 3 Aug.
        string Payload(string day) => CheckInJson.Replace("2026-08-01", day);
        context.TrawellingInboxStatuses.AddRange(
            Row(Me, 1, TrawellingInboxState.Pending, Payload("2026-07-30"), "2026-07-30T08:12:00"),
            Row(Me, 2, TrawellingInboxState.Pending, Payload("2026-08-01"), "2026-08-01T08:12:00"),
            Row(Me, 3, TrawellingInboxState.Pending, Payload("2026-08-03"), "2026-08-03T08:12:00"));
        await context.SaveChangesAsync();

        var week = await tools.TraewellingInbox(As(Me), "unimported", from: "2026-07-31", to: "2026-08-03");
        var since = await tools.TraewellingInbox(As(Me), "unimported", from: "2026-08-01");
        var both = await Assert.ThrowsAsync<ModelContextProtocol.McpException>(() => tools.TraewellingInbox(As(Me), "unimported", date: "2026-08-01", from: "2026-07-31"));

        Assert.Equal(["2026-08-03", "2026-08-01"], week.Unimported.Select(c => c.Date));
        Assert.Equal(2, since.Total);
        Assert.Contains("not both", both.Message);
    }

    [Fact]
    public async Task TheNewestCheckInsComeFirst_AndTheTotalSurvivesTheLimit()
    {
        var (tools, context) = await SetUpAsync();
        context.TrawellingInboxStatuses.AddRange(
            Row(Me, 1, TrawellingInboxState.Pending, departure: "2026-07-01T08:00:00"),
            Row(Me, 2, TrawellingInboxState.Pending, departure: "2026-08-01T08:00:00"),
            Row(Me, 3, TrawellingInboxState.Pending, departure: "2026-06-01T08:00:00"));
        await context.SaveChangesAsync();

        var result = await tools.TraewellingInbox(As(Me), "unimported", limit: 2);

        Assert.Equal(3, result.Total);
        Assert.Equal(["2", "1"], result.Unimported.Select(c => c.StatusId));
        Assert.Contains("Showing the newest 2 of 3", result.Note);
    }

    [Fact]
    public async Task AStoredCheckInThatCannotBeReadIsCounted_NotFetchedAgainAndNotChanged()
    {
        // The app's own list would refetch this row from Träwelling and rewrite it. The strict API
        // mock makes any such call fail this test.
        var (tools, context) = await SetUpAsync();
        context.TrawellingInboxStatuses.Add(Row(Me, 5, TrawellingInboxState.Pending, payload: "{}"));
        await context.SaveChangesAsync();

        var result = await tools.TraewellingInbox(As(Me), "unimported");

        Assert.Empty(result.Unimported);
        Assert.Equal(1, result.Total);
        Assert.Contains("1 stored check-in", result.Note);
        Assert.Equal("{}", (await context.TrawellingInboxStatuses.AsNoTracking().SingleAsync()).PayloadJson);
    }

    [Fact]
    public async Task AConflictNamesTheTripAndWhatTraewellingSaysNow()
    {
        var (tools, context) = await SetUpAsync();
        // Trip 3 (Arnhem–Zutphen, 09:51–10:20) was imported from status 111.
        context.TrawellingInboxStatuses.Add(Row(Me, 111, TrawellingInboxState.ChangedAfterImport));
        context.TrawellingInboxStatuses.Add(Row(Me, 222, TrawellingInboxState.DeletedUpstream));
        await context.SaveChangesAsync();

        var result = await tools.TraewellingInbox(As(Me), "conflicts");

        Assert.Equal(2, result.Total);
        var changed = result.Conflicts.Single(c => c.What == "changed_on_traewelling");
        Assert.Equal(3, changed.TripId);
        Assert.Equal("2025-05-03T09:51", changed.Start);
        Assert.Equal("Karlsruhe Hbf", changed.Upstream.From);
        var deleted = result.Conflicts.Single(c => c.What == "deleted_on_traewelling");
        Assert.Equal(6, deleted.TripId);
        Assert.Null(deleted.Upstream);
    }

    [Fact]
    public async Task WithoutAConnectionThereIsNoInbox_AndThatIsSaid()
    {
        var (tools, _) = await SetUpAsync(connected: false);

        var result = await tools.TraewellingInbox(As(Me), "unimported");

        Assert.False(result.Connected);
        Assert.Null(result.Unimported);
        Assert.Contains("not connected", result.Note);
        // Connecting is done on the profile page, so that is where the link goes.
        Assert.Equal("https://ovdb.example/profile", result.Link);
    }

    [Fact]
    public async Task WhatWasStoredStillShows_WhenTheAccountIsNoLongerConnected()
    {
        var (tools, context) = await SetUpAsync(connected: false);
        context.TrawellingInboxStatuses.Add(Row(Me, 123456, TrawellingInboxState.Pending));
        await context.SaveChangesAsync();

        var result = await tools.TraewellingInbox(As(Me), "unimported");

        Assert.False(result.Connected);
        Assert.Equal("123456", Assert.Single(result.Unimported).StatusId);
        Assert.Contains("stored while it was", result.Note);
    }

    [Fact]
    public async Task OnlyTheTwoKindsExist()
    {
        var (tools, _) = await SetUpAsync();

        var error = await Assert.ThrowsAsync<McpException>(() => tools.TraewellingInbox(As(Me), "alerts"));

        Assert.Contains("unimported", error.Message);
    }
}
