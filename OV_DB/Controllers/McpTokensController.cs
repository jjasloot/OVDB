using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using OV_DB.Mcp;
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
        if (request?.CanWrite == true)
        {
            // The server has no tools that change data yet. Refused rather than stored, so a token
            // made today cannot quietly gain write access the day those tools arrive.
            return BadRequest("Write access is not available yet: the MCP server is read-only.");
        }
        try
        {
            var (info, token) = await tokenService.CreateAsync(User.GetUserId(), request?.Name, canWrite: false, cancellationToken);
            var created = new CreatedMcpTokenDTO { Token = token };
            McpTokenDTO.Fill(created, info);
            return Ok(created);
        }
        catch (ArgumentException exception)
        {
            return BadRequest(exception.Message);
        }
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
    }

    public class McpTokenDTO
    {
        public int Id { get; set; }
        public string Name { get; set; }
        public string Prefix { get; set; }
        public bool CanWrite { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? LastUsedAt { get; set; }

        public static McpTokenDTO From(McpTokenInfo info) => Fill(new McpTokenDTO(), info);

        public static McpTokenDTO Fill(McpTokenDTO dto, McpTokenInfo info)
        {
            dto.Id = info.Id;
            dto.Name = info.Name;
            dto.Prefix = info.Prefix;
            dto.CanWrite = info.CanWrite;
            // Stored as UTC, but read back without a kind: say so, or the browser takes it for local time.
            dto.CreatedAt = DateTime.SpecifyKind(info.CreatedAt, DateTimeKind.Utc);
            dto.LastUsedAt = info.LastUsedAt is { } used ? DateTime.SpecifyKind(used, DateTimeKind.Utc) : null;
            return dto;
        }
    }

    public class CreatedMcpTokenDTO : McpTokenDTO
    {
        /// <summary>The secret itself. Returned here and never again.</summary>
        public string Token { get; set; }
    }
}
