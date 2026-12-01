#nullable disable
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using ModelContextProtocol.Client;
using ModelContextProtocol.Protocol;
using OV_DB.Mcp;
using OV_DB.Services;
using OVDB_database.Database;

namespace OV_DB.Tests;

/// <summary>
/// The server as a client meets it: over HTTP, through the same registration and endpoint mapping
/// <c>Startup</c> uses, with the app's own JWT scheme as the default beside it.
/// </summary>
public class McpEndToEndTests
{
    /// <summary>Every tool the server offers. A new one is added here on purpose, not by accident.</summary>
    private static readonly string[] ExpectedTools =
        ["get_profile", "resolve", "query_trips", "get_journey", "station_history", "get_achievements", "traewelling_inbox", "render_map",
         "osm_find_lines", "osm_line_stops", "line_history", "list_changes", "places_passed"];

    /// <summary>What a token with write access sees on top of that.</summary>
    private static readonly string[] WriteTools = ["prepare_add_trip", "prepare_import_route", "prepare_mark_visit", "prepare_edit_trips", "prepare_traewelling_action", "apply_change", "undo_change"];

    private static async Task<IHost> StartAsync(bool enabled = true)
    {
        var database = Guid.NewGuid().ToString();
        var host = await new HostBuilder()
            .ConfigureWebHost(web => web
                .UseTestServer()
                .ConfigureAppConfiguration(configuration => configuration.AddInMemoryCollection(new Dictionary<string, string>
                {
                    ["Mcp:Enabled"] = enabled ? "true" : "false"
                }))
                .ConfigureServices((context, services) =>
                {
                    services.AddRouting();
                    services.AddDbContext<OVDBDatabaseContext>(options => options.UseInMemoryDatabase(database));
                    services.AddScoped<IStationTripMatcher, StationTripMatcher>();
                    services.AddSingleton<IMatcherIndexCache, MatcherIndexCache>();
                    services.AddSingleton<IMatcherWarmupQueue, MatcherWarmupQueue>();
                    // OpenStreetMap answered from memory: no test reaches the network.
                    services.AddSingleton<IOverpassService>(OsmTestData.Overpass());
                    services.AddKeyedSingleton<Microsoft.Extensions.Caching.Memory.IMemoryCache>("OsmCache",
                        (_, _) => new Microsoft.Extensions.Caching.Memory.MemoryCache(new Microsoft.Extensions.Caching.Memory.MemoryCacheOptions { SizeLimit = 100_000 }));
                    services.AddSingleton<IOsmLineService, OsmLineService>();
                    services.AddScoped<IRouteInstanceService, RouteInstanceService>();
                    services.AddScoped<IRouteImportService, RouteImportService>();
                    services.AddSingleton(Moq.Mock.Of<IRouteRegionsService>());
                    services.AddSingleton<IFontLoader, FontLoader>();
                    services.AddScoped<IStationVisitService, StationVisitService>();
                    services.AddSingleton(Moq.Mock.Of<ITimezoneService>());
                    // The stored Träwelling inbox; the API client is never called by the MCP tools.
                    services.AddMemoryCache();
                    services.AddSingleton(Moq.Mock.Of<ITraewellingApiClient>());
                    services.AddSingleton(Moq.Mock.Of<Microsoft.AspNetCore.SignalR.IHubContext<OV_DB.Hubs.TraewellingHub>>());
                    services.AddScoped<TraewellingTripMapper>();
                    services.AddScoped<ITrawellingService, TrawellingService>();
                    // As in Startup: the app's JWT scheme is the default, the MCP scheme sits beside it.
                    services.AddAuthentication(options =>
                    {
                        options.DefaultAuthenticateScheme = "bearer";
                        options.DefaultChallengeScheme = "bearer";
                    }).AddJwtBearer("bearer", options => options.TokenValidationParameters = new()
                    {
                        IssuerSigningKey = new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(Encoding.UTF8.GetBytes(new string('k', 64)))
                    });
                    services.AddAuthorization();
                    services.AddRateLimiter(options => options.RejectionStatusCode = StatusCodes.Status429TooManyRequests);
                    services.AddOvdbMcp(context.Configuration);
                })
                .Configure(app =>
                {
                    var configuration = app.ApplicationServices.GetRequiredService<IConfiguration>();
                    app.UseRouting();
                    app.UseRateLimiter();
                    app.UseAuthentication();
                    app.UseAuthorization();
                    app.UseEndpoints(endpoints =>
                    {
                        endpoints.MapOvdbMcp(configuration);
                        // Stands in for the app's own API: protected by the default (JWT) scheme.
                        endpoints.MapGet("/api/ping", () => "pong").RequireAuthorization();
                    });
                }))
            .StartAsync();

        using var scope = host.Services.CreateScope();
        await McpTestData.SeedAsync(scope.ServiceProvider.GetRequiredService<OVDBDatabaseContext>());
        return host;
    }

