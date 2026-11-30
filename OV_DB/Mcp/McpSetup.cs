using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using ModelContextProtocol;
using ModelContextProtocol.AspNetCore;
using ModelContextProtocol.Protocol;
using OV_DB.Mcp.Rendering;
using OV_DB.Mcp.Changes;
using OV_DB.Mcp.Tools;
using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.RateLimiting;

namespace OV_DB.Mcp;

/// <summary>
/// Everything that wires the MCP server into the app, so <c>Startup</c> only has two calls to make.
/// Design: docs/mcp-server.md.
/// </summary>
public static class McpSetup
{
    public const string Path = "/mcp";
    public const string RateLimitPolicy = "mcp";

    /// <summary>
    /// Sent to the client as the server's instructions. Not every client shows these to the model,
    /// so each rule is repeated in the description of the tool it governs.
    /// </summary>
    public const string ServerInstructions =
        "OVDB records public-transport trips. A route is a line geometry (from OpenStreetMap) with a name, " +
        "type and operator; a trip is one ride on a route on a date, optionally with times; a map is a " +
        "user's collection of routes; a region is an OSM area (country, province, ...). " +
        "Count trips once: a trip can appear on several maps. Distances are km, per route. Times are " +
        "local clock times at the station, without an offset. Resolve names to ids with `resolve` before " +
        "using them in filters. \"Visited\" has levels: got on/off, stopped, or only passed nearby — " +
        "report which, and never turn \"passed nearby\" into \"stopped\". For a picture use `render_map`: it draws a " +
        "diagram of lines and station names, not a map. To plan a ride on a line the user may not know, find it in " +
        "OpenStreetMap with `osm_find_lines`, then `line_history` says per stop what is known of the user there — per " +
        "station, never per stretch of track. Changing anything takes two steps and the user's yes in between: a " +
        "`prepare_` tool checks and previews and saves nothing; show the user that preview with its warnings, and only when " +
        "they agree call `apply_change`. Never mark a station visited unasked. A token without write access has no such tools.";

    /// <summary>
    /// How tool results are written: snake_case, and empty fields dropped so a result costs the
    /// model no tokens for what is not there. Results are DTOs from <see cref="Tools"/>, never
    /// entities — an entity or a geometry here would cycle or run to megabytes.
    /// </summary>
    public static readonly JsonSerializerOptions JsonOptions = new(McpJsonUtilities.DefaultOptions)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = null,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>Off unless <c>Mcp:Enabled</c> is set: then <c>/mcp</c> is not mapped and the profile page hides tokens.</summary>
    public static bool IsEnabled(IConfiguration configuration) => configuration.GetValue("Mcp:Enabled", false);

    public static IServiceCollection AddOvdbMcp(this IServiceCollection services, IConfiguration configuration)
    {
        services.TryAddSingleton(TimeProvider.System);
        services.AddScoped<IMcpTokenService, McpTokenService>();
        services.AddScoped<TripQueryService>();
        services.AddScoped<McpLookups>();
        services.AddScoped<StationFacts>();
        services.AddScoped<McpChangeService>();
        services.AddScoped<AddTripChange>();
        services.AddScoped<ImportRouteChange>();
        services.AddScoped<MarkVisitChange>();
        services.AddScoped<EditTripsChange>();
        services.AddScoped<TraewellingActionChange>();
        services.AddScoped<OsmLineReader>();
        services.AddScoped<DiagramDataService>();
        services.AddSingleton<IDiagramRenderer, DiagramRenderer>();
        services.AddSingleton<DiagramCache>();
        services.Configure<McpOptions>(configuration.GetSection("Mcp"));

        // A scheme of its own, used only by the /mcp endpoint's policy: the app's default scheme
        // stays the JWT one, so nothing else starts accepting these tokens.
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, McpTokenAuthenticationHandler>(McpTokenAuthenticationHandler.SchemeName, null);
        services.AddAuthorizationBuilder()
            .AddPolicy(McpTokenAuthenticationHandler.WritePolicy, policy => policy
                .AddAuthenticationSchemes(McpTokenAuthenticationHandler.SchemeName)
                .RequireClaim(McpTokenAuthenticationHandler.ScopeClaim, McpTokenAuthenticationHandler.WriteScope));

        // Not against abuse (a token is personal) but against a looping agent. Per token, keyed on
        // the header itself because the rate limiter runs before authentication; a request without
        // one of our tokens is about to get a 401 and shares its address's budget.
        services.Configure<RateLimiterOptions>(options => options.AddPolicy(RateLimitPolicy, httpContext =>
        {
            string header = httpContext.Request.Headers.Authorization;
            var key = header != null && header.Contains(McpTokenService.TokenPrefix, StringComparison.Ordinal)
                ? "token:" + McpTokenService.Hash(header)
                : "ip:" + (httpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown");
            return RateLimitPartition.GetSlidingWindowLimiter(key, _ => new SlidingWindowRateLimiterOptions
            {
                PermitLimit = 120,
                Window = TimeSpan.FromMinutes(1),
                SegmentsPerWindow = 6,
                QueueLimit = 0
            });
        }));

        if (!IsEnabled(configuration))
        {
            return services;
        }

        services.AddMcpServer(options =>
            {
                options.ServerInfo = new Implementation { Name = "ovdb", Title = "OVDB", Version = "1.0.0" };
                options.ServerInstructions = ServerInstructions;
            })
            // No server-held session: survives a container restart and needs nothing sticky behind
            // the reverse proxy. Also the SDK's default, set explicitly so an SDK upgrade cannot
            // change it underneath us.
            .WithHttpTransport(options => options.SessionMode = HttpServerSessionMode.Stateless)
            .AddAuthorizationFilters()
            // A tool that says "that is not a date" or "nothing matches" is answering, not failing:
            // hand the message to the model as an error result. Left to the SDK it is logged as an
            // unhandled exception with a stack trace, which buries the real ones.
            .WithRequestFilters(filters => filters.AddCallToolFilter(next => async (context, cancellationToken) =>
            {
                try
                {
                    return await next(context, cancellationToken);
                }
                catch (McpException exception) when (exception is not McpProtocolException)
                {
                    return new CallToolResult { IsError = true, Content = [new TextContentBlock { Text = exception.Message }] };
                }
            }))
            .WithTools<OverviewTools>(JsonOptions)
            .WithTools<TripTools>(JsonOptions)
            .WithTools<StationTools>(JsonOptions)
            .WithTools<OsmTools>(JsonOptions)
            .WithTools<AchievementTools>(JsonOptions)
            .WithTools<TraewellingTools>(JsonOptions)
            .WithTools<MapTools>(JsonOptions)
            .WithTools<ChangeTools>(JsonOptions)
            .WithPrompts<OV_DB.Mcp.Prompts.OvdbPrompts>();

        return services;
    }

    /// <summary>Maps <c>/mcp</c> when the feature is on. Call inside <c>UseEndpoints</c>, ahead of the SPA fallback.</summary>
    public static void MapOvdbMcp(this IEndpointRouteBuilder endpoints, IConfiguration configuration)
    {
        if (!IsEnabled(configuration))
        {
            return;
        }

        endpoints.MapMcp(Path)
            .RequireAuthorization(new AuthorizationPolicyBuilder(McpTokenAuthenticationHandler.SchemeName)
                .RequireAuthenticatedUser()
                .Build())
            .RequireRateLimiting(RateLimitPolicy);
    }
}

public class McpOptions
{
    public bool Enabled { get; set; }
    /// <summary>Where the web app lives, for the links tool results carry. No trailing slash.</summary>
    public string PublicUrl { get; set; } = "https://ovdb.infinityx.nl";
}
