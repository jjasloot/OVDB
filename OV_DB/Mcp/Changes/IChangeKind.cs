#nullable enable
using OV_DB.Mcp.Tools;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;

namespace OV_DB.Mcp.Changes;

/// <summary>
/// One kind of change: how its stored request is applied and how that is taken back. The request
/// and result are the JSON a <c>prepare_</c> tool and <see cref="ApplyAsync"/> stored with the change.
/// </summary>
public interface IChangeKind
{
    string Kind { get; }

    /// <summary>The stations the preview proposed to mark: applying may mark these and no others.</summary>
    IReadOnlyList<int> ProposedStations(string requestJson);

    /// <summary>
    /// Saves the change. Runs inside the caller's transaction, after checking again what the
    /// preview checked: the data may have moved on.
    /// </summary>
    /// <returns>The JSON to keep as the change's result, and what to tell the model.</returns>
    /// <exception cref="ModelContextProtocol.McpException">It can no longer be applied; nothing was written.</exception>
    Task<(string ResultJson, AppliedChange Output)> ApplyAsync(int userId, string requestJson, IReadOnlyCollection<int> markStations, CancellationToken cancellationToken);

    /// <summary>Why this change can no longer be undone, or null when it can. Writes nothing.</summary>
    Task<string?> UndoRefusalAsync(int userId, string resultJson, CancellationToken cancellationToken);

    /// <summary>Takes the change back, inside the caller's transaction. Only after <see cref="UndoRefusalAsync"/> said it may.</summary>
    /// <returns>One line on what was undone.</returns>
    Task<string> UndoAsync(int userId, string resultJson, CancellationToken cancellationToken);
}
