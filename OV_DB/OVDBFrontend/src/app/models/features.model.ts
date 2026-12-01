/** Optional features the signed-in user may see; resolved server-side. */
export interface Features {
  achievements: boolean;
  /** The MCP server is switched on, so the profile page offers access tokens for it. */
  mcp: boolean;
}
