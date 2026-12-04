import {
  createContext,
  useCallback,
  useContext,
  useEffect,
  type ReactNode,
} from "react"
import { useQuery, useQueryClient } from "@tanstack/react-query"

import {
  ApiError,
  apiFetch,
  onUnauthorized,
  startLogin,
  type Me,
} from "@/lib/api"

interface AuthContextValue {
  /** False until the first /api/auth/me answer. */
  ready: boolean
  user: Me | null
  /** Navigates away to Authentik; comes back on `returnUrl`. */
  login: (returnUrl?: string) => void
  /** Ends the Foreman session; resolves to where to sign out at the provider too, or null. */
  logout: () => Promise<string | null>
}

const AuthContext = createContext<AuthContextValue | null>(null)

const ME_KEY = ["auth", "me"] as const

async function fetchMe(): Promise<Me | null> {
  try {
    return await apiFetch<Me>("/api/auth/me")
  } catch (error) {
    if (error instanceof ApiError && error.status === 401) return null
    throw error
  }
}

export function AuthProvider({ children }: { children: ReactNode }) {
  const queryClient = useQueryClient()
  const me = useQuery({
    queryKey: ME_KEY,
    queryFn: fetchMe,
    staleTime: Infinity,
    retry: false,
  })

  // A 401 anywhere means the session ended (logout elsewhere, expiry, blocked
  // account). Drop everything loaded for it; AuthGuard sends the user to /login.
  useEffect(
    () =>
      onUnauthorized(() => {
        if (queryClient.getQueryData(ME_KEY) == null) return
        queryClient.removeQueries({
          predicate: (query) => query.queryKey[0] !== "auth",
        })
        queryClient.setQueryData(ME_KEY, null)
      }),
    [queryClient]
  )

  const login = useCallback((returnUrl = "/") => startLogin(returnUrl), [])

  const logout = useCallback(async () => {
    try {
      const result = await apiFetch<{ endSessionUrl: string | null }>(
        "/api/auth/logout",
        { method: "POST" }
      )
      return result.endSessionUrl
    } catch {
      return null
    } finally {
      queryClient.clear()
      queryClient.setQueryData(ME_KEY, null)
    }
  }, [queryClient])

  return (
    <AuthContext.Provider
      value={{
        ready: me.status !== "pending",
        user: me.data ?? null,
        login,
        logout,
      }}
    >
      {children}
    </AuthContext.Provider>
  )
}

export function useAuth(): AuthContextValue {
  const context = useContext(AuthContext)
  if (!context) throw new Error("useAuth must be used within AuthProvider")
  return context
}
