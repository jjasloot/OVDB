using Microsoft.EntityFrameworkCore;
using OVDB_database.Database;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp;

/// <summary>A token as its owner sees it in a list: everything but the secret.</summary>
public sealed record McpTokenInfo(int Id, string Name, string Prefix, bool CanWrite, DateTime CreatedAt, DateTime? LastUsedAt, bool ConfirmInClient = false);

public interface IMcpTokenService
{
    Task<IReadOnlyList<McpTokenInfo>> ListAsync(int userId, CancellationToken cancellationToken = default);
    /// <summary>Creates a token and returns it with its secret — the only time the secret exists outside the caller.</summary>
    /// <exception cref="ArgumentException">The name is unusable, or the user already has the maximum number of tokens.</exception>
    Task<(McpTokenInfo Info, string Token)> CreateAsync(int userId, string name, bool canWrite, CancellationToken cancellationToken = default, bool confirmInClient = false);
    Task<bool> RevokeAsync(int userId, int tokenId, CancellationToken cancellationToken = default);
    /// <summary>The token row for a presented secret, or null when it is unknown or revoked.</summary>
    Task<McpToken> ValidateAsync(string token, CancellationToken cancellationToken = default);
}

/// <summary>
/// Personal access tokens for the MCP server. A token is 32 random bytes behind a recognisable
/// prefix; only its SHA-256 is stored, which is enough for a secret with that much entropy (no
/// salt or slow hash needed: there is nothing to guess).
/// </summary>
public class McpTokenService(OVDBDatabaseContext dbContext, TimeProvider timeProvider) : IMcpTokenService
{
    public const string TokenPrefix = "ovdb_pat_";
    public const int MaxNameLength = 100;
    public const int MaxActiveTokensPerUser = 20;

    /// <summary>How many characters of the random part are kept readable, to tell tokens apart.</summary>
    private const int VisibleCharacters = 8;

    /// <summary>LastUsedAt is a hint for the user, not an audit trail: one write per token per interval.</summary>
    private static readonly TimeSpan LastUsedResolution = TimeSpan.FromMinutes(5);

    public async Task<IReadOnlyList<McpTokenInfo>> ListAsync(int userId, CancellationToken cancellationToken = default)
    {
        return await dbContext.McpTokens.AsNoTracking()
            .Where(t => t.UserId == userId && t.RevokedAt == null)
            .OrderByDescending(t => t.CreatedAt)
            .Select(t => new McpTokenInfo(t.Id, t.Name, t.Prefix, t.CanWrite, t.CreatedAt, t.LastUsedAt, t.ConfirmInClient))
            .ToListAsync(cancellationToken);
    }

    public async Task<(McpTokenInfo Info, string Token)> CreateAsync(int userId, string name, bool canWrite, CancellationToken cancellationToken = default, bool confirmInClient = false)
    {
        name = name?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            throw new ArgumentException("A token needs a name.");
        }
        if (name.Length > MaxNameLength)
        {
            throw new ArgumentException($"A token name can be at most {MaxNameLength} characters.");
        }
        var active = await dbContext.McpTokens.CountAsync(t => t.UserId == userId && t.RevokedAt == null, cancellationToken);
        if (active >= MaxActiveTokensPerUser)
        {
            throw new ArgumentException($"You already have {MaxActiveTokensPerUser} tokens. Revoke one you no longer use first.");
        }

        var secret = Base64Url(RandomNumberGenerator.GetBytes(32));
        var token = TokenPrefix + secret;
        var row = new McpToken
        {
            UserId = userId,
            Name = name,
            TokenHash = Hash(token),
            Prefix = TokenPrefix + secret[..VisibleCharacters],
            CanWrite = canWrite,
            // Asking in the app only means something for a token that can change data.
            ConfirmInClient = canWrite && confirmInClient,
            CreatedAt = timeProvider.GetUtcNow().UtcDateTime
        };
        dbContext.McpTokens.Add(row);
        await dbContext.SaveChangesAsync(cancellationToken);

        return (new McpTokenInfo(row.Id, row.Name, row.Prefix, row.CanWrite, row.CreatedAt, row.LastUsedAt, row.ConfirmInClient), token);
    }

    public async Task<bool> RevokeAsync(int userId, int tokenId, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.McpTokens
            .SingleOrDefaultAsync(t => t.Id == tokenId && t.UserId == userId && t.RevokedAt == null, cancellationToken);
        if (row == null)
        {
            return false;
        }
        row.RevokedAt = timeProvider.GetUtcNow().UtcDateTime;
        await dbContext.SaveChangesAsync(cancellationToken);
        return true;
    }

    public async Task<McpToken> ValidateAsync(string token, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(token) || !token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return null;
        }

        var hash = Hash(token);
        var row = await dbContext.McpTokens
            .SingleOrDefaultAsync(t => t.TokenHash == hash && t.RevokedAt == null, cancellationToken);
        if (row == null)
        {
            return null;
        }

        var now = timeProvider.GetUtcNow().UtcDateTime;
        if (row.LastUsedAt == null || now - row.LastUsedAt.Value >= LastUsedResolution)
        {
            row.LastUsedAt = now;
            await dbContext.SaveChangesAsync(cancellationToken);
        }
        return row;
    }

    internal static string Hash(string token) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(token)));

    private static string Base64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
