using Microsoft.EntityFrameworkCore;
using System;
using System.ComponentModel.DataAnnotations;

namespace OVDB_database.Models
{
    public enum McpChangeStatus
    {
        /// <summary>Validated and shown, nothing written yet. Lapses at <see cref="McpChange.ExpiresAt"/>.</summary>
        Prepared = 0,
        Applied = 1,
        Undone = 2,
        /// <summary>Applying it failed; nothing was written.</summary>
        Failed = 4
    }

    /// <summary>
    /// A change an AI assistant prepared through the MCP server, and what became of it. Every write
    /// goes through one: prepared (validated and previewed, nothing written), then applied, and
    /// possibly undone. The table is also the audit log of what an assistant changed.
    /// </summary>
    [Index(nameof(UserId), nameof(CreatedAt))]
    public class McpChange
    {
        [Key]
        public Guid Id { get; set; }
        public int UserId { get; set; }
        public User User { get; set; }
        /// <summary>The access token that prepared it. Null once that token's row is gone.</summary>
        public int? TokenId { get; set; }
        public McpToken Token { get; set; }
        /// <summary>What kind of change: decides how it is applied and undone.</summary>
        [Required]
        [MaxLength(40)]
        public string Kind { get; set; }
        /// <summary>What was asked for, as JSON. Plain text, not a JSON column: nothing queries inside it.</summary>
        [Required]
        public string Request { get; set; }
        /// <summary>What the user was shown before applying, as JSON.</summary>
        [Required]
        public string Preview { get; set; }
        /// <summary>After applying: the ids it created and the prior values its undo needs, as JSON.</summary>
        public string Result { get; set; }
        /// <summary>
        /// Checked on every update: two calls applying the same change at once cannot both win — the
        /// second finds the status already moved on and its whole transaction is rolled back.
        /// </summary>
        [ConcurrencyCheck]
        public McpChangeStatus Status { get; set; }
        public DateTime CreatedAt { get; set; }
        /// <summary>A prepared change can be applied until then.</summary>
        public DateTime ExpiresAt { get; set; }
        public DateTime? AppliedAt { get; set; }
        public DateTime? UndoneAt { get; set; }
    }
}
