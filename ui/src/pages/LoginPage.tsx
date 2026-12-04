import { useEffect } from "react"
import { useTranslation } from "react-i18next"
import { useNavigate, useSearchParams } from "react-router-dom"

import { AppLogo } from "@/components/AppLogo"
import { Button } from "@/components/ui/button"
import { Card, CardContent } from "@/components/ui/card"
import type { TranslationKey } from "@/i18n"
import { safeReturnUrl } from "@/lib/api"
import { useAuth } from "@/providers/AuthProvider"

const KNOWN_ERRORS = new Set([
  "email_unverified",
  "account_disabled",
  "email_in_use",
  "conflict",
  "cancelled",
  "login_failed",
  "login_unavailable",
])

/**
 * Foreman has no sign-in screen of its own: Authentik has. This page sends the
 * browser straight on to it, and only stays when there is something to say:
 * a sign-in that failed, or a sign-out. Going on after a sign-out would sign
 * the user in again at once, as their Authentik session is still there.
 */
export default function LoginPage() {
  const { t } = useTranslation()
  const { ready, user, login } = useAuth()
  const navigate = useNavigate()
  const [searchParams] = useSearchParams()
  const returnUrl = safeReturnUrl(searchParams.get("returnUrl"))
  const errorCode = searchParams.get("error")
  const signedOut = searchParams.has("signedOut")
  const stay = errorCode !== null || signedOut

  useEffect(() => {
    if (!ready) return
    if (user) navigate(returnUrl, { replace: true })
    else if (!stay) login(returnUrl)
  }, [ready, user, stay, returnUrl, navigate, login])

  // Only our own texts for our own codes: the query string is never rendered.
  const message: TranslationKey = errorCode
    ? KNOWN_ERRORS.has(errorCode)
      ? (`login.error.${errorCode}` as TranslationKey)
      : "login.error.unknown"
    : "login.signedOut"

  if (!stay) {
    return (
      <div className="flex h-svh items-center justify-center text-sm text-muted-foreground">
        {t("login.redirecting")}
      </div>
    )
  }

  return (
    <div className="flex min-h-svh flex-col items-center justify-center gap-6 bg-muted p-6 md:p-10">
      <div className="flex w-full max-w-sm flex-col gap-6">
        <a href="/" className="flex items-center gap-2 self-center font-medium">
          <AppLogo />
          {t("app.name")}
        </a>
        <Card>
          <CardContent className="flex flex-col items-center gap-4 text-center">
            <p
              role={errorCode ? "alert" : undefined}
              className={errorCode ? "text-sm text-destructive" : "text-sm"}
            >
              {t(message)}
            </p>
            <Button disabled={!ready} onClick={() => login(returnUrl)}>
              {t("login.signIn")}
            </Button>
          </CardContent>
        </Card>
      </div>
    </div>
  )
}
