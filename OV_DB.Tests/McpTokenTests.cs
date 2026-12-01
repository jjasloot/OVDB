#nullable disable
using System.Security.Claims;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using OV_DB.Extensions;
using OV_DB.Mcp;
using OVDB_database.Database;

namespace OV_DB.Tests;

/// <summary>
/// A personal access token is the only way in to <c>/mcp</c>. What it must never do: outlive its
/// revocation, be recoverable from the database, or carry more than its owner granted — an
/// administrator's token included.
/// </summary>
public class McpTokenTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = new(2026, 11, 29, 12, 0, 0, TimeSpan.Zero);
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static async Task<(McpTokenService Service, OVDBDatabaseContext Context, Clock Clock)> SetUpAsync()
    {
        var context = await McpTestData.SeedAsync();
        var clock = new Clock();
        return (new McpTokenService(context, clock), context, clock);
    }

    [Fact]
    public async Task TheSecretIsReturnedOnceAndOnlyItsHashIsStored()
    {
        var (service, context, _) = await SetUpAsync();

        var (info, token) = await service.CreateAsync(McpTestData.Me, "  Claude Code laptop ", canWrite: false);

        Assert.StartsWith(McpTokenService.TokenPrefix, token);
        Assert.Equal("Claude Code laptop", info.Name);
        var row = await context.McpTokens.SingleAsync();
        Assert.Equal(McpTokenService.Hash(token), row.TokenHash);
        Assert.DoesNotContain(token, new[] { row.TokenHash, row.Prefix, row.Name });
        // Enough of the token to recognise it in a list, and no more.
        Assert.StartsWith(row.Prefix, token);
        Assert.True(row.Prefix.Length < token.Length / 2);
    }

    [Fact]
    public async Task TwoTokensNeverShareASecret()
    {
        var (service, _, _) = await SetUpAsync();

        var first = await service.CreateAsync(McpTestData.Me, "one", false);
        var second = await service.CreateAsync(McpTestData.Me, "two", false);

        Assert.NotEqual(first.Token, second.Token);
    }

    [Fact]
    public async Task AValidTokenResolvesToItsOwner()
    {
        var (service, _, _) = await SetUpAsync();
        var (_, token) = await service.CreateAsync(McpTestData.Someone, "theirs", false);

        var row = await service.ValidateAsync(token);

        Assert.Equal(McpTestData.Someone, row.UserId);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("ovdb_pat_")]
    [InlineData("ovdb_pat_definitely-not-a-real-token")]
    [InlineData("eyJhbGciOiJIUzI1NiJ9.e30.signature")]
    public async Task AnythingElseIsRefused(string presented)
    {
        var (service, _, _) = await SetUpAsync();
        await service.CreateAsync(McpTestData.Me, "real", false);

        Assert.Null(await service.ValidateAsync(presented));
    }

    [Fact]
    public async Task ARevokedTokenStopsWorkingAndLeavesTheList()
    {
        var (service, _, _) = await SetUpAsync();
        var (info, token) = await service.CreateAsync(McpTestData.Me, "laptop", false);

        Assert.True(await service.RevokeAsync(McpTestData.Me, info.Id));

        Assert.Null(await service.ValidateAsync(token));
        Assert.Empty(await service.ListAsync(McpTestData.Me));
    }

    [Fact]
    public async Task NobodyCanRevokeOrSeeSomeoneElsesToken()
    {
        var (service, _, _) = await SetUpAsync();
        var (info, token) = await service.CreateAsync(McpTestData.Me, "mine", false);

        Assert.False(await service.RevokeAsync(McpTestData.Someone, info.Id));

        Assert.Empty(await service.ListAsync(McpTestData.Someone));
        Assert.NotNull(await service.ValidateAsync(token));
    }

    [Fact]
    public async Task LastUsedIsRecordedButNotOnEveryCall()
    {
        var (service, context, clock) = await SetUpAsync();
        var (_, token) = await service.CreateAsync(McpTestData.Me, "laptop", false);

        await service.ValidateAsync(token);
        var firstUse = (await context.McpTokens.SingleAsync()).LastUsedAt;
        clock.Now += TimeSpan.FromMinutes(1);
        await service.ValidateAsync(token);
        var aMinuteLater = (await context.McpTokens.SingleAsync()).LastUsedAt;
        clock.Now += TimeSpan.FromMinutes(10);
        await service.ValidateAsync(token);
        var muchLater = (await context.McpTokens.SingleAsync()).LastUsedAt;

        Assert.NotNull(firstUse);
        Assert.Equal(firstUse, aMinuteLater);
        Assert.True(muchLater > firstUse);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("   ")]
    public async Task ATokenNeedsAName(string name)
    {
        var (service, _, _) = await SetUpAsync();

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(McpTestData.Me, name, false));
    }

    [Fact]
    public async Task ANameThatIsTooLongIsRefused()
    {
        var (service, _, _) = await SetUpAsync();

        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.CreateAsync(McpTestData.Me, new string('x', McpTokenService.MaxNameLength + 1), false));
    }

    [Fact]
    public async Task TheNumberOfActiveTokensIsCappedAndRevokingFreesASlot()
    {
        var (service, _, _) = await SetUpAsync();
        var last = 0;
        for (var i = 0; i < McpTokenService.MaxActiveTokensPerUser; i++)
        {
            last = (await service.CreateAsync(McpTestData.Me, $"token {i}", false)).Info.Id;
        }

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateAsync(McpTestData.Me, "one too many", false));
        // Someone else's tokens do not count against mine.
        await service.CreateAsync(McpTestData.Someone, "theirs", false);

        await service.RevokeAsync(McpTestData.Me, last);
        await service.CreateAsync(McpTestData.Me, "fits again", false);
    }

    // ---- the authentication scheme -------------------------------------------------------------

    private static async Task<AuthenticateResult> AuthenticateAsync(OVDBDatabaseContext context, Action<HttpRequest> request)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(context);
        services.AddSingleton(TimeProvider.System);
        services.AddScoped<IMcpTokenService, McpTokenService>();
        services.AddAuthentication()
            .AddScheme<AuthenticationSchemeOptions, McpTokenAuthenticationHandler>(McpTokenAuthenticationHandler.SchemeName, null);
        var httpContext = new DefaultHttpContext { RequestServices = services.BuildServiceProvider() };
        request(httpContext.Request);
        return await httpContext.AuthenticateAsync(McpTokenAuthenticationHandler.SchemeName);
    }

    [Fact]
    public async Task ThePrincipalIsTheTokensOwner_AndNeverAnAdministrator()
    {
        var (service, context, _) = await SetUpAsync();
        // McpTestData.Me is an administrator in the app.
        var (info, token) = await service.CreateAsync(McpTestData.Me, "admin's laptop", canWrite: false);

        var result = await AuthenticateAsync(context, r => r.Headers.Authorization = "Bearer " + token);

        Assert.True(result.Succeeded);
        Assert.Equal(McpTestData.Me, result.Principal.GetUserId());
        Assert.False(result.Principal.IsAdmin());
        Assert.DoesNotContain(result.Principal.Claims, c => c.Type == "admin");
        Assert.Equal(info.Id.ToString(), result.Principal.FindFirstValue(McpTokenAuthenticationHandler.TokenIdClaim));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WriteScopeIsOnlyOnATokenThatWasGrantedIt(bool canWrite)
    {
        var (service, context, _) = await SetUpAsync();
        var (_, token) = await service.CreateAsync(McpTestData.Me, "laptop", canWrite);

        var result = await AuthenticateAsync(context, r => r.Headers.Authorization = "Bearer " + token);

        Assert.Equal(canWrite, result.Principal.HasClaim(McpTokenAuthenticationHandler.ScopeClaim, McpTokenAuthenticationHandler.WriteScope));
    }

    [Fact]
    public async Task ARevokedTokenFailsAuthentication()
    {
        var (service, context, _) = await SetUpAsync();
        var (info, token) = await service.CreateAsync(McpTestData.Me, "laptop", false);
        await service.RevokeAsync(McpTestData.Me, info.Id);

        var result = await AuthenticateAsync(context, r => r.Headers.Authorization = "Bearer " + token);

        Assert.False(result.Succeeded);
        Assert.NotNull(result.Failure);
    }

    [Fact]
    public async Task TheAppsOwnJwtIsNotAccepted()
    {
        var (_, context, _) = await SetUpAsync();

        var result = await AuthenticateAsync(context, r => r.Headers.Authorization = "Bearer eyJhbGciOiJIUzI1NiJ9.eyJzdWIiOiIxIn0.sig");

        Assert.False(result.Succeeded);
    }

    [Fact]
    public async Task ATokenInTheUrlIsIgnored()
    {
        // Query strings end up in proxy and access logs, so the header is the only place it is read.
        var (service, context, _) = await SetUpAsync();
        var (_, token) = await service.CreateAsync(McpTestData.Me, "laptop", false);

        var result = await AuthenticateAsync(context, r => r.QueryString = new QueryString("?api_key=" + token + "&access_token=" + token));

        Assert.False(result.Succeeded);
    }
}

