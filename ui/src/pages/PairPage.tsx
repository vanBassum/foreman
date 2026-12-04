import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useMutation, useQuery } from "@tanstack/react-query"
import { Server } from "lucide-react"
import { Link, useSearchParams } from "react-router-dom"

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
import { Field, FieldLabel } from "@/components/ui/field"
import { Input } from "@/components/ui/input"
import { ApiError } from "@/lib/api"
import { useAuth } from "@/providers/AuthProvider"
import {
  allowPairing,
  denyPairing,
  getPairing,
  type Pairing,
} from "@/pages/workspace/api"

/**
 * Where a daemon sends its user to be paired (as in the OAuth device flow):
 * the link it shows carries the code; without it the code is typed here.
 * Behind the sign-in, like every screen.
 */
export default function PairPage() {
  const { t } = useTranslation()
  const [params, setParams] = useSearchParams()
  const code = params.get("code") ?? ""
  const [typed, setTyped] = useState("")

  const pairing = useQuery({
    queryKey: ["pairing", code],
    queryFn: () =>
      getPairing(code).catch((e) => {
        if (e instanceof ApiError && e.status === 404) return null
        throw e
      }),
    enabled: code.length > 0,
    retry: false,
  })

  return (
    <div className="flex min-h-svh flex-col items-center justify-center gap-6 bg-muted p-6 md:p-10">
      <div className="flex w-full max-w-sm flex-col gap-6">
        <div className="flex items-center gap-2 self-center font-medium">
          <AppLogo />
          {t("app.name")}
        </div>
        {!code ? (
          <Card>
            <CardHeader>
              <CardTitle>{t("pair.title")}</CardTitle>
              <CardDescription>{t("pair.enterCode")}</CardDescription>
            </CardHeader>
            <CardContent>
              <form
                className="flex gap-2"
                onSubmit={(e) => {
                  e.preventDefault()
                  if (typed.trim()) setParams({ code: typed.trim() })
                }}
              >
                <Input
                  value={typed}
                  onChange={(e) => setTyped(e.target.value)}
                  placeholder="WDJB-MJHT"
                  className="font-mono uppercase"
                  autoFocus
                />
                <Button type="submit" disabled={!typed.trim()}>
                  {t("pair.next")}
                </Button>
              </form>
            </CardContent>
          </Card>
        ) : pairing.isError ? (
          <Problem text={t("common.error")} />
        ) : pairing.data === null ? (
          <Problem text={t("pair.unknown")} />
        ) : !pairing.data ? (
          <p className="text-center text-sm text-muted-foreground">
            {t("common.loading")}
          </p>
        ) : (
          <Consent code={code} pairing={pairing.data} />
        )}
      </div>
    </div>
  )
}

function Problem({ text }: { text: string }) {
  const { t } = useTranslation()
  return (
    <Card>
      <CardHeader>
        <CardTitle>{t("pair.title")}</CardTitle>
        <CardDescription role="alert">{text}</CardDescription>
      </CardHeader>
    </Card>
  )
}

function Consent({ code, pairing }: { code: string; pairing: Pairing }) {
  const { t } = useTranslation()
  const { user } = useAuth()
  const [name, setName] = useState(pairing.workerName)
  const [done, setDone] = useState<"allowed" | "denied" | null>(null)

  const allow = useMutation({
    mutationFn: () => allowPairing(code, name.trim()),
    onSuccess: () => setDone("allowed"),
  })
  const deny = useMutation({
    mutationFn: () => denyPairing(code),
    onSuccess: () => setDone("denied"),
  })

  if (done)
    return (
      <Card>
        <CardHeader>
          <CardTitle>
            {t(done === "allowed" ? "pair.allowedTitle" : "pair.deniedTitle")}
          </CardTitle>
          <CardDescription>
            {done === "allowed"
              ? t("pair.allowed", { name: name.trim() || pairing.workerName })
              : t("pair.denied")}
          </CardDescription>
        </CardHeader>
        <CardFooter>
          <Button asChild variant="outline" className="w-full">
            <Link to="/settings/workers">{t("pair.toWorkers")}</Link>
          </Button>
        </CardFooter>
      </Card>
    )

  return (
    <Card>
      <CardHeader>
        <CardTitle className="flex items-center gap-2">
          <Server className="size-4" />
          {t("pair.title")}
        </CardTitle>
        <CardDescription>
          {t("pair.question", {
            code: pairing.userCode,
            account: user?.email ?? "",
          })}
        </CardDescription>
      </CardHeader>
      <CardContent className="flex flex-col gap-4 text-sm">
        <Field>
          <FieldLabel htmlFor="worker-name">{t("pair.name")}</FieldLabel>
          <Input
            id="worker-name"
            value={name}
            maxLength={100}
            onChange={(e) => setName(e.target.value)}
          />
        </Field>
        <p className="text-muted-foreground">{t("pair.permissions")}</p>
        {(allow.isError || deny.isError) && (
          <p role="alert" className="text-destructive">
            {t("common.error")}
          </p>
        )}
      </CardContent>
      <CardFooter className="flex gap-2">
        <Button
          variant="outline"
          className="flex-1"
          disabled={allow.isPending || deny.isPending}
          onClick={() => deny.mutate()}
        >
          {t("pair.deny")}
        </Button>
        <Button
          className="flex-1"
          disabled={allow.isPending || deny.isPending}
          onClick={() => allow.mutate()}
        >
          {t("pair.allow")}
        </Button>
      </CardFooter>
    </Card>
  )
}
