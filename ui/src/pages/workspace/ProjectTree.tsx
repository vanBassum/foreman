import { useState, type MouseEvent } from "react"
import {
  Archive,
  Bot,
  ChevronRight,
  FolderGit2,
  FolderPlus,
  LayoutGrid,
  Plus,
  Server,
  Users,
} from "lucide-react"
import { useTranslation } from "react-i18next"
import { Link, useLocation, useNavigate } from "react-router-dom"

import {
  Collapsible,
  CollapsibleContent,
  CollapsibleTrigger,
} from "@/components/ui/collapsible"
import {
  SidebarGroup,
  SidebarGroupAction,
  SidebarGroupContent,
  SidebarGroupLabel,
  SidebarMenu,
  SidebarMenuAction,
  SidebarMenuButton,
  SidebarMenuItem,
  SidebarMenuSub,
  SidebarMenuSubButton,
  SidebarMenuSubItem,
  useSidebar,
} from "@/components/ui/sidebar"
import { cn } from "@/lib/utils"

import type { Project, Session } from "./model"
import {
  EnvironmentDot,
  environmentHealth,
  environmentProcesses,
} from "./ProcessBits"
import { StatusDot } from "./SessionBits"
import { splitRecent } from "./sessionList"
import { useWorkspace } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  The sidebar's projects, each with its environment (where its apps run)   */
/*  and its sessions. Sessions that wait for the user are listed once more   */
/*  on top, so they are never folded away.                                   */
/*  Click opens a session; Ctrl/⌘-click opens it beside the others.          */
/* -------------------------------------------------------------------------- */

function useOpen() {
  const { openSession } = useWorkspace()
  const { setOpenMobile } = useSidebar()
  const navigate = useNavigate()
  const { pathname } = useLocation()
  return (session: Session, event: MouseEvent) => {
    openSession(session.id, { split: event.ctrlKey || event.metaKey })
    // On a phone the sidebar covers the session: get it out of the way.
    setOpenMobile(false)
    if (pathname !== "/") navigate("/")
  }
}

/** Whether the session is the one shown in the focused pane. */
function useIsShown() {
  const { panes, focusedPaneId } = useWorkspace()
  const { pathname } = useLocation()
  const focused = panes.find((p) => p.id === focusedPaneId)
  return (session: Session) =>
    pathname === "/" && focused?.active === session.id
}

function SessionRow({
  session,
  subtitle,
}: {
  session: Session
  subtitle?: string
}) {
  const { t } = useTranslation()
  const open = useOpen()
  const isShown = useIsShown()
  const waiting = session.status === "waiting"
  return (
    <SidebarMenuSubItem>
      <SidebarMenuSubButton asChild isActive={isShown(session)}>
        <button
          type="button"
          onClick={(e) => open(session, e)}
          className="w-full"
        >
          <StatusDot status={session.status} />
          <span className={cn("truncate", waiting && "font-medium")}>
            {session.title}
          </span>
          {subtitle && (
            <span className="truncate text-xs text-muted-foreground">
              {subtitle}
            </span>
          )}
          {session.startedBy.kind === "ai" && (
            <Bot
              aria-label={t("workspace.viaMcp", {
                client: session.startedBy.client,
              })}
              className="ml-auto text-muted-foreground"
            />
          )}
        </button>
      </SidebarMenuSubButton>
    </SidebarMenuSubItem>
  )
}

/** The project's development environment: where its apps run, with how they are doing. */
function EnvironmentRow({ project }: { project: Project }) {
  const { t } = useTranslation()
  const { environments, processes } = useWorkspace()
  const { setOpenMobile } = useSidebar()
  const { pathname } = useLocation()
  const environment = environments.find((e) => e.projectId === project.id)
  const health = environmentHealth(
    environment,
    environmentProcesses(environment, processes)
  )
  const to = `/projects/${project.id}/environment`
  return (
    <SidebarMenuSubItem>
      <SidebarMenuSubButton asChild isActive={pathname === to}>
        <Link to={to} onClick={() => setOpenMobile(false)}>
          <Server className="text-muted-foreground" />
          <span className="truncate">{t("environment.title")}</span>
          <EnvironmentDot health={health} className="ml-auto" />
        </Link>
      </SidebarMenuSubButton>
    </SidebarMenuSubItem>
  )
}

