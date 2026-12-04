import { resolve } from "node:path"
import tailwindcss from "@tailwindcss/vite"
import react from "@vitejs/plugin-react"
import { defineConfig } from "vite"

// UI and API share one origin: the browser only ever talks to this server, which
// forwards /api to the Foreman API. The session cookie is then first-party and
// SameSite=Strict, and no CORS is needed. Production does the same with a
// reverse proxy.
//
// The Host header is passed through unchanged (changeOrigin: false); the API
// takes its public origin from configuration (Auth:PublicOrigin), not from it.
export default defineConfig({
  plugins: [react(), tailwindcss()],
  resolve: {
    alias: {
      "@": resolve(import.meta.dirname, "./src"),
    },
  },
  server: {
    port: 5177,
    strictPort: true,
    proxy: {
      "/api": {
        target: "http://localhost:5200",
        changeOrigin: false,
        // The daemon's tunnel (/api/worker/tunnel) is a WebSocket.
        ws: true,
      },
      // OAuth discovery for AI clients (MCP), served by the API.
      "/.well-known/oauth-": {
        target: "http://localhost:5200",
        changeOrigin: false,
      },
    },
  },
})
