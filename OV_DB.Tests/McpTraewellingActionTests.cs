#nullable disable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using OV_DB.Mcp.Tools;
using OVDB_database.Models;
using static OV_DB.Tests.McpTestData;
using Rig = OV_DB.Tests.ChangeRig;

namespace OV_DB.Tests;

/// <summary>
/// Ignoring a waiting check-in and resolving conflicts through the MCP server: the app's own
/// service does the work, on what OVDB stored (the rig's Träwelling API client fails the test if
/// touched), and undo puts the inbox and the trip back as they were.
/// </summary>
public class McpTraewellingActionTests
{
    private const string Uuid = "6c1b8a52-1f0e-4a4e-9c34-222222222222";

    private static string CheckIn(string departureReal, string arrivalReal, string to = "Oberhausen Hbf") => $$"""
        {
            "id": 777002,
            "uuid": "{{Uuid}}",
            "body": "",
            "createdAt": "2026-08-01T10:00:00+02:00",
            "checkin": {
                "category": "nationalExpress",
                "number": "ICE 121",
                "lineName": "ICE 121",
                "distance": 95000,
                "duration": 68,
                "operator": { "id": 1, "name": "DB Fernverkehr AG" },
                "origin": {
                    "station": { "id": 1, "name": "Arnhem Centraal", "latitude": 51.985, "longitude": 5.899 },
                    "departurePlanned": "2026-08-01T10:05:00+02:00",
                    "departureReal": "{{departureReal}}"
                },
                "destination": {
                    "station": { "id": 2, "name": "{{to}}", "latitude": 51.474, "longitude": 6.852 },
                    "arrivalPlanned": "2026-08-01T11:13:00+02:00",
                    "arrivalReal": "{{arrivalReal}}"
                }
            }
        }
        """;

    private static readonly string AsImported = CheckIn("2026-08-01T10:12:00+02:00", "2026-08-01T11:20:00+02:00");
    private static readonly string EditedLater = CheckIn("2026-08-01T10:20:00+02:00", "2026-08-01T11:31:00+02:00");

    private static TrawellingInboxStatus Row(TrawellingInboxState state, string payload) => new()
    {
        UserId = Me, TrawellingStatusId = 777002, TrawellingStatusUuid = Uuid,
        PayloadJson = payload, State = state,
        DepartureAt = new DateTime(2026, 8, 1, 8, 12, 0), ReceivedAt = new DateTime(2026, 8, 1, 8, 20, 0), LastEventAt = new DateTime(2026, 8, 1, 8, 20, 0)
    };

    private static async Task<Rig> WaitingAsync()
    {
        var rig = await ChangeRig.SetUpAsync();
        rig.Context.TrawellingInboxStatuses.Add(Row(TrawellingInboxState.Pending, AsImported));
        await rig.Context.SaveChangesAsync();
        return rig;
    }