/// <summary>The profile page's endpoints: only for the signed-in user, and only while the feature is on.</summary>
public class McpTokensControllerTests
{
    private static async Task<(OV_DB.Controllers.McpTokensController Controller, OVDBDatabaseContext Context)> SetUpAsync(bool enabled = true)
    {
        var context = await McpTestData.SeedAsync();
        var features = new Moq.Mock<OV_DB.Services.IFeatureService>();
        features.SetupGet(f => f.Mcp).Returns(enabled);
        var controller = new OV_DB.Controllers.McpTokensController(new McpTokenService(context, TimeProvider.System), features.Object)
        {
            ControllerContext = new Microsoft.AspNetCore.Mvc.ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = McpTestData.As(McpTestData.Me) }
            }
        };
        return (controller, context);
    }

    [Fact]
    public async Task CreatingReturnsTheSecretOnce_AndListingNeverDoes()
    {
        var (controller, _) = await SetUpAsync();

        var created = await controller.Create(new() { Name = "laptop" }, default);
        var listed = await controller.List(default);

        var token = Assert.IsType<OV_DB.Controllers.McpTokensController.CreatedMcpTokenDTO>(
            Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(created.Result).Value);
        Assert.StartsWith(McpTokenService.TokenPrefix, token.Token);
        Assert.Equal(DateTimeKind.Utc, token.CreatedAt.Kind);
        var list = Assert.IsType<List<OV_DB.Controllers.McpTokensController.McpTokenDTO>>(
            Assert.IsType<Microsoft.AspNetCore.Mvc.OkObjectResult>(listed.Result).Value);
        // The list's type has no field for the secret at all.
        Assert.Equal(typeof(OV_DB.Controllers.McpTokensController.McpTokenDTO), Assert.Single(list).GetType());
    }

    [Fact]
    public async Task ATokenCanWriteOnlyWhenItWasMadeTo()
    {
        var (controller, context) = await SetUpAsync();

        await controller.Create(new() { Name = "reads" }, default);
        await controller.Create(new() { Name = "writes", CanWrite = true }, default);

        Assert.False(context.McpTokens.Single(t => t.Name == "reads").CanWrite);
        Assert.True(context.McpTokens.Single(t => t.Name == "writes").CanWrite);
    }

    [Fact]
    public async Task AskingInTheAppIsChosenPerToken_AndOnlyMeansSomethingWithWriteAccess()
    {
        var (controller, context) = await SetUpAsync();

        await controller.Create(new() { Name = "asks", CanWrite = true, ConfirmInClient = true }, default);
        await controller.Create(new() { Name = "chat", CanWrite = true }, default);
        await controller.Create(new() { Name = "reads", ConfirmInClient = true }, default);

        Assert.True(context.McpTokens.Single(t => t.Name == "asks").ConfirmInClient);
        Assert.False(context.McpTokens.Single(t => t.Name == "chat").ConfirmInClient);
        // Without write access there is nothing to confirm.
        Assert.False(context.McpTokens.Single(t => t.Name == "reads").ConfirmInClient);
    }

    [Fact]
    public async Task ABadNameIsABadRequestWithTheReason()
    {
        var (controller, _) = await SetUpAsync();

        var result = await controller.Create(new() { Name = "  " }, default);

        Assert.Contains("name", (string)Assert.IsType<Microsoft.AspNetCore.Mvc.BadRequestObjectResult>(result.Result).Value);
    }

    [Fact]
    public async Task SwitchedOffEveryEndpointIsNotFound()
    {
        var (controller, context) = await SetUpAsync(enabled: false);

        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>((await controller.List(default)).Result);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>((await controller.Create(new() { Name = "laptop" }, default)).Result);
        Assert.IsType<Microsoft.AspNetCore.Mvc.NotFoundResult>(await controller.Revoke(1, default));
        Assert.Empty(context.McpTokens);
    }
}