/** A project's archived sessions, folded away until asked for. */
function ArchivedRows({ sessions }: { sessions: Session[] }) {
  const { t } = useTranslation()
  const [open, setOpen] = useState(false)
  return (
    <>
      <SidebarMenuSubItem>
        <SidebarMenuSubButton asChild>
          <button
            type="button"
            onClick={() => setOpen(!open)}
            aria-expanded={open}
            className="w-full text-muted-foreground"
          >
            <Archive />
            <span className="truncate text-xs">
              {t("workspace.archived", { count: sessions.length })}
            </span>
            <ChevronRight
              className={cn(
                "ml-auto transition-transform",
                open && "rotate-90"
              )}
            />
          </button>
        </SidebarMenuSubButton>
      </SidebarMenuSubItem>
      {open && sessions.map((s) => <SessionRow key={s.id} session={s} />)}
    </>
  )
}

/** A project's active sessions: the most recent few, the rest folded under "Show N more". */
function ProjectSessions({ sessions }: { sessions: Session[] }) {
  const { t } = useTranslation()
  const { panes, focusedPaneId } = useWorkspace()
  const [expanded, setExpanded] = useState(false)
  const [seen, setSeen] = useState<string | null>(null)
  const { recent, older } = splitRecent(sessions)

  // A session picked from elsewhere (a link, the "Needs you" list) that is folded away: unfold.
  const selected = panes.find((p) => p.id === focusedPaneId)?.active ?? null
  if (selected !== seen) {
    setSeen(selected)
    if (older.some((s) => s.id === selected)) setExpanded(true)
  }

  const shown = expanded ? [...recent, ...older] : recent
  return (
    <>
      {shown.map((s) => (
        <SessionRow key={s.id} session={s} />
      ))}
      {older.length > 0 && (
        <SidebarMenuSubItem>
          <SidebarMenuSubButton asChild>
            <button
              type="button"
              onClick={() => setExpanded(!expanded)}
              aria-expanded={expanded}
              className="w-full text-muted-foreground"
            >
              <span className="truncate text-xs">
                {expanded
                  ? t("workspace.showFewer")
                  : t("workspace.showMore", { count: older.length })}
              </span>
              <ChevronRight
                className={cn(
                  "ml-auto transition-transform",
                  expanded && "-rotate-90"
                )}
              />
            </button>
          </SidebarMenuSubButton>
        </SidebarMenuSubItem>
      )}
    </>
  )
}

