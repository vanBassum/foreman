import { useState } from "react"
import { ChevronsUpDown, Plus } from "lucide-react"
import { useTranslation } from "react-i18next"

import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuSeparator,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu"
import { SidebarTrigger } from "@/components/ui/sidebar"
import { Tabs, TabsContent, TabsList, TabsTrigger } from "@/components/ui/tabs"
import type { TranslationKey } from "@/i18n"

import type { Session } from "./model"
import { StatusBadge, StatusDot } from "./SessionBits"
import { SessionView } from "./SessionView"
import { ProjectApps } from "./SessionDetails"
import {
  ALL,
  Files,
  OfSession,
  ProjectSelect,
  Terminals,
  useProjectChoice,
  useProjectProcesses,
  WorkerSelect,
} from "./ToolPanel"
import { useWorkspace } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  The workspace on a phone: no panes side by side and no panel below, but  */
/*  one session at a time. A bar names it and switches to another; tabs      */
/*  below give the conversation, its apps, the terminals, the files and the  */
/*  session's details each the whole screen.                                 */
/* -------------------------------------------------------------------------- */

type Tab = "chat" | "apps" | "terminal" | "files" | "info"
const TABS: { id: Tab; label: TranslationKey }[] = [
  { id: "chat", label: "tools.chat" },
  { id: "apps", label: "tools.apps" },
  { id: "terminal", label: "tools.terminal" },
  { id: "files", label: "tools.files" },
  { id: "info", label: "tools.info" },
]

/** Every tab fills the space under the bar; the chat stays mounted, so its draft and scroll survive a look at another tab. */
const PANEL =
  "absolute inset-0 flex flex-col bg-background text-base/normal data-[state=inactive]:invisible"

/** The session's project and title, and the open sessions to switch to. */
function SessionSwitcher({ active }: { active: Session | undefined }) {
  const { t } = useTranslation()
  const { panes, sessions, projects, openSession, startNewSession } =
    useWorkspace()
  const open = [...new Set(panes.flatMap((p) => p.tabs))]
    .map((id) => sessions.find((s) => s.id === id))
    .filter((s) => s !== undefined)
  const projectName = (s: Session) =>
    projects.find((p) => p.id === s.projectId)?.name

  return (
    <DropdownMenu>
      <DropdownMenuTrigger className="flex h-10 min-w-0 flex-1 items-center gap-1.5 rounded-md px-1.5 text-left outline-none hover:bg-muted focus-visible:ring-[3px] focus-visible:ring-ring/50">
        <span className="flex min-w-0 flex-1 flex-col leading-tight">
          {active ? (
            <>
              <span className="truncate text-xs text-muted-foreground">
                {projectName(active)}
              </span>
              <span className="truncate text-sm font-medium">
                {active.title}
              </span>
            </>
          ) : (
            <span className="truncate text-sm text-muted-foreground">
              {t("workspace.pickSession")}
            </span>
          )}
        </span>
        <ChevronsUpDown className="size-4 shrink-0 text-muted-foreground" />
      </DropdownMenuTrigger>
      <DropdownMenuContent className="w-[min(20rem,calc(100vw-1rem))]">
        {open.length > 0 && (
          <>
            <DropdownMenuLabel>{t("workspace.openSessions")}</DropdownMenuLabel>
            <DropdownMenuRadioGroup
              value={active?.id ?? ""}
              onValueChange={(id) => openSession(id)}
            >
              {open.map((s) => (
                <DropdownMenuRadioItem key={s.id} value={s.id} className="py-2">
                  <StatusDot status={s.status} />
                  <span className="flex min-w-0 flex-col">
                    <span className="truncate text-sm">{s.title}</span>
                    <span className="truncate text-muted-foreground">
                      {projectName(s)}
                    </span>
                  </span>
                </DropdownMenuRadioItem>
              ))}
            </DropdownMenuRadioGroup>
            <DropdownMenuSeparator />
          </>
        )}
        <DropdownMenuItem
          className="py-2"
          onSelect={() => startNewSession(active?.projectId)}
        >
          <Plus />
          {t("workspace.newSession")}
        </DropdownMenuItem>
      </DropdownMenuContent>
    </DropdownMenu>
  )
}

/** Terminals and files: a worker to choose above them. */
/** Apps and terminals of a project: the active session's, unless another is picked. */
function PerProject({
  tab,
  front,
}: {
  tab: "apps" | "terminal"
  front: Session | undefined
}) {
  const choice = useProjectChoice(front)
  const processes = useProjectProcesses(choice.projectId)
  return (
    <>
      <div className="flex shrink-0 justify-end border-b px-2 py-1.5">
        <ProjectSelect choice={choice} className="h-8 w-full" />
      </div>
      <div className="min-h-0 flex-1">
        {tab === "terminal" ? (
          <Terminals processes={processes} />
        ) : (
          <ProjectApps projectId={choice.projectId} front={front} />
        )}
      </div>
    </>
  )
}

function PerWorker() {
  const [workerId, setWorkerId] = useState(ALL)
  return (
    <>
      <div className="flex shrink-0 justify-end border-b px-2 py-1.5">
        <WorkerSelect
          value={workerId}
          onValueChange={setWorkerId}
          className="h-8 w-full"
        />
      </div>
      <div className="min-h-0 flex-1">
        <Files key={workerId} workerId={workerId} />
      </div>
    </>
  )
}

export function MobileWorkspace() {
  const { t } = useTranslation()
  const { sessions, panes, focusedPaneId } = useWorkspace()
  const [tab, setTab] = useState<Tab>("chat")
  const pane = panes.find((p) => p.id === focusedPaneId)
  const active = sessions.find((s) => s.id === pane?.active)
  const none = (
    <p className="m-auto max-w-xs p-6 text-center text-sm text-muted-foreground">
      {t("workspace.noSessionOpenMobile")}
    </p>
  )

  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <header className="flex shrink-0 items-center gap-1 border-b px-1.5 pt-[env(safe-area-inset-top)]">
        <SidebarTrigger aria-label={t("rail.menu")} className="size-9" />
        <SessionSwitcher active={active} />
        {active && <StatusBadge status={active.status} />}
      </header>

      <Tabs
        value={tab}
        onValueChange={(v) => setTab(v as Tab)}
        className="min-h-0 flex-1 gap-0"
      >
        <TabsList
          variant="line"
          className="w-full shrink-0 gap-0 rounded-none border-b px-1 group-data-horizontal/tabs:h-10"
        >
          {TABS.map(({ id, label }) => (
            <TabsTrigger key={id} value={id} className="text-sm">
              {t(label)}
            </TabsTrigger>
          ))}
        </TabsList>

        <div className="relative min-h-0 flex-1">
          <TabsContent value="chat" forceMount className={PANEL}>
            {active ? <SessionView session={active} header={false} /> : none}
          </TabsContent>
          <TabsContent value="apps" className={PANEL}>
            <PerProject tab="apps" front={active} />
          </TabsContent>
          <TabsContent value="terminal" className={PANEL}>
            <PerProject tab="terminal" front={active} />
          </TabsContent>
          <TabsContent value="files" className={PANEL}>
            <PerWorker />
          </TabsContent>
          <TabsContent value="info" className={PANEL}>
            {active ? <OfSession session={active} /> : none}
          </TabsContent>
        </div>
      </Tabs>
    </div>
  )
}
