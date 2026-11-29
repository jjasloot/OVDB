/** A personal access token for OVDB's MCP server, as listed on the profile page. */
export interface McpToken {
  id: number;
  name: string;
  /** The first characters of the token, to recognise it by; the token itself is never listed. */
  prefix: string;
  canWrite: boolean;
  createdAt: string;
  lastUsedAt: string | null;
}

export interface CreateMcpToken {
  name: string;
  canWrite: boolean;
}

/** The answer to creating a token: the only time the server sends the token itself. */
export interface CreatedMcpToken extends McpToken {
  token: string;
}