export function ProjectTree() {
  const { t } = useTranslation()
  const {
    loaded,
    failed,
    projects,
    sessions,
    startNewSession,
    startNewProject,
  } = useWorkspace()
  const { setOpenMobile } = useSidebar()
  const { pathname } = useLocation()
  const waiting = sessions.filter(
    (s) => s.status === "waiting" && !s.archivedAt
  )
  // On a phone the dialog comes instead of the sidebar, not over it.
  const newProject = () => {
    setOpenMobile(false)
    startNewProject()
  }

  return (
    <>
      {waiting.length > 0 && (
        <SidebarGroup className="group-data-[collapsible=icon]:hidden">
          <SidebarGroupLabel className="text-attention">
            {t("workspace.needsYou")}
          </SidebarGroupLabel>
          <SidebarGroupContent>
            <SidebarMenuSub className="mx-0 border-l-0 px-0">
              {waiting.map((s) => (
                <SessionRow
                  key={s.id}
                  session={s}
                  subtitle={projects.find((p) => p.id === s.projectId)?.name}
                />
              ))}
            </SidebarMenuSub>
          </SidebarGroupContent>
        </SidebarGroup>
      )}

      <SidebarGroup>
        <SidebarGroupLabel>{t("rail.projects")}</SidebarGroupLabel>
        <SidebarGroupAction
          title={t("workspace.newSession")}
          onClick={() => startNewSession()}
        >
          <Plus />
          <span className="sr-only">{t("workspace.newSession")}</span>
        </SidebarGroupAction>
        <SidebarGroupContent>
          {loaded && projects.length === 0 && (
            <p className="px-2 py-1 text-xs text-muted-foreground group-data-[collapsible=icon]:hidden">
              {t("workspace.noProjects")}
            </p>
          )}
          {failed && (
            <p className="px-2 py-1 text-xs text-destructive group-data-[collapsible=icon]:hidden">
              {t("common.error")}
            </p>
          )}
          <SidebarMenu aria-label={t("rail.projects")}>
            {/* All projects at a glance; a project itself opens below. */}
            <SidebarMenuItem>
              <SidebarMenuButton
                asChild
                tooltip={t("rail.allProjects")}
                isActive={pathname === "/projects"}
              >
                <Link to="/projects" onClick={() => setOpenMobile(false)}>
                  <LayoutGrid />
                  <span>{t("rail.allProjects")}</span>
                </Link>
              </SidebarMenuButton>
            </SidebarMenuItem>
            {projects.map((project) => {
              const all = sessions.filter((s) => s.projectId === project.id)
              const own = all.filter((s) => !s.archivedAt)
              const archived = all.filter((s) => s.archivedAt)
              const waitingHere = own.filter(
                (s) => s.status === "waiting"
              ).length
              return (
                <Collapsible
                  key={project.id}
                  asChild
                  defaultOpen
                  className="group/collapsible"
                >
                  <SidebarMenuItem>
                    {/* The project opens its workspace; the chevron folds its sessions. */}
                    <SidebarMenuButton
                      asChild
                      tooltip={project.name}
                      isActive={
                        pathname === `/projects/${project.id}` ||
                        pathname.startsWith(`/projects/${project.id}/`)
                      }
                      className="group-has-data-[sidebar=menu-action]/menu-item:pr-14"
                    >
                      <Link
                        to={`/projects/${project.id}`}
                        onClick={() => setOpenMobile(false)}
                      >
                        {project.members.length > 0 || !project.mine ? (
                          <Users />
                        ) : (
                          <FolderGit2 />
                        )}
                        <span className="truncate font-medium">
                          {project.name}
                        </span>
                        {waitingHere > 0 && (
                          <span
                            aria-label={t("workspace.waitingCount", {
                              count: waitingHere,
                            })}
                            className="ml-auto flex size-4 shrink-0 items-center justify-center rounded-full bg-attention text-[10px] font-semibold text-white"
                          >
                            {waitingHere}
                          </span>
                        )}
                      </Link>
                    </SidebarMenuButton>
                    <SidebarMenuAction
                      showOnHover
                      className="right-7"
                      title={t("workspace.newSessionIn", {
                        project: project.name,
                      })}
                      onClick={() => startNewSession(project.id)}
                    >
                      <Plus />
                    </SidebarMenuAction>
                    <CollapsibleTrigger asChild>
                      <SidebarMenuAction
                        aria-label={t("workspace.toggleSessions", {
                          project: project.name,
                        })}
                      >
                        <ChevronRight className="transition-transform group-data-[state=open]/collapsible:rotate-90" />
                      </SidebarMenuAction>
                    </CollapsibleTrigger>
                    <CollapsibleContent>
                      <SidebarMenuSub>
                        <EnvironmentRow project={project} />
                        <ProjectSessions sessions={own} />
                        {archived.length > 0 && (
                          <ArchivedRows sessions={archived} />
                        )}
                      </SidebarMenuSub>
                    </CollapsibleContent>
                  </SidebarMenuItem>
                </Collapsible>
              )
            })}
            <SidebarMenuItem>
              <SidebarMenuButton
                tooltip={t("projects.new")}
                className="text-muted-foreground"
                onClick={newProject}
              >
                <FolderPlus />
                <span>{t("projects.new")}</span>
              </SidebarMenuButton>
            </SidebarMenuItem>
          </SidebarMenu>
        </SidebarGroupContent>
      </SidebarGroup>
    </>
  )
}
