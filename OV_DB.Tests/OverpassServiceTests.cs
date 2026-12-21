#nullable disable
using System.Net;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using OV_DB.Services;

namespace OV_DB.Tests;

/// <summary>Which server's answer a query ends up with, when some of them are broken or behind.</summary>
public class OverpassServiceTests
{
    private const string Query = "[out:json];node(1);out body;";
    // What overpass.kumi.systems answered on 2026-12-21, with status 200.
    private const string DatabaseDown = "<?xml version=\"1.0\" encoding=\"UTF-8\"?>\n<html><body><p><strong>Error</strong>: runtime error: open64: 2 No such file or directory /opt/osm/db//osm3s_osm_base Unix_Socket::7 </p></body></html>";

    private readonly ManualClock _clock = new();

    private string Body(string name, double ageHours = 0, string remark = null) =>
        $$"""
        {
          "version": 0.6,
          "osm3s": { "timestamp_osm_base": "{{_clock.Now.AddHours(-ageHours):yyyy-MM-ddTHH:mm:ssZ}}" },
          "elements": [ { "type": "node", "id": 1, "tags": { "name": "{{name}}" } } ]{{(remark == null ? "" : $", \"remark\": \"{remark}\"")}}
        }
        """;

    private (OverpassService Service, List<string> Asked) Create(params (HttpStatusCode Status, string Body)[] servers)
    {
        var settings = new Dictionary<string, string>();
        for (var i = 0; i < servers.Length; i++)
        {
            settings[$"Overpass:Endpoints:{i}:Url"] = $"https://server{i}.test/";
            settings[$"Overpass:Endpoints:{i}:SupportsAttic"] = "true";
        }
        var asked = new List<string>();
        var handler = new Handler(request =>
        {
            var host = request.RequestUri.Host;
            asked.Add(host);
            var (status, body) = servers[int.Parse(host["server".Length..^".test".Length])];
            return new HttpResponseMessage(status) { Content = new StringContent(body) };
        });
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        return (new OverpassService(new Factory(handler), configuration, NullLogger<OverpassService>.Instance, _clock), asked);
    }

    [Fact]
    public async Task AnErrorPageWithStatus200GoesToTheNextServer()
    {
        var (service, asked) = Create((HttpStatusCode.OK, DatabaseDown), (HttpStatusCode.OK, Body("good")));

        Assert.Contains("good", await service.QueryAsync(Query));
        Assert.Equal(["server0.test", "server1.test"], asked);

        // The broken server is left alone for a while.
        await service.QueryAsync(Query);
        Assert.Equal(["server0.test", "server1.test", "server1.test"], asked);
    }

    [Fact]
    public async Task AResultCutShortByATimeoutGoesToTheNextServer()
    {
        var (service, _) = Create(
            (HttpStatusCode.OK, Body("partial", remark: "runtime error: Query timed out in \\\"query\\\" at line 1 after 181 seconds.")),
            (HttpStatusCode.OK, Body("complete")));

        Assert.Contains("complete", await service.QueryAsync(Query));
    }

    [Fact]
    public async Task OnlyBrokenAnswersIsNoAnswer()
    {
        var (service, _) = Create((HttpStatusCode.OK, DatabaseDown), (HttpStatusCode.InternalServerError, ""));

        Assert.Null(await service.QueryAsync(Query));
    }

    [Fact]
    public async Task AServerThatIsBehindIsPassedOver()
    {
        var (service, _) = Create((HttpStatusCode.OK, Body("old", 24 * 150)), (HttpStatusCode.OK, Body("recent", 2)));

        Assert.Contains("recent", await service.QueryAsync(Query));
    }

    [Fact]
    public async Task WithoutARecentServerTheLeastOldAnswerIsUsed()
    {
        var (service, _) = Create(
            (HttpStatusCode.OK, Body("oldest", 24 * 150)),
            (HttpStatusCode.OK, Body("less old", 24 * 5)),
            (HttpStatusCode.TooManyRequests, ""));

        Assert.Contains("less old", await service.QueryAsync(Query));
    }

    [Fact]
    public async Task AHistoricQueryIsNotJudgedByItsDate()
    {
        var (service, asked) = Create((HttpStatusCode.OK, Body("history", 24 * 1000)), (HttpStatusCode.OK, Body("other")));

        Assert.Contains("history", await service.QueryAsync("[out:json][date:\"2024-01-01T00:00:00Z\"];node(1);out body;"));
        Assert.Single(asked);
    }

    private sealed class Handler(Func<HttpRequestMessage, HttpResponseMessage> answer) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(answer(request));
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }
}
