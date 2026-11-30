using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OV_DB.Mcp;
using OV_DB.Mcp.Changes;
using OV_DB.Services;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Controllers;

/// <summary>
/// The profile page's side of the MCP server: a user's personal access tokens. Signed in through the
/// app as usual (the JWT) — a token cannot be used to mint or revoke tokens.
/// </summary>
[Route("api/[controller]")]
[ApiController]
[Authorize]
public class McpTokensController(IMcpTokenService tokenService, IFeatureService featureService) : ControllerBase
{
    [HttpGet]
    public async Task<ActionResult<List<McpTokenDTO>>> List(CancellationToken cancellationToken)
    {
        if (!featureService.Mcp)
        {
            return NotFound();
        }
        var tokens = await tokenService.ListAsync(User.GetUserId(), cancellationToken);
        return Ok(tokens.Select(McpTokenDTO.From).ToList());
    }

    [HttpPost]
    public async Task<ActionResult<CreatedMcpTokenDTO>> Create([FromBody] CreateMcpTokenDTO request, CancellationToken cancellationToken)
    {
        if (!featureService.Mcp)
        {
            return NotFound();
        }
        try
        {
            // Read-only unless asked for: only a token made with write access sees the tools that change data.
            var (info, token) = await tokenService.CreateAsync(User.GetUserId(), request?.Name, canWrite: request?.CanWrite == true, cancellationToken,
                confirmInClient: request?.ConfirmInClient == true);
            var created = new CreatedMcpTokenDTO { Token = token };
            McpTokenDTO.Fill(created, info);
            return Ok(created);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(exception.Message);
        }
    }

    /// <summary>What assistants prepared, saved and undid for this user through the MCP server, newest first.</summary>
    [HttpGet("changes")]
    public async Task<ActionResult<List<McpChangeDTO>>> Changes([FromServices] McpChangeService changes, CancellationToken cancellationToken)
    {
        if (!featureService.Mcp)
        {
            return NotFound();
        }
        var userId = User.GetUserId();
        var rows = await changes.ListAsync(userId, 50, cancellationToken);
        return Ok(rows.Select(change => new McpChangeDTO
        {
            Id = change.Id,
            Kind = change.Kind,
            Status = changes.StatusOf(change),
            Summary = McpChangeService.PreviewOf(change).Summary,
            // Also for a token revoked since: the log says who made a change, not who still can.
            TokenName = change.Token?.Name,
            CreatedAt = DateTime.SpecifyKind(change.CreatedAt, DateTimeKind.Utc),
            AppliedAt = change.AppliedAt is { } applied ? DateTime.SpecifyKind(applied, DateTimeKind.Utc) : null,
            UndoneAt = change.UndoneAt is { } undone ? DateTime.SpecifyKind(undone, DateTimeKind.Utc) : null
        }).ToList());
    }

    [HttpDelete("{id:int}")]
    public async Task<ActionResult> Revoke(int id, CancellationToken cancellationToken)
    {
        if (!featureService.Mcp)
        {
            return NotFound();
        }
        return await tokenService.RevokeAsync(User.GetUserId(), id, cancellationToken) ? NoContent() : NotFound();
    }

    public class CreateMcpTokenDTO
    {
        public string Name { get; set; }
        public bool CanWrite { get; set; }
        public bool ConfirmInClient { get; set; }
    }

    public class McpTokenDTO
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Prefix { get; set; }
        public bool CanWrite { get; set; }
        public bool ConfirmInClient { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? LastUsedAt { get; set; }

        public static McpTokenDTO From(McpTokenInfo info) => Fill(new McpTokenDTO(), info);

        public static McpTokenDTO Fill(McpTokenDTO dto, McpTokenInfo info)
        {
            dto.Id = info.Id;
            dto.Name = info.Name;
            dto.Prefix = info.Prefix;
            dto.CanWrite = info.CanWrite;
            dto.ConfirmInClient = info.ConfirmInClient;
            // Stored as UTC, but read back without a kind: say so, or the browser takes it for local time.
            dto.CreatedAt = DateTime.SpecifyKind(info.CreatedAt, DateTimeKind.Utc);
            dto.LastUsedAt = info.LastUsedAt is { } used ? DateTime.SpecifyKind(used, DateTimeKind.Utc) : null;
            return dto;
        }
    }

    public class McpChangeDTO
    {
        public Guid Id { get; set; }
        public string Kind { get; set; }
        /// <summary>prepared, expired, applied, undone or failed.</summary>
        public string Status { get; set; }
        public string Summary { get; set; }
        public string TokenName { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? AppliedAt { get; set; }
        public DateTime? UndoneAt { get; set; }
    }

    public class CreatedMcpTokenDTO : McpTokenDTO
    {
        /// <summary>The secret itself. Returned here and never again.</summary>
        public string Token { get; set; }
    }
}
