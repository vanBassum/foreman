import { apiFetch } from "./api"

/* -------------------------------------------------------------------------- */
/*  Connecting your own AI (Claude, ChatGPT…) to Foreman over MCP. The client     */
/*  signs in through the browser (OAuth): the consent screen is /connect.      */
/* -------------------------------------------------------------------------- */

/** An AI client that registered itself to connect. */
export interface AiClient {
  clientId: string
  clientName: string
  redirectUris: string[]
}

/** A client you allowed: it reads and writes as you, until it expires or you revoke it. */
export interface AiConnection {
  id: string
  name: string
  createdAt: string
  expiresAt: string
  lastUsedAt: string | null
}

export const aiApi = {
  client: (clientId: string) =>
    apiFetch<AiClient>(`/api/oauth/clients/${encodeURIComponent(clientId)}`),
  authorize: (request: {
    clientId: string
    redirectUri: string
    codeChallenge: string
    codeChallengeMethod: "S256"
    state: string | null
  }) =>
    apiFetch<{ redirectUrl: string }>("/api/oauth/authorize", {
      method: "POST",
      body: request,
    }),
  connections: () => apiFetch<AiConnection[]>("/api/ai-connections"),
  revoke: (id: string) =>
    apiFetch<void>(`/api/ai-connections/${encodeURIComponent(id)}`, {
      method: "DELETE",
    }),
}

/** The MCP server's address, as AI clients reach it. */
export const mcpUrl = () => `${window.location.origin}/api/mcp`