    private static async Task<string> TokenAsync(IHost host, int userId = McpTestData.Me, bool canWrite = false, bool confirmInClient = false)
    {
        using var scope = host.Services.CreateScope();
        var (_, token) = await scope.ServiceProvider.GetRequiredService<IMcpTokenService>().CreateAsync(userId, "test", canWrite, default, confirmInClient);
        return token;
    }

    private static HttpRequestMessage Post(string token, string body = """{"jsonrpc":"2.0","id":1,"method":"tools/list","params":{}}""")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, McpSetup.Path)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json")
        };
        request.Headers.Accept.ParseAdd("application/json");
        request.Headers.Accept.ParseAdd("text/event-stream");
        if (token != null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }
        return request;
    }

    private static async Task<McpClient> ConnectAsync(IHost host, string token, McpClientOptions options = null) =>
        await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(host.GetTestServer().BaseAddress, McpSetup.Path),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
        }, host.GetTestClient(), loggerFactory: null, ownsHttpClient: true), options);

    private static string Text(CallToolResult result) => string.Concat(result.Content.OfType<TextContentBlock>().Select(c => c.Text));

    [Fact]
    public async Task AClientListsTheToolsAndReadsTheProfile()
    {
        using var host = await StartAsync();
        await using var client = await ConnectAsync(host, await TokenAsync(host));

        var tools = await client.ListToolsAsync();
        var profile = await client.CallToolAsync("get_profile", new Dictionary<string, object>());

        Assert.Equal(ExpectedTools.Order(), tools.Select(t => t.Name).Order());
        // Step one is read-only, and says so to the client.
        Assert.All(tools, tool => Assert.True(tool.ProtocolTool.Annotations?.ReadOnlyHint));
        Assert.NotEqual(true, profile.IsError);
        Assert.Contains("\"count\":8", Text(profile));
        Assert.Contains("\"route_types\":", Text(profile));
    }

    [Fact]
    public async Task ToolArgumentsAreSnakeCase_AndAnswersBelongToTheTokensUser()
    {
        using var host = await StartAsync();
        await using var mine = await ConnectAsync(host, await TokenAsync(host, McpTestData.Me));
        await using var theirs = await ConnectAsync(host, await TokenAsync(host, McpTestData.Someone));

        var arguments = new Dictionary<string, object>
        {
            ["filter"] = new Dictionary<string, object> { ["route_types"] = new[] { McpTestData.Train }, ["from"] = "2025-01-01" },
            ["group_by"] = "year",
            ["metrics"] = new[] { "count", "distinct_routes" }
        };
        var myTrips = await mine.CallToolAsync("query_trips", arguments);
        var theirTrips = await theirs.CallToolAsync("query_trips", new Dictionary<string, object>());

        Assert.NotEqual(true, myTrips.IsError);
        Assert.Contains("\"key\":\"2025\",\"count\":4,\"distinct_routes\":4", Text(myTrips));
        // The other user sees their one trip and none of the eight.
        Assert.Contains("\"total\":{\"count\":1,", Text(theirTrips));
    }

    [Fact]
    public async Task TheOsmToolsAreCalledByTheNamesAModelSees_AndSayTheyReachOutside()
    {
        using var host = await StartAsync();
        await using var client = await ConnectAsync(host, await TokenAsync(host));

        var tools = await client.ListToolsAsync();
        var find = tools.Single(t => t.Name == "osm_find_lines");
        var stops = await client.CallToolAsync("osm_line_stops", new Dictionary<string, object> { ["osm_relation_id"] = OsmTestData.Relation });
        var found = await client.CallToolAsync("osm_find_lines", new Dictionary<string, object> { ["ref"] = "RE 99", ["operator"] = "Arriva" });

        // "ref" and "operator" are C# keywords; the model must still see them plainly.
        var schema = find.ProtocolTool.InputSchema.GetRawText();
        Assert.Contains("\"ref\"", schema);
        Assert.Contains("\"operator\"", schema);
        Assert.DoesNotContain("@", schema);
        Assert.True(find.ProtocolTool.Annotations?.OpenWorldHint);
        Assert.False(tools.Single(t => t.Name == "query_trips").ProtocolTool.Annotations?.OpenWorldHint);
        Assert.NotEqual(true, stops.IsError);
        Assert.Contains("\"osm_stop_id\":102", Text(stops));
        Assert.Contains("\"visited\":\"got_on_off\"", Text(stops));
        Assert.NotEqual(true, found.IsError);
        Assert.Contains("\"searched\":{\"ref\":\"RE 99\",\"operator\":\"Arriva\"}", Text(found));
    }

    [Fact]
    public async Task OnlyAWriteTokenSeesAndCallsTheToolsThatChangeData()
    {
        using var host = await StartAsync();
        await using var reader = await ConnectAsync(host, await TokenAsync(host));
        await using var writer = await ConnectAsync(host, await TokenAsync(host, canWrite: true));
        var trip = new Dictionary<string, object> { ["route_id"] = McpTestData.ArnhemOberhausen, ["date"] = "2026-01-10", ["start_time"] = "10:31", ["end_time"] = "11:15" };

        var readerTools = (await reader.ListToolsAsync()).Select(t => t.Name).ToList();
        var writerTools = await writer.ListToolsAsync();
        var refused = await Record.ExceptionAsync(async () =>
        {
            var result = await reader.CallToolAsync("prepare_add_trip", trip);
            Assert.True(result.IsError);
        });

        Assert.Empty(readerTools.Intersect(WriteTools));
        Assert.Equal(ExpectedTools.Concat(WriteTools).Order(), writerTools.Select(t => t.Name).Order());
        // Refused either as an error result or as a protocol error: never carried out.
        Assert.True(refused == null || refused is ModelContextProtocol.McpException);
        using (var scope = host.Services.CreateScope())
        {
            Assert.Empty(scope.ServiceProvider.GetRequiredService<OVDBDatabaseContext>().McpChanges);
        }
        // Applying and undoing say they are not read-only, so a client asks before running them.
        Assert.All(writerTools.Where(t => t.Name is "apply_change" or "undo_change"), tool =>
        {
            Assert.NotEqual(true, tool.ProtocolTool.Annotations?.ReadOnlyHint);
            Assert.True(tool.ProtocolTool.Annotations?.DestructiveHint);
        });
    }

    [Fact]
    public async Task ATripIsPreparedAppliedAndUndoneOverTheWire()
    {
        using var host = await StartAsync();
        await using var client = await ConnectAsync(host, await TokenAsync(host, canWrite: true));

        var prepared = await client.CallToolAsync("prepare_add_trip", new Dictionary<string, object>
        {
            ["route_id"] = McpTestData.ArnhemOberhausen, ["date"] = "2020-01-10", ["start_time"] = "10:31", ["end_time"] = "11:15",
            ["properties"] = new[] { new Dictionary<string, object> { ["key"] = "Materieel", ["value"] = "ICE 3" } }
        });
        var changeId = System.Text.Json.JsonDocument.Parse(Text(prepared)).RootElement.GetProperty("change_id").GetString();
        var applied = await client.CallToolAsync("apply_change", new Dictionary<string, object> { ["change_id"] = changeId, ["station_ids"] = new[] { 7 } });
        var log = await client.CallToolAsync("list_changes", new Dictionary<string, object>());
        var undone = await client.CallToolAsync("undo_change", new Dictionary<string, object> { ["change_id"] = changeId });

        Assert.NotEqual(true, prepared.IsError);
        Assert.Contains("\"station_visits\":[", Text(prepared));
        Assert.Contains("\"effect\":\"new\"", Text(prepared));
        Assert.NotEqual(true, applied.IsError);
        Assert.Contains("\"status\":\"applied\"", Text(applied));
        Assert.Contains("\"stations_marked\":[\"Oberhausen Hbf\"]", Text(applied));
        Assert.Contains("\"status\":\"applied\"", Text(log));
        Assert.NotEqual(true, undone.IsError);
        Assert.Contains("\"status\":\"undone\"", Text(undone));
        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<OVDBDatabaseContext>();
        Assert.Equal(9, context.RouteInstances.Count());
        // The token that made the change is on the record.
        Assert.NotNull(context.McpChanges.Single().TokenId);
    }

    [Fact]
    public async Task ARouteIsImportedWithItsFirstTripOverTheWire_AndThePreviewIsAPicture()
    {
        using var host = await StartAsync();
        await using var client = await ConnectAsync(host, await TokenAsync(host, canWrite: true));
        // In the app a background service builds the matcher's route index; this host has none.
        using (var warmUp = host.Services.CreateScope())
        {
            await warmUp.ServiceProvider.GetRequiredService<IStationTripMatcher>().WarmRouteIndexAsync();
        }

        var prepared = await client.CallToolAsync("prepare_import_route", new Dictionary<string, object>
        {
            ["osm_relation_id"] = OsmTestData.Relation, ["route_type_id"] = McpTestData.Train,
            ["from_stop"] = OsmTestData.ZutphenStop, ["to_stop"] = OsmTestData.WinterswijkStop,
            ["then_add_trip"] = new Dictionary<string, object> { ["date"] = "2020-02-02", ["start_time"] = "10:31", ["end_time"] = "11:15" }
        });
        var changeId = System.Text.Json.JsonDocument.Parse(Text(prepared)).RootElement.GetProperty("change_id").GetString();
        var applied = await client.CallToolAsync("apply_change", new Dictionary<string, object> { ["change_id"] = changeId, ["station_visits"] = "all" });

        Assert.NotEqual(true, prepared.IsError);
        // Drawn by the real renderer: a PNG, ahead of the text.
        var picture = Assert.IsType<ImageContentBlock>(prepared.Content[0]);
        Assert.Equal("image/png", picture.MimeType);
        Assert.Contains("\"kind\":\"import_route\"", Text(prepared));
        Assert.Contains("\"level\":\"stopped\"", Text(prepared));
        Assert.NotEqual(true, applied.IsError);
        Assert.Contains("\"route_id\":", Text(applied));
        Assert.Contains("Lichtenvoorde-Groenlo", Text(applied));
        using var scope = host.Services.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<OVDBDatabaseContext>();
        Assert.Equal(7, context.Routes.Count());
        Assert.Equal(10, context.RouteInstances.Count());
    }

    [Fact]
    public async Task WithoutConfirmInTheApp_AClientThatAnnouncesQuestionsIsNotAsked()
    {
        // Some apps announce that they can ask the user and then decline every question unseen.
        // A token that did not ask for it must save on the user's yes in the chat.
        using var host = await StartAsync();
        var asked = 0;
        await using var client = await ConnectAsync(host, await TokenAsync(host, canWrite: true), new McpClientOptions
        {
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (_, _) =>
                {
                    asked++;
                    return ValueTask.FromResult(new ElicitResult { Action = "decline" });
                }
            }
        });

        var prepared = await client.CallToolAsync("prepare_add_trip", new Dictionary<string, object>
        {
            ["route_id"] = McpTestData.ArnhemOberhausen, ["date"] = "2025-06-20", ["start_time"] = "10:31", ["end_time"] = "11:15"
        });
        var changeId = System.Text.Json.JsonDocument.Parse(Text(prepared)).RootElement.GetProperty("change_id").GetString();
        var applied = await client.CallToolAsync("apply_change", new Dictionary<string, object> { ["change_id"] = changeId });

        Assert.Equal(0, asked);
        Assert.Contains("\"status\":\"applied\"", Text(applied));
        Assert.Contains("yes in the chat", Text(applied));
    }

    [Theory]
    [InlineData("accept")]
    [InlineData("decline")]
    public async Task AClientThatCanAskTheUserIsAsked(string answer)
    {
        using var host = await StartAsync();
        var asked = new List<string>();
        await using var client = await ConnectAsync(host, await TokenAsync(host, canWrite: true, confirmInClient: true), new McpClientOptions
        {
            Handlers = new McpClientHandlers
            {
                ElicitationHandler = (request, _) =>
                {
                    asked.Add(request?.Message);
                    return ValueTask.FromResult(new ElicitResult { Action = answer });
                }
            }
        });

        var prepared = await client.CallToolAsync("prepare_add_trip", new Dictionary<string, object>
        {
            ["route_id"] = McpTestData.ArnhemOberhausen, ["date"] = "2025-06-14", ["start_time"] = "10:31", ["end_time"] = "11:15"
        });
        var changeId = System.Text.Json.JsonDocument.Parse(Text(prepared)).RootElement.GetProperty("change_id").GetString();
        var applied = await client.CallToolAsync("apply_change", new Dictionary<string, object> { ["change_id"] = changeId });

        // Asked once, by the server through the client, with what the user needs to decide.
        var question = Assert.Single(asked);
        Assert.StartsWith("Add a trip on Arnhem – Oberhausen on 2025-06-14", question);
        Assert.Contains("Warning: This route already has a trip on 2025-06-14", question);
        using var scope = host.Services.CreateScope();
        var trips = scope.ServiceProvider.GetRequiredService<OVDBDatabaseContext>().RouteInstances.Count();
        if (answer == "accept")
        {
            Assert.Contains("\"status\":\"applied\"", Text(applied));
            Assert.Contains("confirmed by the user in their app", Text(applied));
            Assert.Equal(10, trips);
        }
        else
        {
            // Anything but yes: nothing is saved, whatever the model wanted.
            Assert.Contains("\"status\":\"not_applied\"", Text(applied));
            Assert.Equal(9, trips);
        }
    }

    [Fact]
    public async Task ThePromptsAreListedAndFilledIn_AndOnlyNameToolsThatExist()
    {
        using var host = await StartAsync();
        await using var client = await ConnectAsync(host, await TokenAsync(host));

        var prompts = await client.ListPromptsAsync();
        var review = await client.GetPromptAsync("year_in_review", new Dictionary<string, object> { ["year"] = "2025" });
        var near = await client.GetPromptAsync("new_stations_near", new Dictionary<string, object> { ["place"] = "Zwolle" });
        var badYear = await Record.ExceptionAsync(() => client.GetPromptAsync("year_in_review", new Dictionary<string, object> { ["year"] = "last year" }).AsTask());

        Assert.Equal(["find_incomplete_data", "new_stations_near", "triage_traewelling_inbox", "year_in_review"], prompts.Select(p => p.Name).Order());
        Assert.True(prompts.Single(p => p.Name == "new_stations_near").ProtocolPrompt.Arguments.Single(a => a.Name == "place").Required);
        var reviewText = Assert.IsType<TextContentBlock>(Assert.Single(review.Messages).Content).Text;
        Assert.Contains("from 2024-01-01 to 2025-12-31", reviewText);
        Assert.Contains("'month' (limit 12)", reviewText);
        var nearText = Assert.IsType<TextContentBlock>(Assert.Single(near.Messages).Content).Text;
        Assert.Contains("route_type 'train'", nearText);
        Assert.Contains("OVDB has no timetables", nearText);
        // A tram stop has no visit record: that question is answered by lines ridden, never by "new stations".
        var tram = await client.GetPromptAsync("new_stations_near", new Dictionary<string, object> { ["place"] = "Freiburg", ["mode"] = "tram" });
        var tramText = Assert.IsType<TextContentBlock>(Assert.Single(tram.Messages).Content).Text;
        Assert.Contains("route_type 'tram'", tramText);
        Assert.Contains("never count its stops", tramText);
        Assert.DoesNotContain("Sprinter", tramText);
        Assert.Contains("OVDB has no timetables", tramText);
        Assert.IsAssignableFrom<ModelContextProtocol.McpException>(badYear);

        // A tool named in a prompt that the server does not have would send the model looking for it.
        var tools = ExpectedTools.Concat(WriteTools).ToHashSet();
        string[] parameters = ["osm_relation_id", "station_id", "station_ids", "route_id", "route_type", "group_by", "show_properties", "min_count", "stations_match", "traewelling_status_id", "speed_kmh", "arrival_delay_min", "apply_times", "trips_without_duration", "line_number", "last_trip", "route_types", "then_add_trip", "from_station_id", "to_station_id", "radius_m", "train_only", "near_lat", "near_lng", "same_ends_as", "radius_km", "operator_link", "trips_starting_or_ending_here", "light_rail"];
        foreach (var prompt in prompts)
        {
            var arguments = prompt.Name switch
            {
                "year_in_review" => new Dictionary<string, object> { ["year"] = "2025" },
                "new_stations_near" => new Dictionary<string, object> { ["place"] = "Zwolle" },
                _ => new Dictionary<string, object>()
            };
            var text = ((TextContentBlock)(await client.GetPromptAsync(prompt.Name, arguments)).Messages.Single().Content).Text;
            var named = System.Text.RegularExpressions.Regex.Matches(text, @"\b[a-z]+(?:_[a-z]+)+\b").Select(m => m.Value).Except(parameters).ToList();
            Assert.NotEmpty(named);
            Assert.All(named, name => Assert.Contains(name, tools));
        }
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    [Theory]
    [InlineData("2026-11-30", "from 2025-01-01 to 2025-11-30", "from 2026-01-01 to 2026-11-30")]
    [InlineData("2028-02-29", "from 2027-01-01 to 2027-02-28", "from 2028-01-01 to 2028-02-29")]
    public void AYearNotOverIsComparedWithTheSamePartOfTheYearBefore(string today, string before, string now)
    {
        var prompts = new OV_DB.Mcp.Prompts.OvdbPrompts(new FixedTime(DateTimeOffset.Parse(today + "T12:00:00Z", System.Globalization.CultureInfo.InvariantCulture)));

        var thisYear = ((TextContentBlock)prompts.YearInReview().Messages.Single().Content).Text;
        var lastYear = ((TextContentBlock)prompts.YearInReview((int.Parse(today[..4], System.Globalization.CultureInfo.InvariantCulture) - 1).ToString(System.Globalization.CultureInfo.InvariantCulture)).Messages.Single().Content).Text;

        Assert.Contains(before, thisYear);
        Assert.Contains(now, thisYear);
        Assert.Contains("Never set the months so far against a whole year", thisYear);
        Assert.DoesNotContain("same part", lastYear);
    }

    [Fact]
    public async Task AToolErrorReachesTheModelWithItsMessage()
    {
        using var host = await StartAsync();
        await using var client = await ConnectAsync(host, await TokenAsync(host));

        var result = await client.CallToolAsync("query_trips", new Dictionary<string, object>
        {
            ["filter"] = new Dictionary<string, object> { ["from"] = "last May" }
        });

        Assert.True(result.IsError);
        Assert.Contains("YYYY-MM-DD", Text(result));
    }

    [Fact]
    public async Task WithoutATokenTheAnswerIs401()
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().SendAsync(Post(token: null));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Contains("Bearer", response.Headers.WwwAuthenticate.ToString());
    }

    [Theory]
    [InlineData("eyJhbGciOiJIUzI1NiIsInR5cCI6IkpXVCJ9.eyJzdWIiOiIxIn0.c2lnbmF0dXJl")]
    [InlineData("ovdb_pat_AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA")]
    public async Task AnAppJwtOrAnUnknownTokenIsNotAccepted(string token)
    {
        using var host = await StartAsync();

        var response = await host.GetTestClient().SendAsync(Post(token));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ARevokedTokenIsShutOutAtOnce()
    {
        using var host = await StartAsync();
        var token = await TokenAsync(host);
        Assert.Equal(HttpStatusCode.OK, (await host.GetTestClient().SendAsync(Post(token))).StatusCode);

        using (var scope = host.Services.CreateScope())
        {
            var tokens = scope.ServiceProvider.GetRequiredService<IMcpTokenService>();
            var id = (await tokens.ListAsync(McpTestData.Me)).Single().Id;
            await tokens.RevokeAsync(McpTestData.Me, id);
        }

        Assert.Equal(HttpStatusCode.Unauthorized, (await host.GetTestClient().SendAsync(Post(token))).StatusCode);
    }

    [Fact]
    public async Task TheAppsOwnEndpointsDoNotAcceptAnMcpToken()
    {
        using var host = await StartAsync();
        var request = new HttpRequestMessage(HttpMethod.Get, "/api/ping");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", await TokenAsync(host));

        var response = await host.GetTestClient().SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task SwitchedOffThereIsNoEndpoint()
    {
        using var host = await StartAsync(enabled: false);

        var response = await host.GetTestClient().SendAsync(Post(token: null));

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task ALoopingClientIsSlowedDown_PerUser()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var looping = await TokenAsync(host);
        var secondOfMine = await TokenAsync(host);
        var other = await TokenAsync(host, McpTestData.Someone);
        // A token's first request signs it in, on its address's budget.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(looping))).StatusCode);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 125; i++)
        {
            statuses.Add((await client.SendAsync(Post(looping))).StatusCode);
        }

        Assert.Equal(120, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
        // Another token of the same user shares that budget once it has signed in ...
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(secondOfMine))).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(Post(secondOfMine))).StatusCode);
        // ... and someone else's has its own.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(other))).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(other))).StatusCode);
    }

    [Fact]
    public async Task MadeUpTokensShareTheirAddresssBudget()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 125; i++)
        {
            statuses.Add((await client.SendAsync(Post("ovdb_pat_madeup" + i))).StatusCode);
        }

        Assert.Equal(120, statuses.Count(s => s == HttpStatusCode.Unauthorized));
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
    }
}
