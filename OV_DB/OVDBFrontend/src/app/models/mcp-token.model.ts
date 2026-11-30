/** A personal access token for OVDB's MCP server, as listed on the profile page. */
export interface McpToken {
  id: number;
  name: string;
  /** The first characters of the token, to recognise it by; the token itself is never listed. */
  prefix: string;
  canWrite: boolean;
  /** With write access: the user's AI app also asks before each change is saved. */
  confirmInClient: boolean;
  createdAt: string;
  lastUsedAt: string | null;
}

export interface CreateMcpToken {
  name: string;
  canWrite: boolean;
  confirmInClient: boolean;
}

/** The answer to creating a token: the only time the server sends the token itself. */
export interface CreatedMcpToken extends McpToken {
  token: string;
}

/** Where a change an assistant prepared stands. */
export type McpChangeStatus = 'prepared' | 'expired' | 'applied' | 'undone' | 'failed';

/** One entry of the log of what assistants prepared, saved and undid through the MCP server. */
export interface McpChange {
  id: string;
  kind: string;
  status: McpChangeStatus;
  /** One line, in English, written by the server: what the change is. */
  summary: string;
  /** The token that made it; null when that token's row is gone. */
  tokenName: string | null;
  createdAt: string;
  appliedAt: string | null;
  undoneAt: string | null;
}
