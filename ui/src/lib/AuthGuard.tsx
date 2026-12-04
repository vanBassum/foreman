import type { ReactNode } from "react"
import { useTranslation } from "react-i18next"
import { Navigate, useLocation } from "react-router-dom"

import { useAuth } from "@/providers/AuthProvider"

/** Only for signed-in users; everyone else goes to /login with a way back. */
export function AuthGuard({ children }: { children: ReactNode }) {
  const { t } = useTranslation()
  const { ready, user } = useAuth()
  const location = useLocation()

  if (!ready) {
    return (
      <div className="flex h-svh items-center justify-center text-sm text-muted-foreground">
        {t("common.loading")}
      </div>
    )
  }

  if (!user) {
    const returnUrl = location.pathname + location.search + location.hash
    const target =
      returnUrl !== "/"
        ? `/login?returnUrl=${encodeURIComponent(returnUrl)}`
        : "/login"
    return <Navigate to={target} replace />
  }

  return <>{children}</>
}

/**
 * Hides admin screens from non-admins. Only cosmetic: the API enforces the
 * admin role on every admin endpoint by itself.
 */
export function AdminGuard({ children }: { children: ReactNode }) {
  const { user } = useAuth()
  if (!user?.isAdmin) return <Navigate to="/" replace />
  return <>{children}</>
}
