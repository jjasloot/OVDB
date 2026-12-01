using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.Net.Http.Headers;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Threading.Tasks;

namespace OV_DB.Mcp;

/// <summary>
/// Authenticates <c>/mcp</c> with a personal access token (<c>Authorization: Bearer ovdb_pat_…</c>).
/// A scheme of its own, deliberately: it does not accept the app's JWTs, and the app's own
/// endpoints (default scheme "bearer") do not accept these tokens.
/// </summary>
/// <remarks>
/// The principal carries the same user-id claim the app uses, so <c>User.GetUserId()</c> and every
/// ownership filter work unchanged. It never carries the <c>admin</c> claim, not even for an
/// administrator's token: nothing reached through MCP can take an admin path. The token is read
/// from the header only — a token in a URL ends up in proxy and access logs.
/// </remarks>
public class McpTokenAuthenticationHandler(
    IOptionsMonitor<AuthenticationSchemeOptions> options,
    ILoggerFactory logger,
    UrlEncoder encoder,
    IMcpTokenService tokenService)
    : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
{
    public const string SchemeName = "mcp";
    public const string TokenIdClaim = "mcp_token_id";
    public const string ScopeClaim = "mcp_scope";
    /// <summary>Set when the token's user wants their app to ask them before a change is saved.</summary>
    public const string ConfirmInClientClaim = "mcp_confirm_in_client";
    public const string WriteScope = "write";
    /// <summary>Policy for tools that change data: an MCP token that was granted write access.</summary>
    public const string WritePolicy = "McpWrite";

    private const string BearerPrefix = "Bearer ";

    // The tokens that have signed in, by hash, with their user: so the rate limiter, which runs
    // before authentication, can give a known token its user's budget and leave a made-up one to
    // its address's. Only grows with real tokens; cleared wholesale if that ever gets large.
    private static readonly ConcurrentDictionary<string, int> SignedIn = new();
    private const int MaxRemembered = 10_000;

    /// <summary>
    /// The rate-limit key for a request: the user of a token that has signed in before, or null —
    /// a token not seen yet, made up or revoked shares its address's budget.
    /// </summary>
    public static string? RateLimitKey(string? authorizationHeader)
    {
        if (string.IsNullOrEmpty(authorizationHeader) || !authorizationHeader.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        var presented = authorizationHeader[BearerPrefix.Length..].Trim();
        return presented.StartsWith(McpTokenService.TokenPrefix, StringComparison.Ordinal)
            && SignedIn.TryGetValue(McpTokenService.Hash(presented), out var userId)
                ? "user:" + userId.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : null;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        string header = Request.Headers.Authorization;
        if (string.IsNullOrEmpty(header) || !header.StartsWith(BearerPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return AuthenticateResult.NoResult();
        }

        var presented = header[BearerPrefix.Length..].Trim();
        if (!presented.StartsWith(McpTokenService.TokenPrefix, StringComparison.Ordinal))
        {
            // Something else's bearer token (the app's JWT, say). Not ours to judge.
            return AuthenticateResult.NoResult();
        }

        var token = await tokenService.ValidateAsync(presented, Context.RequestAborted);
        if (token == null)
        {
            SignedIn.TryRemove(McpTokenService.Hash(presented), out _);
            return AuthenticateResult.Fail("Unknown or revoked token.");
        }
        if (SignedIn.Count >= MaxRemembered)
        {
            SignedIn.Clear();
        }
        SignedIn[McpTokenService.Hash(presented)] = token.UserId;

        var claims = new List<Claim>
        {
            new(ClaimTypes.NameIdentifier, token.UserId.ToString(System.Globalization.CultureInfo.InvariantCulture)),
            new(TokenIdClaim, token.Id.ToString(System.Globalization.CultureInfo.InvariantCulture))
        };
        if (token.CanWrite)
        {
            claims.Add(new Claim(ScopeClaim, WriteScope));
        }
        if (token.CanWrite && token.ConfirmInClient)
        {
            claims.Add(new Claim(ConfirmInClientClaim, "true"));
        }

        var principal = new ClaimsPrincipal(new ClaimsIdentity(claims, SchemeName));
        return AuthenticateResult.Success(new AuthenticationTicket(principal, SchemeName));
    }

    protected override Task HandleChallengeAsync(AuthenticationProperties properties)
    {
        Response.StatusCode = 401;
        Response.Headers[HeaderNames.WWWAuthenticate] = "Bearer realm=\"OVDB MCP\"";
        return Task.CompletedTask;
    }
}
