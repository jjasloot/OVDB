using Microsoft.EntityFrameworkCore;
using System;
using System.ComponentModel.DataAnnotations;

namespace OVDB_database.Models
{
    /// <summary>
    /// A personal access token for the MCP server (<c>/mcp</c>), so an AI assistant can act as the
    /// user. Only the hash is stored: the token itself is shown once, when it is created.
    /// </summary>
    [Index(nameof(TokenHash), IsUnique = true)]
    [Index(nameof(UserId))]
    public class McpToken
    {
        [Key]
        public int Id { get; set; }
        public int UserId { get; set; }
        public User User { get; set; }
        /// <summary>The user's own label, e.g. "Claude Code laptop".</summary>
        [Required]
        [MaxLength(100)]
        public string Name { get; set; }
        /// <summary>SHA-256 of the token, as lowercase hex.</summary>
        [Required]
        [MaxLength(64)]
        public string TokenHash { get; set; }
        /// <summary>The start of the token, kept so the user can tell their tokens apart in a list.</summary>
        [Required]
        [MaxLength(32)]
        public string Prefix { get; set; }
        /// <summary>Read-only unless set: only then may the token use tools that change data.</summary>
        public bool CanWrite { get; set; }
        /// <summary>
        /// With write access: also have the user's AI app ask them before each change is saved, where
        /// the app can show such a question. Off by default, because some apps announce that they can
        /// and then decline every question unseen, which makes saving impossible.
        /// </summary>
        public bool ConfirmInClient { get; set; }
        public DateTime CreatedAt { get; set; }
        /// <summary>Updated at most once every few minutes, not on every call.</summary>
        public DateTime? LastUsedAt { get; set; }
        /// <summary>Set when revoked. The row stays, so a revoked token is recognised rather than unknown.</summary>
        public DateTime? RevokedAt { get; set; }
    }
}
