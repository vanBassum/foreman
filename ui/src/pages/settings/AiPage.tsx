import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { toast } from "sonner"
import { Bot, Check, Copy } from "lucide-react"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { DataTable, type Column } from "@/components/DataTable"
import { PageBody, PageHeader, Section } from "@/components/Page"
import { QueryView } from "@/components/QueryView"
import { Button } from "@/components/ui/button"
import { Input } from "@/components/ui/input"
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs"
import type { TranslationKey } from "@/i18n"
import { aiApi, mcpUrl, type AiConnection } from "@/lib/ai"
import { formatDate } from "@/lib/format"
import { useAuth } from "@/providers/AuthProvider"

const CONNECTIONS_KEY = ["aiConnections"] as const

/** Copies a value; the button says it did. */
function CopyButton({ value, label }: { value: string; label: string }) {
  const { t } = useTranslation()
  const [copied, setCopied] = useState(false)
  return (
    <Button
      variant="outline"
      size="icon"
      aria-label={label}
      title={label}
      onClick={() =>
        void navigator.clipboard.writeText(value).then(
          () => {
            setCopied(true)
            setTimeout(() => setCopied(false), 1500)
          },
          () => toast.error(t("common.error"))
        )
      }
    >
      {copied ? <Check /> : <Copy />}
    </Button>
  )
}

/** How common AI clients add a remote MCP server. None needs a key: each signs in through the browser. */
function clientSetups(
  url: string
): { value: string; label: string; steps: TranslationKey; code?: string }[] {
  return [
    { value: "claude", label: "Claude", steps: "ai.setup.claude" },
    { value: "chatgpt", label: "ChatGPT", steps: "ai.setup.chatgpt" },
    {
      value: "claude-code",
      label: "Claude Code",
      steps: "ai.setup.claudeCode",
      code: `claude mcp add --transport http foreman ${url}`,
    },
    {
      value: "gemini",
      label: "Gemini",
      steps: "ai.setup.gemini",
      code: `gemini mcp add --transport http --scope user foreman ${url}`,
    },
    {
      value: "other",
      label: "Other",
      steps: "ai.setup.other",
      code: JSON.stringify({ mcpServers: { foreman: { url } } }, null, 2),
    },
  ]
}

function ConnectSection() {
  const { t } = useTranslation()
  const url = mcpUrl()
  const setups = clientSetups(url)

  return (
    <Section
      title={t("ai.connect.title")}
      description={t("ai.connect.description")}
    >
      <div className="flex flex-col gap-2">
        <span className="text-sm font-medium">{t("ai.connect.url")}</span>
        <div className="flex gap-2">
          <Input
            readOnly
            value={url}
            className="font-mono"
            onFocus={(e) => e.target.select()}
          />
          <CopyButton value={url} label={t("ai.copy")} />
        </div>
      </div>
      <Tabs defaultValue={setups[0].value} className="min-w-0 gap-3">
        <div className="overflow-x-auto">
          <TabsList>
            {setups.map((s) => (
              <TabsTrigger key={s.value} value={s.value}>
                {s.label}
              </TabsTrigger>
            ))}
          </TabsList>
        </div>
        {setups.map((s) => (
          <TabsContent
            key={s.value}
            value={s.value}
            className="flex min-w-0 flex-col gap-2 text-sm"
          >
            <p className="whitespace-pre-line text-muted-foreground">
              {t(s.steps, { url })}
            </p>
            {s.code && (
              <div className="flex items-start gap-2">
                <pre className="min-w-0 flex-1 overflow-x-auto rounded-md bg-muted px-3 py-2 font-mono text-xs">
                  {s.code}
                </pre>
                <CopyButton value={s.code} label={t("ai.copy")} />
              </div>
            )}
          </TabsContent>
        ))}
      </Tabs>
      <p className="text-sm text-muted-foreground">{t("ai.connect.signIn")}</p>
    </Section>
  )
}

function ConnectionsSection() {
  const { t } = useTranslation()
  const queryClient = useQueryClient()
  const connections = useQuery({
    queryKey: CONNECTIONS_KEY,
    queryFn: aiApi.connections,
  })
  const [revoking, setRevoking] = useState<AiConnection | null>(null)
  const revoke = useMutation({
    mutationFn: aiApi.revoke,
    onSuccess: () => toast.success(t("ai.connections.revoked")),
    onError: () => toast.error(t("common.error")),
    onSettled: () =>
      queryClient.invalidateQueries({ queryKey: CONNECTIONS_KEY }),
  })

  const columns: Column<AiConnection>[] = [
    {
      id: "name",
      cellClassName: "max-w-0",
      cell: (c) => (
        <div className="flex min-w-0 items-center gap-3">
          <Bot className="size-5 shrink-0 text-brand" />
          <div className="flex min-w-0 flex-col">
            <span className="truncate font-medium">{c.name}</span>
            <span className="truncate text-xs text-muted-foreground">
              {c.lastUsedAt
                ? t("ai.connections.lastUsed", {
                    date: formatDate(c.lastUsedAt),
                  })
                : t("ai.connections.neverUsed")}
              {" · "}
              {t("ai.connections.expires", { date: formatDate(c.expiresAt) })}
            </span>
          </div>
        </div>
      ),
    },
    {
      id: "actions",
      className: "w-24",
      cellClassName: "py-1 text-right",
      cell: (c) => (
        <Button
          variant="outline"
          size="sm"
          disabled={revoke.isPending}
          onClick={() => setRevoking(c)}
        >
          {t("ai.connections.revoke")}
        </Button>
      ),
    },
  ]

  return (
    <Section title={t("ai.connections.title")}>
      <QueryView query={connections} empty={t("ai.connections.empty")}>
        {(data) => (
          <DataTable
            framed
            columns={columns}
            rows={data}
            rowKey={(c) => c.id}
          />
        )}
      </QueryView>
      {revoking && (
        <ConfirmDialog
          open
          title={t("ai.connections.revoke")}
          description={t("ai.connections.revokeConfirm", {
            name: revoking.name,
          })}
          confirmLabel={t("ai.connections.revoke")}
          onCancel={() => setRevoking(null)}
          onConfirm={async () => {
            // The mutation reports its own failure; the dialog only has to close.
            await revoke.mutateAsync(revoking.id).catch(() => {})
            setRevoking(null)
          }}
        />
      )}
    </Section>
  )
}

/**
 * Your own AI on Foreman: Claude, ChatGPT or another MCP client works with
 * your rights. Every user may connect, so this section is not admin-only.
 */
export default function AiPage() {
  const { t } = useTranslation()
  const { user } = useAuth()
  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <PageHeader
        icon={<Bot />}
        title={t("ai.title")}
        description={t("ai.description", { email: user?.email })}
      />
      <PageBody className="xl:grid xl:grid-cols-2 xl:content-start">
        <ConnectSection />
        <ConnectionsSection />
      </PageBody>
    </div>
  )
}
