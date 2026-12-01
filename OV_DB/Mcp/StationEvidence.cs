#nullable enable
using ModelContextProtocol;
using OV_DB.Services;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp;

/// <summary>
/// How it is known that a trip reached a station, strongest first. Kept as separate facts all the
/// way to the model, never merged into one "visited" flag: OVDB stores no calling pattern for past
/// trips, so a line that passes a station says nothing about whether the train stopped there.
/// </summary>
public static class StationEvidence
{
    /// <summary>The user's own station visit names this trip as the first time they got on or off here.</summary>
    public const string ConfirmedGotOnOff = "confirmed_got_on_off";
    /// <summary>The user's own station visit names this trip as the first time a train they were on stopped here.</summary>
    public const string ConfirmedStopped = "confirmed_stopped";
    /// <summary>The trip's route starts or ends here: the user was on the platform.</summary>
    public const string RouteEndpoint = "route_endpoint";
    /// <summary>The route passes within 300 m. Cannot tell stopping from passing through.</summary>
    public const string PassedNearby = "passed_nearby";

    /// <summary>Strongest first — the order results list and count them in.</summary>
    public static readonly string[] All = [ConfirmedGotOnOff, ConfirmedStopped, RouteEndpoint, PassedNearby];

    public const string Explanation =
        "confirmed_got_on_off / confirmed_stopped: the user's own station visit names this trip. " +
        "route_endpoint: the trip's route starts or ends at the station. " +
        "passed_nearby: the route passes within 300 m — unknown whether the train stopped.";

    public static string For(TripCandidate candidate, StationVisit? visit)
    {
        if (visit?.FirstEntryExitRouteInstanceId == candidate.RouteInstanceId)
        {
            return ConfirmedGotOnOff;
        }
        if (visit?.FirstStoppedRouteInstanceId == candidate.RouteInstanceId)
        {
            return ConfirmedStopped;
        }
        // The matcher has no calling pattern for a stored trip, so Stopover cannot occur here; if it
        // ever does, an endpoint still outranks it and it is still more than passing.
        return candidate.Evidence == VisitEvidence.Proximity ? PassedNearby : RouteEndpoint;
    }

    public static int Rank(string evidence) => Array.IndexOf(All, evidence);

    /// <summary>
    /// The matcher's route index is built on first use (after a restart, or when a route was added)
    /// and that takes longer than a tool call should hold a database connection. So: ask the
    /// background service to build it, wait a little, and otherwise tell the model to come back.
    /// </summary>
    public static async Task EnsureIndexAsync(IStationTripMatcher matcher, IMatcherWarmupQueue warmupQueue, int userId, CancellationToken cancellationToken)
    {
        if (await matcher.IsRouteIndexWarmAsync(cancellationToken))
        {
            return;
        }
        warmupQueue.TryEnqueue(userId);
        for (var waited = TimeSpan.Zero; waited < WarmupWait; waited += WarmupPoll)
        {
            await Task.Delay(WarmupPoll, cancellationToken);
            if (await matcher.IsRouteIndexWarmAsync(cancellationToken))
            {
                return;
            }
        }
        throw new McpException(
            "OVDB is still building its station-to-route index (it does after a restart or a newly added route). " +
            "Nothing is wrong: ask again in a minute.");
    }

    internal static TimeSpan WarmupWait = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan WarmupPoll = TimeSpan.FromMilliseconds(500);
}
