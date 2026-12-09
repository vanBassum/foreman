import { useEffect, useMemo, useState, type MouseEvent } from "react"
import {
  ArrowDownAZ,
  Bot,
  ChevronRight,
  FolderGit2,
  History,
  List,
  ListTree,
  Plus,
  Users,
} from "lucide-react"
import { useTranslation } from "react-i18next"
import { Link, useLocation, useMatch } from "react-router-dom"

import {
  Collapsible,
  CollapsibleContent,
  CollapsibleTrigger,
} from "@/components/ui/collapsible"
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuLabel,
  DropdownMenuRadioGroup,
  DropdownMenuRadioItem,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu"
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

import {
  flattenSessions,
  isSessionSort,
  isSidebarView,
  type FlatSession,
  type SessionSort,
  type SidebarView,
} from "./flatSessions"
import type { Project, Session } from "./model"
import { isProjectSort, sortProjects, type ProjectSort } from "./projectSort"
import { StatusDot } from "./SessionBits"
import { useShowSession } from "./SessionMenu"
import { splitRecent } from "./sessionList"
import { useWorkspace } from "./WorkspaceProvider"

/* -------------------------------------------------------------------------- */
/*  The sidebar: the projects, each folding open to its sessions. Nothing     */
/*  else lives in the tree: a project's goals, environment and settings are   */
/*  tabs of its page. Click opens a session; Ctrl/⌘-click opens it beside     */
/*  the others. Or, switched to a list, every session in one flat list, as    */
/*  "Project / Session".                                                      */
/* -------------------------------------------------------------------------- */

const OPEN_STORAGE = "foreman.sidebar.openProjects"

function loadOpen(): string[] {
  try {
    const stored = JSON.parse(localStorage.getItem(OPEN_STORAGE) ?? "null")
    if (Array.isArray(stored)) return stored as string[]
  } catch {
    // Unreadable: start folded.
  }
  return []
}

/** Which projects are unfolded: the user's choice, remembered in this browser. */
function useOpenProjects() {
  const [open, setOpen] = useState(loadOpen)
  useEffect(() => {
    localStorage.setItem(OPEN_STORAGE, JSON.stringify(open))
  }, [open])
  const toggle = (projectId: string, next: boolean) =>
    setOpen((ids) =>
      next ? [...ids, projectId] : ids.filter((id) => id !== projectId)
    )
  return { open, toggle }
}

/** A choice remembered in this browser, read back only while it is still a valid one. */
function useStoredChoice<T extends string>(
  key: string,
  isValid: (value: unknown) => value is T,
  fallback: T
) {
  const [value, setValue] = useState<T>(() => {
    const stored = localStorage.getItem(key)
    return isValid(stored) ? stored : fallback
  })
  useEffect(() => {
    localStorage.setItem(key, value)
  }, [key, value])
  return [value, setValue] as const
}

/** How the projects are ordered in the tree. */
const useProjectSort = () =>
  useStoredChoice("foreman.sidebar.projectSort", isProjectSort, "name")
/** How the sessions are ordered in the flat list. */
const useSessionSort = () =>
  useStoredChoice("foreman.sidebar.sessionSort", isSessionSort, "project")
/** The tree or the flat list. */
const useSidebarView = () =>
  useStoredChoice("foreman.sidebar.view", isSidebarView, "tree")

function ViewToggle({
  view,
  onViewChange,
}: {
  view: SidebarView
  onViewChange: (view: SidebarView) => void
}) {
  const { t } = useTranslation()
  const label =
    view === "tree" ? t("workspace.showAsList") : t("workspace.showAsTree")
  return (
    <SidebarGroupAction
      title={label}
      className="right-15"
      onClick={() => onViewChange(view === "tree" ? "list" : "tree")}
    >
      {view === "tree" ? <List /> : <ListTree />}
      <span className="sr-only">{label}</span>
    </SidebarGroupAction>
  )
}

