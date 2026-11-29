#nullable enable
using Microsoft.EntityFrameworkCore;
using ModelContextProtocol;
using OVDB_database.Database;
using OVDB_database.Models;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Changes;

/// <summary>
/// The changes an assistant prepared, applied or undid: storing them, finding one again, and
/// saying where it stands. What a change does is up to its kind (<see cref="AddTripChange"/>).
/// </summary>
public class McpChangeService(OVDBDatabaseContext dbContext, TimeProvider timeProvider)
{
    /// <summary>A preview is a statement about the data as it was; after this long it is prepared again.</summary>
    public static readonly TimeSpan PrepareLifetime = TimeSpan.FromMinutes(15);
    /// <summary>How long an applied change can be undone through the server.</summary>
    public static readonly TimeSpan UndoWindow = TimeSpan.FromDays(7);

    public DateTime Now => timeProvider.GetUtcNow().UtcDateTime;

    public async Task<McpChange> StoreAsync(int userId, int? tokenId, string kind, object request, ChangePreview preview, CancellationToken cancellationToken)
    {
        var now = Now;
        var change = new McpChange
        {
            Id = Guid.NewGuid(),
            UserId = userId,
            TokenId = tokenId,
            Kind = kind,
            Request = JsonSerializer.Serialize(request),
            Preview = JsonSerializer.Serialize(preview, McpSetup.JsonOptions),
            Status = McpChangeStatus.Prepared,
            CreatedAt = now,
            ExpiresAt = now + PrepareLifetime
        };
        dbContext.McpChanges.Add(change);
        await dbContext.SaveChangesAsync(cancellationToken);
        return change;
    }

    /// <summary>The user's own change with this id, tracked.</summary>
    /// <exception cref="McpException">There is none: unknown, malformed, or someone else's.</exception>
    public async Task<McpChange> FindAsync(int userId, string? changeId, CancellationToken cancellationToken)
    {
        // Someone else's change is reported exactly like one that does not exist.
        var change = Guid.TryParse(changeId?.Trim(), out var id)
            ? await dbContext.McpChanges.SingleOrDefaultAsync(c => c.Id == id && c.UserId == userId, cancellationToken)
            : null;
        return change ?? throw new McpException($"There is no change '{changeId}'. A change id comes from a prepare_ tool; list_changes shows the recent ones.");
    }

    public Task SaveAsync(CancellationToken cancellationToken) => dbContext.SaveChangesAsync(cancellationToken);

    /// <summary>
    /// Runs a write as one unit: everything it saves is committed together or not at all. The work
    /// may run more than once (the database's retry on a dropped connection), so it starts from a
    /// clean slate each time and must re-read whatever it needs.
    /// </summary>
    public async Task<T> InTransactionAsync<T>(Func<Task<T>> work, CancellationToken cancellationToken)
    {
        var strategy = dbContext.Database.CreateExecutionStrategy();
        return await strategy.ExecuteAsync(async () =>
        {
            dbContext.ChangeTracker.Clear();
            // The in-memory provider of the tests has no transactions; the real database does.
            await using var transaction = dbContext.Database.IsRelational()
                ? await dbContext.Database.BeginTransactionAsync(cancellationToken)
                : null;
            var result = await work();
            if (transaction != null)
            {
                await transaction.CommitAsync(cancellationToken);
            }
            return result;
        });
    }

    public async Task<List<McpChange>> ListAsync(int userId, int limit, CancellationToken cancellationToken) =>
        await dbContext.McpChanges.AsNoTracking()
            .Include(c => c.Token)
            .Where(c => c.UserId == userId)
            .OrderByDescending(c => c.CreatedAt)
            .Take(limit)
            .ToListAsync(cancellationToken);

    /// <summary>Where a change stands, in the words the tools use. A prepared change past its time reads as expired; no job has to flip it.</summary>
    public string StatusOf(McpChange change) => change.Status switch
    {
        McpChangeStatus.Prepared => change.ExpiresAt <= Now ? "expired" : "prepared",
        McpChangeStatus.Applied => "applied",
        McpChangeStatus.Undone => "undone",
        _ => "failed"
    };

    /// <summary>Until when an applied change can be undone; null when it cannot (any more).</summary>
    public DateTime? UndoUntil(McpChange change) =>
        change is { Status: McpChangeStatus.Applied, AppliedAt: { } applied } && applied + UndoWindow > Now ? applied + UndoWindow : null;

    public static ChangePreview PreviewOf(McpChange change) =>
        JsonSerializer.Deserialize<ChangePreview>(change.Preview, McpSetup.JsonOptions) ?? new ChangePreview();

    public static string Utc(DateTime value) => value.ToString("yyyy-MM-dd'T'HH:mm'Z'", CultureInfo.InvariantCulture);
    public static string? Utc(DateTime? value) => value is { } time ? Utc(time) : null;
}
