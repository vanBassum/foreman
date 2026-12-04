import { useTranslation } from "react-i18next"
import { useMutation, useQuery } from "@tanstack/react-query"
import { Bot } from "lucide-react"

import { AppLogo } from "@/components/AppLogo"
import { Button } from "@/components/ui/button"
import {
  Card,
  CardContent,
  CardDescription,
  CardFooter,
  CardHeader,
  CardTitle,
} from "@/components/ui/card"
import type { TranslationKey } from "@/i18n"
import { aiApi, type AiClient } from "@/lib/ai"
import { ApiError } from "@/lib/api"
import { useAuth } from "@/providers/AuthProvider"

/** The OAuth authorization request, as the AI client put it in the URL. */
function readRequest() {
  const params = new URLSearchParams(window.location.search)
  return {
    responseType: params.get("response_type"),
    clientId: params.get("client_id"),
    redirectUri: params.get("redirect_uri"),
    codeChallenge: params.get("code_challenge"),
    codeChallengeMethod: params.get("code_challenge_method"),
    state: params.get("state"),
  }
}

/** Back to the client with "access denied". */
function deny(redirectUri: string, state: string | null) {
  const url = new URL(redirectUri)
  url.searchParams.set("error", "access_denied")
  if (state !== null) url.searchParams.set("state", state)
  window.location.href = url.toString()
}

/**
 * What is wrong with the request, or null. A request with a problem never
 * redirects: the browser must not go anywhere the client did not register.
 * `client` is undefined while loading and null for an unknown client.
 */
function requestProblem(
  request: ReturnType<typeof readRequest>,
  client: AiClient | null | undefined
): TranslationKey | null {
  if (!request.clientId || !request.redirectUri)
    return "connect.problem.incomplete"
  if (
    request.responseType !== "code" ||
    request.codeChallengeMethod !== "S256" ||
    !request.codeChallenge
  )
    return "connect.problem.pkce"
  if (client === null) return "connect.problem.unknownClient"
  if (client && !client.redirectUris.includes(request.redirectUri))
    return "connect.problem.redirect"
  return null
}

/**
 * The consent screen (OAuth's authorization endpoint) an AI client opens in
 * the browser: you allow it to use Foreman as you, and the browser goes back to
 * the client. Behind the sign-in, like every screen.
 */
export default function ConnectPage() {
  const { t } = useTranslation()
  const request = readRequest()
  const client = useQuery({
    queryKey: ["aiClient", request.clientId],
    queryFn: () =>
      aiApi.client(request.clientId!).catch((e) => {
        if (e instanceof ApiError && e.status === 404) return null
        throw e
      }),
    enabled: !!request.clientId,
    retry: false,
  })
  const problem: TranslationKey | null = client.isError
    ? "common.error"
    : requestProblem(request, client.data)

  return (
    <div className="flex min-h-svh flex-col items-center justify-center gap-6 bg-muted p-6 md:p-10">
      <div className="flex w-full max-w-sm flex-col gap-6">
        <div className="flex items-center gap-2 self-center font-medium">
          <AppLogo />
          {t("app.name")}
        </div>
        {problem ? (
          <Card>
            <CardHeader>
              <CardTitle>{t("connect.problem.title")}</CardTitle>
              <CardDescription role="alert">{t(problem)}</CardDescription>
            </CardHeader>
          </Card>
        ) : !client.data ? (
          <p className="text-center text-sm text-muted-foreground">
            {t("common.loading")}
          </p>
        ) : (
          <Consent
            client={client.data}
            redirectUri={request.redirectUri!}
            codeChallenge={request.codeChallenge!}
            state={request.state}
          />
        )}
      </div>
    </div>
  )
}

function Consent({
  client,
  redirectUri,
  codeChallenge,
  state,
}: {
  client: AiClient
  redirectUri: string
  codeChallenge: string
  state: string | null
}) {
  const { t } = useTranslation()
  const { user } = useAuth()
  const authorize = useMutation({
    mutationFn: () =>
      aiApi.authorize({
        clientId: client.clientId,
        redirectUri,
        codeChallenge,
        codeChallengeMethod: "S256",
        state,
      }),
    onSuccess: ({ redirectUrl }) => {
      window.location.href = redirectUrl
    },
  })

  return (
    <Card>
      <CardHeader className="flex flex-col items-center gap-2 text-center">
        <div className="flex size-10 items-center justify-center rounded-full bg-brand/10 text-brand">
          <Bot className="size-5" />
        </div>
        <CardTitle className="text-base">
          {t("connect.title", { name: client.clientName })}
        </CardTitle>
        <CardDescription>
          {t("connect.as", { name: client.clientName })}{" "}
          <span className="font-medium text-foreground">{user?.email}</span>
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-2 text-sm text-muted-foreground">
        <p>{t("connect.access")}</p>
        <p>{t("connect.provider")}</p>
        <p>
          {t("connect.revoke")}{" "}
          <span className="font-mono break-all">
            {new URL(redirectUri).host}
          </span>
        </p>
        {authorize.isError && (
          <p role="alert" className="text-destructive">
            {t("common.error")}
          </p>
        )}
      </CardContent>
      <CardFooter className="flex justify-end gap-2">
        <Button variant="outline" onClick={() => deny(redirectUri, state)}>
          {t("connect.deny")}
        </Button>
        <Button
          onClick={() => authorize.mutate()}
          disabled={authorize.isPending || authorize.isSuccess}
        >
          {t("connect.allow")}
        </Button>
      </CardFooter>
    </Card>
  )
}