/** The sort options of the view shown: the projects in the tree, the sessions in the list. */
function SortMenu({
  view,
  projectSort,
  onProjectSortChange,
  sessionSort,
  onSessionSortChange,
}: {
  view: SidebarView
  projectSort: ProjectSort
  onProjectSortChange: (sort: ProjectSort) => void
  sessionSort: SessionSort
  onSessionSortChange: (sort: SessionSort) => void
}) {
  const { t } = useTranslation()
  const { isMobile } = useSidebar()
  const list = view === "list"
  const label = list ? t("workspace.sortSessions") : t("workspace.sortProjects")
  const byActivity = (list ? sessionSort : projectSort) === "activity"
  return (
    <DropdownMenu>
      <DropdownMenuTrigger asChild>
        <SidebarGroupAction title={label} className="right-9">
          {byActivity ? <History /> : <ArrowDownAZ />}
          <span className="sr-only">{label}</span>
        </SidebarGroupAction>
      </DropdownMenuTrigger>
      <DropdownMenuContent
        side={isMobile ? "bottom" : "right"}
        align="start"
        className="min-w-48"
      >
        <DropdownMenuLabel className="text-xs font-normal text-muted-foreground">
          {label}
        </DropdownMenuLabel>
        {list ? (
          <DropdownMenuRadioGroup
            value={sessionSort}
            onValueChange={(value) => {
              if (isSessionSort(value)) onSessionSortChange(value)
            }}
          >
            <DropdownMenuRadioItem value="project" className="gap-2">
              <ArrowDownAZ className="size-4" />
              {t("workspace.sortByProject")}
            </DropdownMenuRadioItem>
            <DropdownMenuRadioItem value="activity" className="gap-2">
              <History className="size-4" />
              {t("workspace.sortByActivity")}
            </DropdownMenuRadioItem>
          </DropdownMenuRadioGroup>
        ) : (
          <DropdownMenuRadioGroup
            value={projectSort}
            onValueChange={(value) => {
              if (isProjectSort(value)) onProjectSortChange(value)
            }}
          >
            <DropdownMenuRadioItem value="name" className="gap-2">
              <ArrowDownAZ className="size-4" />
              {t("workspace.sortByName")}
            </DropdownMenuRadioItem>
            <DropdownMenuRadioItem value="activity" className="gap-2">
              <History className="size-4" />
              {t("workspace.sortByActivity")}
            </DropdownMenuRadioItem>
          </DropdownMenuRadioGroup>
        )}
      </DropdownMenuContent>
    </DropdownMenu>
  )
}

/** The project the page is about: the one opened, or the session's in front. */
function useCurrentProjectId() {
  const { sessions, panes, focusedPaneId } = useWorkspace()
  const onProject = useMatch("/projects/:projectId/*")
  const onSessions = useMatch("/")
  if (onProject) return onProject.params.projectId ?? null
  if (!onSessions) return null
  const front = panes.find((p) => p.id === focusedPaneId)?.active
  return sessions.find((s) => s.id === front)?.projectId ?? null
}

/** Whether the session is the one shown in the focused pane. */
function useIsShown() {
  const { panes, focusedPaneId } = useWorkspace()
  const { pathname } = useLocation()
  const focused = panes.find((p) => p.id === focusedPaneId)
  return (session: Session) =>
    pathname === "/" && focused?.active === session.id
}

