import { Suspense, useEffect, useRef, useState, type ReactNode } from "react"
import { useTranslation } from "react-i18next"
import {
  FolderGit2,
  PanelRightClose,
  PanelRightOpen,
  Plus,
  Users,
} from "lucide-react"
import {
  Navigate,
  NavLink,
  Outlet,
  useMatch,
  useOutletContext,
  useParams,
} from "react-router-dom"

import { Notice } from "@/components/QueryView"
import { Button } from "@/components/ui/button"
import type { TranslationKey } from "@/i18n"
import { cn } from "@/lib/utils"
import type { Project } from "@/pages/workspace/model"
import {
  EnvironmentDot,
  environmentHealth,
  environmentProcesses,
} from "@/pages/workspace/ProcessBits"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"

import { ProjectContext } from "./ProjectContext"

/* -------------------------------------------------------------------------- */
/*  One project, everything about it in one place: a header with what it is, */
/*  its parts as tabs below (sessions first), and beside them, optionally, a */
/*  quiet column with its environment and workers. What is set up once and   */
/*  rarely changed (general, repositories, people, runners) comes last.      */
/* -------------------------------------------------------------------------- */

/** The project the tabs below the header show. */
export function useProject(): Project {
  return useOutletContext<Project>()
}

type Tab =
  | "overview"
  | "sessions"
  | "goals"
  | "environment"
  | "general"
  | "repositories"
  | "people"
  | "runners"

const TABS: { tab: Tab; to: string; labelKey: TranslationKey }[] = [
  { tab: "overview", to: "", labelKey: "project.tabs.overview" },
  { tab: "sessions", to: "sessions", labelKey: "project.tabs.sessions" },
  { tab: "goals", to: "goals", labelKey: "project.tabs.goals" },
  {
    tab: "environment",
    to: "environment",
    labelKey: "project.tabs.environment",
  },
  { tab: "general", to: "general", labelKey: "project.tabs.general" },
  {
    tab: "repositories",
    to: "repositories",
    labelKey: "project.tabs.repositories",
  },
  { tab: "people", to: "people", labelKey: "project.tabs.people" },
  { tab: "runners", to: "runners", labelKey: "project.tabs.runners" },
]

/** Where the context column adds something; the other tabs say it all themselves. */
const WITH_CONTEXT: Tab[] = ["overview", "sessions", "goals"]

const CONTEXT_STORAGE = "foreman.project.context"

/** Whether the context column is open: the user's last choice, open at first. */
function useContextOpen() {
  const [open, setOpen] = useState(
    () => localStorage.getItem(CONTEXT_STORAGE) !== "closed"
  )
  useEffect(() => {
    localStorage.setItem(CONTEXT_STORAGE, open ? "open" : "closed")
  }, [open])
  return [open, setOpen] as const
}

function Count({ children }: { children: ReactNode }) {
  return (
    <span className="rounded-full bg-muted px-1.5 text-[10px] text-muted-foreground tabular-nums">
      {children}
    </span>
  )
}

export default function ProjectLayout() {
  const { t } = useTranslation()
  const { projectId } = useParams()
  const tabMatch = useMatch("/projects/:projectId/:tab/*")
  const {
    loaded,
    projects,
    sessions,
    goals,
    environments,
    processes,
    startNewSession,
  } = useWorkspace()
  const [contextOpen, setContextOpen] = useContextOpen()
  const tabsRef = useRef<HTMLElement>(null)

  // On a phone not every tab fits: keep the open one in sight.
  useEffect(() => {
    tabsRef.current
      ?.querySelector('[aria-current="page"]')
      ?.scrollIntoView({ block: "nearest", inline: "nearest" })
  }, [tabMatch?.params.tab, loaded])

  const project = projects.find((p) => p.id === projectId)
  if (!project) return loaded ? <Navigate to="/projects" replace /> : null

  const tab = (tabMatch?.params.tab ?? "overview") as Tab
  const shared = project.members.length > 0 || !project.mine
  const Icon = shared ? Users : FolderGit2
  const own = sessions.filter((s) => s.projectId === project.id)
  const openGoals = goals.filter(
    (g) =>
      g.projectId === project.id &&
      (g.status === "open" || g.status === "inProgress")
  ).length
  const environment = environments.find((e) => e.projectId === project.id)
  const health = environmentHealth(
    environment,
    environmentProcesses(environment, processes)
  )
  const withContext = WITH_CONTEXT.includes(tab)

  const adornment: Partial<Record<Tab, ReactNode>> = {
    sessions: own.length > 0 && <Count>{own.length}</Count>,
    goals: openGoals > 0 && <Count>{openGoals}</Count>,
    environment: <EnvironmentDot health={health} />,
  }

  return (
    <>
      <header className="flex shrink-0 flex-col gap-3 border-b px-3 pt-4 sm:px-6">
        <div className="flex items-center gap-3">
          <span className="flex size-9 shrink-0 items-center justify-center rounded-lg bg-muted text-muted-foreground [&_svg]:size-4.5">
            <Icon />
          </span>
          <div className="flex min-w-0 flex-1 flex-col">
            <h1 className="truncate text-base font-semibold">{project.name}</h1>
            <p className="truncate text-xs text-muted-foreground">
              {project.mine
                ? shared
                  ? t("project.sharedByYou")
                  : t("project.private")
                : t("projects.sharedBy", { name: project.owner.name })}
            </p>
          </div>
          <div className="flex items-center gap-1.5">
            <Button size="sm" onClick={() => startNewSession(project.id)}>
              <Plus />
              <span className="max-sm:sr-only">
                {t("workspace.newSession")}
              </span>
            </Button>
            {withContext && (
              <Button
                variant="ghost"
                size="icon-sm"
                className="max-lg:hidden"
                aria-label={t(
                  contextOpen ? "project.hideContext" : "project.showContext"
                )}
                title={t(
                  contextOpen ? "project.hideContext" : "project.showContext"
                )}
                onClick={() => setContextOpen(!contextOpen)}
              >
                {contextOpen ? <PanelRightClose /> : <PanelRightOpen />}
              </Button>
            )}
          </div>
        </div>

        {/* The project's parts; on a phone the row scrolls sideways if it must. */}
        <nav
          ref={tabsRef}
          aria-label={t("project.sections")}
          className="-mx-2 flex gap-1 overflow-x-auto"
        >
          {TABS.map(({ tab: id, to, labelKey }) => (
            <NavLink
              key={id}
              to={to}
              end={to === ""}
              className={({ isActive }) =>
                cn(
                  "relative inline-flex h-9 shrink-0 items-center gap-1.5 px-2 text-sm whitespace-nowrap text-muted-foreground transition-colors hover:text-foreground",
                  "after:absolute after:inset-x-2 after:bottom-0 after:h-0.5 after:rounded-full after:bg-primary after:opacity-0",
                  isActive && "text-foreground after:opacity-100"
                )
              }
            >
              {t(labelKey)}
              {adornment[id]}
            </NavLink>
          ))}
        </nav>
      </header>

      <div className="flex min-h-0 flex-1">
        <div className="flex min-h-0 min-w-0 flex-1 flex-col">
          <Suspense fallback={<Notice>{t("common.loading")}</Notice>}>
            <Outlet context={project} />
          </Suspense>
        </div>
        {withContext && contextOpen && (
          <ProjectContext
            project={project}
            className="w-72 shrink-0 border-l max-lg:hidden"
          />
        )}
      </div>
    </>
  )
}
