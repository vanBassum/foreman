import { useState } from "react"
import { useTranslation } from "react-i18next"
import { useMutation, useQuery, useQueryClient } from "@tanstack/react-query"
import { toast } from "sonner"

import { ConfirmDialog } from "@/components/ConfirmDialog"
import { DataTable, type Column } from "@/components/DataTable"
import { PageBody, PageHeader } from "@/components/Page"
import { QueryView } from "@/components/QueryView"
import { Badge } from "@/components/ui/badge"
import { Button } from "@/components/ui/button"
import { apiFetch, type User } from "@/lib/api"
import { formatDate } from "@/lib/format"
import { useAuth } from "@/providers/AuthProvider"

const USERS_KEY = ["users"] as const

type Confirmation = {
  title: string
  description: string
  run: () => Promise<unknown>
}

/**
 * Everyone who has signed in to Foreman. Who may sign in at all is decided in
 * Authentik; here an admin decides who is administrator and who is blocked.
 */
export default function UsersPage() {
  const { t } = useTranslation()
  const { user: me } = useAuth()
  const queryClient = useQueryClient()
  const users = useQuery({
    queryKey: USERS_KEY,
    queryFn: () => apiFetch<User[]>("/api/users"),
  })
  // Taking a right away is asked first; giving it back is not.
  const [confirming, setConfirming] = useState<Confirmation | null>(null)

  const setDisabled = useMutation({
    mutationFn: ({ id, disabled }: { id: string; disabled: boolean }) =>
      apiFetch<void>(
        `/api/users/${encodeURIComponent(id)}/${disabled ? "disable" : "enable"}`,
        { method: "POST" }
      ),
    onSettled: () => queryClient.invalidateQueries({ queryKey: USERS_KEY }),
    onError: () => toast.error(t("common.error")),
  })
  const setAdmin = useMutation({
    mutationFn: ({ id, isAdmin }: { id: string; isAdmin: boolean }) =>
      apiFetch<void>(`/api/users/${encodeURIComponent(id)}/admin`, {
        method: isAdmin ? "POST" : "DELETE",
      }),
    onSettled: () => queryClient.invalidateQueries({ queryKey: USERS_KEY }),
    onError: () => toast.error(t("common.error")),
  })

  // The mutation reports its own failure; the dialog only has to close.
  const settled = (mutation: Promise<unknown>) => mutation.catch(() => {})

  const toggleAdmin = (user: User) => {
    const change = { id: user.id, isAdmin: !user.isAdmin }
    if (!user.isAdmin) return setAdmin.mutate(change)
    setConfirming({
      title: t("users.list.revokeAdmin"),
      description: t("users.list.revokeAdminConfirm", { email: user.email }),
      run: () => settled(setAdmin.mutateAsync(change)),
    })
  }
  const toggleDisabled = (user: User) => {
    const change = { id: user.id, disabled: !user.disabled }
    if (user.disabled) return setDisabled.mutate(change)
    setConfirming({
      title: t("users.list.disable"),
      description: t("users.list.disableConfirm", { email: user.email }),
      run: () => settled(setDisabled.mutateAsync(change)),
    })
  }

  const columns: Column<User>[] = [
    {
      id: "name",
      header: t("users.list.name"),
      cellClassName: "max-w-48 md:max-w-none",
      cell: (user) => (
        <>
          <div className="truncate font-medium">
            {user.displayName ?? "—"}
            {user.id === me?.id && (
              <span className="ml-1 font-normal text-muted-foreground">
                ({t("users.list.you")})
              </span>
            )}
          </div>
          {/* On a narrow screen the address goes under the name. */}
          <div className="truncate text-xs text-muted-foreground md:hidden">
            {user.email}
          </div>
        </>
      ),
    },
    {
      id: "email",
      header: t("users.list.email"),
      className: "hidden md:table-cell",
      cell: (user) => user.email,
    },
    {
      id: "role",
      header: t("users.list.role"),
      className: "hidden sm:table-cell",
      cell: (user) =>
        user.isAdmin ? t("users.list.admin") : t("users.list.member"),
    },
    {
      id: "lastLogin",
      header: t("users.list.lastLogin"),
      className: "hidden lg:table-cell",
      cellClassName: "text-muted-foreground",
      cell: (user) =>
        user.lastLoginAt ? formatDate(user.lastLoginAt) : t("users.list.never"),
    },
    {
      id: "status",
      header: t("users.list.status"),
      cell: (user) =>
        user.disabled ? (
          <Badge variant="destructive">{t("users.list.disabled")}</Badge>
        ) : (
          <Badge variant="secondary">{t("users.list.active")}</Badge>
        ),
    },
    {
      id: "actions",
      cellClassName: "py-1 text-right",
      cell: (user) =>
        user.id !== me?.id && (
          <div className="flex justify-end gap-2">
            <Button
              variant="outline"
              size="sm"
              disabled={setAdmin.isPending}
              onClick={() => toggleAdmin(user)}
            >
              {user.isAdmin
                ? t("users.list.revokeAdmin")
                : t("users.list.grantAdmin")}
            </Button>
            <Button
              variant="outline"
              size="sm"
              disabled={setDisabled.isPending}
              onClick={() => toggleDisabled(user)}
            >
              {user.disabled ? t("users.list.enable") : t("users.list.disable")}
            </Button>
          </div>
        ),
    },
  ]

  return (
    <>
      <PageHeader
        title={t("users.title")}
        description={t("users.list.description")}
      />
      <PageBody>
        <QueryView query={users}>
          {(data) => (
            <DataTable
              framed
              columns={columns}
              rows={data}
              rowKey={(user) => user.id}
            />
          )}
        </QueryView>
      </PageBody>
      {confirming && (
        <ConfirmDialog
          open
          title={confirming.title}
          description={confirming.description}
          confirmLabel={confirming.title}
          onCancel={() => setConfirming(null)}
          onConfirm={async () => {
            await confirming.run()
            setConfirming(null)
          }}
        />
      )}
    </>
  )
}