function SessionRow({ session }: { session: Session }) {
  const { t } = useTranslation()
  const show = useShowSession()
  const { setOpenMobile } = useSidebar()
  const isShown = useIsShown()
  const open = (event: MouseEvent) => {
    show(session, { split: event.ctrlKey || event.metaKey })
    // On a phone the sidebar covers the session: get it out of the way.
    setOpenMobile(false)
  }
  return (
    <SidebarMenuSubItem>
      <SidebarMenuSubButton asChild isActive={isShown(session)}>
        <button type="button" onClick={open} className="w-full">
          <StatusDot status={session.status} />
          <span
            className={cn(
              "truncate",
              session.status === "waiting" && "font-medium"
            )}
          >
            {session.title}
          </span>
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

/** A project's sessions: the most recent few, the rest folded under "Show N more". */
function ProjectSessions({ sessions }: { sessions: Session[] }) {
  const { t } = useTranslation()
  const { panes, focusedPaneId } = useWorkspace()
  const [expanded, setExpanded] = useState(false)
  const [seen, setSeen] = useState<string | null>(null)
  const { recent, older } = splitRecent(sessions)

  // A session picked from elsewhere (a link, the project page) that is folded away: unfold.
  const selected = panes.find((p) => p.id === focusedPaneId)?.active ?? null
  if (selected !== seen) {
    setSeen(selected)
    if (older.some((s) => s.id === selected)) setExpanded(true)
  }

  if (sessions.length === 0)
    return (
      <li className="px-2 py-1 text-xs text-muted-foreground">
        {t("workspace.noSessionsYet")}
      </li>
    )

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

function ProjectItem({
  project,
  sessions,
  open,
  onOpenChange,
}: {
  project: Project
  sessions: Session[]
  open: boolean
  onOpenChange: (open: boolean) => void
}) {
  const { t } = useTranslation()
  const { pathname } = useLocation()
  const { setOpenMobile } = useSidebar()
  const { startNewSession } = useWorkspace()
  const waiting = sessions.filter((s) => s.status === "waiting").length
  const shared = project.members.length > 0 || !project.mine
  const to = `/projects/${project.id}`

  return (
    <Collapsible
      asChild
      open={open}
      onOpenChange={onOpenChange}
      className="group/collapsible"
    >
      <SidebarMenuItem>
        {/* The name opens the project's page; the chevron folds its sessions. */}
        <SidebarMenuButton
          asChild
          tooltip={project.name}
          isActive={pathname === to || pathname.startsWith(`${to}/`)}
          className="group-has-data-[sidebar=menu-action]/menu-item:pr-14"
        >
          <Link to={to} onClick={() => setOpenMobile(false)}>
            {shared ? <Users /> : <FolderGit2 />}
            <span className="truncate font-medium">{project.name}</span>
            {waiting > 0 && (
              <span
                aria-label={t("workspace.waitingCount", { count: waiting })}
                title={t("workspace.waitingCount", { count: waiting })}
                className="ml-auto flex size-4 shrink-0 items-center justify-center rounded-full bg-attention text-[10px] font-semibold text-white"
              >
                {waiting}
              </span>
            )}
          </Link>
        </SidebarMenuButton>
        <SidebarMenuAction
          showOnHover
          className="right-7"
          title={t("workspace.newSessionIn", { project: project.name })}
          onClick={() => {
            setOpenMobile(false)
            startNewSession(project.id)
          }}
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
            <ProjectSessions sessions={sessions} />
          </SidebarMenuSub>
        </CollapsibleContent>
      </SidebarMenuItem>
    </Collapsible>
  )
}

function FlatSessionRow({ project, session }: FlatSession) {
  const { t } = useTranslation()
  const show = useShowSession()
  const { setOpenMobile } = useSidebar()
  const isShown = useIsShown()
  const open = (event: MouseEvent) => {
    show(session, { split: event.ctrlKey || event.metaKey })
    // On a phone the sidebar covers the session: get it out of the way.
    setOpenMobile(false)
  }
  return (
    <SidebarMenuItem>
      <SidebarMenuButton asChild isActive={isShown(session)}>
        <button
          type="button"
          onClick={open}
          title={`${project.name} / ${session.title}`}
        >
          <StatusDot status={session.status} />
          <span className="min-w-0 flex-1 truncate">
            <span className="text-muted-foreground">{project.name} / </span>
            <span className={cn(session.status === "waiting" && "font-medium")}>
              {session.title}
            </span>
          </span>
          {session.startedBy.kind === "ai" && (
            <Bot
              aria-label={t("workspace.viaMcp", {
                client: session.startedBy.client,
              })}
              className="text-muted-foreground"
            />
          )}
        </button>
      </SidebarMenuButton>
    </SidebarMenuItem>
  )
}

/** Every session in one list, sorted over all of them rather than per project. */
function FlatSessionList({
  projects,
  sessions,
  sort,
}: {
  projects: Project[]
  sessions: Session[]
  sort: SessionSort
}) {
  const { t } = useTranslation()
  const rows = useMemo(
    () => flattenSessions(projects, sessions, sort),
    [projects, sessions, sort]
  )
  return (
    <SidebarMenu aria-label={t("workspace.allSessions")}>
      {rows.map((row) => (
        <FlatSessionRow key={row.session.id} {...row} />
      ))}
      {rows.length === 0 && projects.length > 0 && (
        <li className="px-2 py-1 text-xs text-muted-foreground">
          {t("workspace.noSessionsYet")}
        </li>
      )}
    </SidebarMenu>
  )
}

export function ProjectTree() {
  const { t } = useTranslation()
  const { loaded, failed, projects, sessions, startNewProject } = useWorkspace()
  const { setOpenMobile, state, isMobile } = useSidebar()
  const { open, toggle } = useOpenProjects()
  const [sort, setSort] = useProjectSort()
  const [sessionSort, setSessionSort] = useSessionSort()
  const [view, setView] = useSidebarView()
  // Folded to icons, a column of bare status dots says little: the projects stay.
  const flat = view === "list" && (isMobile || state === "expanded")
  // Over all sessions from the API, not only those unfolded in the tree.
  const sorted = useMemo(
    () => sortProjects(projects, sessions, sort),
    [projects, sessions, sort]
  )
  const current = useCurrentProjectId()

  // Going to a project, or to one of its sessions, unfolds it once; folding it after stays.
  const [unfolded, setUnfolded] = useState<string | null>(null)
  if (current !== unfolded) {
    setUnfolded(current)
    if (current && !open.includes(current)) toggle(current, true)
  }

  return (
    <SidebarGroup>
      <SidebarGroupLabel asChild>
        <Link to="/projects" onClick={() => setOpenMobile(false)}>
          {t("rail.projects")}
        </Link>
      </SidebarGroupLabel>
      <ViewToggle view={view} onViewChange={setView} />
      <SortMenu
        view={view}
        projectSort={sort}
        onProjectSortChange={setSort}
        sessionSort={sessionSort}
        onSessionSortChange={setSessionSort}
      />
      <SidebarGroupAction
        title={t("projects.new")}
        onClick={() => {
          // On a phone the dialog comes instead of the sidebar, not over it.
          setOpenMobile(false)
          startNewProject()
        }}
      >
        <Plus />
        <span className="sr-only">{t("projects.new")}</span>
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
        {flat ? (
          <FlatSessionList
            projects={projects}
            sessions={sessions}
            sort={sessionSort}
          />
        ) : (
          <SidebarMenu aria-label={t("rail.projects")}>
            {sorted.map((project) => (
              <ProjectItem
                key={project.id}
                project={project}
                sessions={sessions.filter((s) => s.projectId === project.id)}
                open={open.includes(project.id)}
                onOpenChange={(next) => toggle(project.id, next)}
              />
            ))}
          </SidebarMenu>
        )}
      </SidebarGroupContent>
    </SidebarGroup>
  )
}