    /// <summary>The check-in imported as a trip through the server, then flagged as the webhook would flag it.</summary>
    private static async Task<(Rig Rig, int TripId)> ConflictAsync(TrawellingInboxState state, string upstream = null)
    {
        var rig = await WaitingAsync();
        var prepared = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: Uuid);
        var applied = await Apply(rig, prepared.ChangeId);
        var row = Row(state, upstream ?? EditedLater);
        row.LastEventAt = new DateTime(2026, 8, 2, 7, 0, 0);
        rig.Context.TrawellingInboxStatuses.Add(row);
        await rig.Context.SaveChangesAsync();
        rig.Context.ChangeTracker.Clear();
        return (rig, applied.TripId!.Value);
    }

    private static Task<AppliedChange> Apply(Rig rig, string changeId) => rig.Tools.ApplyChange(As(Me), null, null, changeId);

    private static Task<TrawellingInboxStatus> InboxRowAsync(Rig rig) => rig.Context.TrawellingInboxStatuses.AsNoTracking().SingleOrDefaultAsync();

    private static Task<RouteInstance> TripAsync(Rig rig, int tripId) => rig.Context.RouteInstances.AsNoTracking().SingleAsync(ri => ri.RouteInstanceId == tripId);

    [Fact]
    public async Task IgnoringAWaitingCheckIn_SavesNothingUntilApplied_AndUndoBringsItBack()
    {
        var rig = await WaitingAsync();

        var prepared = await rig.Tools.PrepareTraewellingAction(As(Me), "777002", "ignore");

        Assert.Equal($"Ignore Träwelling check-in {Uuid}: 2026-08-01 ICE 121 Arnhem Centraal 10:12 → Oberhausen Hbf 11:20.", prepared.Summary);
        Assert.NotNull(await InboxRowAsync(rig));
        Assert.False(await rig.Context.TrawellingIgnoredStatuses.AnyAsync());

        var applied = await Apply(rig, prepared.ChangeId);

        Assert.StartsWith("Ignored Träwelling check-in", applied.Message);
        Assert.Null(await InboxRowAsync(rig));
        var ignored = await rig.Context.TrawellingIgnoredStatuses.AsNoTracking().SingleAsync();
        Assert.Equal((Me, 777002, Uuid), (ignored.UserId, ignored.TrawellingStatusId, ignored.TrawellingStatusUuid));

        var undone = await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.Contains("back in the inbox", undone.Message);
        Assert.False(await rig.Context.TrawellingIgnoredStatuses.AnyAsync());
        var row = await InboxRowAsync(rig);
        Assert.Equal(TrawellingInboxState.Pending, row.State);
        Assert.Equal(AsImported, row.PayloadJson);
    }

    [Fact]
    public async Task ImportIsPrepareAddTrip_AndAConflictCannotBeIgnored()
    {
        var rig = await WaitingAsync();

        var import = await Assert.ThrowsAsync<McpException>(() => rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "import"));
        Assert.Contains("prepare_add_trip", import.Message);
        var unknown = await Assert.ThrowsAsync<McpException>(() => rig.Tools.PrepareTraewellingAction(As(Me), "123", "ignore"));
        Assert.Contains("not waiting in the Träwelling inbox", unknown.Message);
        var notAConflict = await Assert.ThrowsAsync<McpException>(() => rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "dismiss"));
        Assert.Contains("waiting in the inbox, not a conflict", notAConflict.Message);

        var (conflicted, _) = await ConflictAsync(TrawellingInboxState.ChangedAfterImport);
        var ignore = await Assert.ThrowsAsync<McpException>(() => conflicted.Tools.PrepareTraewellingAction(As(Me), Uuid, "ignore"));
        Assert.Contains("is a conflict now", ignore.Message);
    }

    [Fact]
    public async Task ApplyTimes_ShowsOldAndNew_TakesThem_AndUndoRestoresTripAndConflict()
    {
        var (rig, tripId) = await ConflictAsync(TrawellingInboxState.ChangedAfterImport);

        var prepared = await rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "apply_times");

        Assert.Equal("10:12 → 10:20", prepared.Details["departure"]);
        Assert.Equal("11:20 → 11:31", prepared.Details["arrival"]);
        Assert.False(prepared.Details.ContainsKey("scheduled_departure"));
        Assert.Null(prepared.Warnings);
        Assert.Equal(new DateTime(2026, 8, 1, 10, 12, 0), (await TripAsync(rig, tripId)).StartTime);

        var applied = await Apply(rig, prepared.ChangeId);

        Assert.Equal(tripId, applied.TripId);
        var trip = await TripAsync(rig, tripId);
        Assert.Equal(new DateTime(2026, 8, 1, 10, 20, 0), trip.StartTime);
        Assert.Equal(new DateTime(2026, 8, 1, 11, 31, 0), trip.EndTime);
        Assert.Null(await InboxRowAsync(rig));

        await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        trip = await TripAsync(rig, tripId);
        Assert.Equal(new DateTime(2026, 8, 1, 10, 12, 0), trip.StartTime);
        Assert.Equal(new DateTime(2026, 8, 1, 11, 20, 0), trip.EndTime);
        var row = await InboxRowAsync(rig);
        Assert.Equal(TrawellingInboxState.ChangedAfterImport, row.State);
        Assert.Equal(EditedLater, row.PayloadJson);
    }

    [Fact]
    public async Task ApplyTimes_WarnsWhenTheCheckInNowEndsElsewhere_AndUndoRefusesAfterAnEdit()
    {
        var (rig, tripId) = await ConflictAsync(TrawellingInboxState.ChangedAfterImport,
            CheckIn("2026-08-01T10:20:00+02:00", "2026-08-01T11:45:00+02:00", to: "Duisburg Hbf"));

        var prepared = await rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "apply_times");
        Assert.Contains(prepared.Warnings, w => w.Contains("Arnhem Centraal → Duisburg Hbf") && w.Contains("'reimport'"));
        await Apply(rig, prepared.ChangeId);

        var trip = await rig.Context.RouteInstances.SingleAsync(ri => ri.RouteInstanceId == tripId);
        trip.EndTime = new DateTime(2026, 8, 1, 11, 50, 0);
        await rig.Context.SaveChangesAsync();

        var refused = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), prepared.ChangeId));
        Assert.Contains("was changed after the times were applied", refused.Message);
    }

    [Theory]
    [InlineData("Weilheim (Oberbayern)", "Weilheim(Oberbay)", false)]
    [InlineData("Oberhausen Hbf", "oberhausen  hbf", false)]
    [InlineData("Oberhausen Hbf", "Duisburg Hbf", true)]
    [InlineData("", "Duisburg Hbf", false)]
    public void StationNamesAreComparedLoosely(string route, string checkIn, bool differs) =>
        Assert.Equal(differs, OV_DB.Mcp.Changes.TraewellingActionChange.Differs(route, checkIn));

    [Fact]
    public async Task Reimport_UnlinksTheTripAndReturnsTheCheckIn_AndUndoLinksItAgain()
    {
        var (rig, tripId) = await ConflictAsync(TrawellingInboxState.ChangedAfterImport);

        var prepared = await rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "reimport");
        Assert.Contains(prepared.Warnings, w => w.Contains($"Trip {tripId} is not deleted") && w.Contains("counts twice"));

        await Apply(rig, prepared.ChangeId);

        var trip = await TripAsync(rig, tripId);
        Assert.Null(trip.TrawellingStatusId);
        Assert.Null(trip.TrawellingStatusUuid);
        Assert.Equal(TrawellingInboxState.Pending, (await InboxRowAsync(rig)).State);

        await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        trip = await TripAsync(rig, tripId);
        Assert.Equal(Uuid, trip.TrawellingStatusUuid);
        Assert.Equal(777002, trip.TrawellingStatusId);
        var row = await InboxRowAsync(rig);
        Assert.Equal(TrawellingInboxState.ChangedAfterImport, row.State);
        Assert.Equal(new DateTime(2026, 8, 2, 7, 0, 0), row.LastEventAt);
    }

    [Fact]
    public async Task UndoingAReimportRefusesOnceTheCheckInIsImportedAgain()
    {
        var (rig, _) = await ConflictAsync(TrawellingInboxState.ChangedAfterImport);
        var reimport = await rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "reimport");
        await Apply(rig, reimport.ChangeId);
        var again = await rig.Tools.PrepareAddTrip(As(Me), ArnhemOberhausen, traewelling_status_id: Uuid);
        var newTrip = await Apply(rig, again.ChangeId);

        var refused = await Assert.ThrowsAsync<McpException>(() => rig.Tools.UndoChange(As(Me), reimport.ChangeId));
        Assert.Contains($"imported again since (trip {newTrip.TripId})", refused.Message);
    }

    [Fact]
    public async Task DismissingAnEdit_KeepsTheTrip_AndUndoListsItAgain()
    {
        var (rig, tripId) = await ConflictAsync(TrawellingInboxState.ChangedAfterImport);

        var prepared = await rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "dismiss");
        var applied = await Apply(rig, prepared.ChangeId);

        Assert.EndsWith($"and kept trip {tripId} as it is.", applied.Message);
        Assert.Equal(TrawellingInboxState.ConflictDismissed, (await InboxRowAsync(rig)).State);
        Assert.Equal(new DateTime(2026, 8, 1, 10, 12, 0), (await TripAsync(rig, tripId)).StartTime);

        await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.Equal(TrawellingInboxState.ChangedAfterImport, (await InboxRowAsync(rig)).State);
    }

    [Fact]
    public async Task ADeletedCheckIn_CanOnlyBeDismissed_AndUndoBringsTheNoticeBack()
    {
        var (rig, tripId) = await ConflictAsync(TrawellingInboxState.DeletedUpstream);

        var times = await Assert.ThrowsAsync<McpException>(() => rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "apply_times"));
        Assert.Contains("deleted on Träwelling", times.Message);

        var prepared = await rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "dismiss");
        Assert.StartsWith($"Keep trip {tripId} although its check-in", prepared.Summary);
        var applied = await Apply(rig, prepared.ChangeId);

        Assert.StartsWith($"Kept trip {tripId}", applied.Message);
        Assert.Null(await InboxRowAsync(rig));
        Assert.NotNull(await rig.Context.RouteInstances.AsNoTracking().SingleOrDefaultAsync(ri => ri.RouteInstanceId == tripId));

        await rig.Tools.UndoChange(As(Me), prepared.ChangeId);

        Assert.Equal(TrawellingInboxState.DeletedUpstream, (await InboxRowAsync(rig)).State);
    }

    [Fact]
    public async Task ACheckInEditedAgainAfterThePreviewIsNotApplied()
    {
        var (rig, tripId) = await ConflictAsync(TrawellingInboxState.ChangedAfterImport);
        var prepared = await rig.Tools.PrepareTraewellingAction(As(Me), Uuid, "apply_times");

        var row = await rig.Context.TrawellingInboxStatuses.SingleAsync();
        row.PayloadJson = CheckIn("2026-08-01T10:40:00+02:00", "2026-08-01T11:50:00+02:00");
        row.LastEventAt = new DateTime(2026, 8, 2, 8, 0, 0);
        await rig.Context.SaveChangesAsync();

        var refused = await Assert.ThrowsAsync<McpException>(() => Apply(rig, prepared.ChangeId));
        Assert.Contains("changed on Träwelling after the preview", refused.Message);
        Assert.Equal(new DateTime(2026, 8, 1, 10, 12, 0), (await TripAsync(rig, tripId)).StartTime);
    }
}
