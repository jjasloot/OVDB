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
         "osm_find_lines", "osm_line_stops", "line_history"];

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

    private static async Task<string> TokenAsync(IHost host, int userId = McpTestData.Me)
    {
        using var scope = host.Services.CreateScope();
        var (_, token) = await scope.ServiceProvider.GetRequiredService<IMcpTokenService>().CreateAsync(userId, "test", false);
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

    private static async Task<McpClient> ConnectAsync(IHost host, string token) =>
        await McpClient.CreateAsync(new HttpClientTransport(new HttpClientTransportOptions
        {
            Endpoint = new Uri(host.GetTestServer().BaseAddress, McpSetup.Path),
            AdditionalHeaders = new Dictionary<string, string> { ["Authorization"] = "Bearer " + token }
        }, host.GetTestClient(), loggerFactory: null, ownsHttpClient: true));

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
    public async Task ALoopingClientIsSlowedDown_PerToken()
    {
        using var host = await StartAsync();
        var client = host.GetTestClient();
        var looping = await TokenAsync(host);
        var other = await TokenAsync(host, McpTestData.Someone);

        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 125; i++)
        {
            statuses.Add((await client.SendAsync(Post(looping))).StatusCode);
        }

        Assert.Equal(120, statuses.Count(s => s == HttpStatusCode.OK));
        Assert.Equal(5, statuses.Count(s => s == HttpStatusCode.TooManyRequests));
        // Someone else's token has its own budget.
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(Post(other))).StatusCode);
    }
}
