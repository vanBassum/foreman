import { Suspense, useEffect, type CSSProperties } from "react"
import { useTranslation } from "react-i18next"
import { Link, Outlet, useLocation } from "react-router-dom"

import { AppLogo } from "@/components/AppLogo"
import { Notice } from "@/components/QueryView"
import {
  SidebarInset,
  SidebarProvider,
  SidebarTrigger,
  useSidebar,
} from "@/components/ui/sidebar"
import { cn } from "@/lib/utils"

import { NewProjectDialog } from "@/pages/projects/NewProjectDialog"
import { NewSessionDialog } from "@/pages/workspace/NewSessionDialog"
import { WorkspaceProvider } from "@/pages/workspace/WorkspaceProvider"

import { MainSidebar } from "./MainSidebar"
import { useSidebarWidth } from "./SidebarResizeHandle"

/**
 * On a phone the menu is a drawer: this bar opens it, and it closes again
 * once you have gone somewhere. The workspace has a bar of its own, with
 * the session in it.
 */
function MobileBar() {
  const { t } = useTranslation()
  const { pathname, search } = useLocation()
  const { setOpenMobile } = useSidebar()

  useEffect(() => setOpenMobile(false), [pathname, search, setOpenMobile])

  if (pathname === "/") return null
  return (
    <header className="flex h-12 shrink-0 items-center gap-2 border-b px-2 md:hidden">
      <SidebarTrigger aria-label={t("rail.menu")} className="size-9" />
      <Link to="/" className="flex items-center gap-2 font-semibold">
        <AppLogo />
        {t("app.name")}
      </Link>
    </header>
  )
}

/**
 * The menu beside the page (as shadcn sidebar-07); the page scrolls within
 * itself. The workspace (open sessions) spans both: the menu lists the
 * sessions, the start page shows them.
 */
export function AppShell() {
  const { t } = useTranslation()
  const sidebar = useSidebarWidth()
  return (
    <WorkspaceProvider>
      {/* The dynamic viewport: the height a phone shows now, with or without its browser's bars and keyboard. */}
      <SidebarProvider
        className={cn(
          "h-dvh overflow-hidden",
          // While dragging its edge the sidebar follows the pointer, without easing behind it.
          sidebar.resizing &&
            "cursor-col-resize select-none **:data-[slot=sidebar-container]:transition-none **:data-[slot=sidebar-gap]:transition-none"
        )}
        style={{ "--sidebar-width": `${sidebar.width}px` } as CSSProperties}
      >
        <MainSidebar sidebar={sidebar} />
        <SidebarInset className="min-h-0 overflow-hidden">
          <MobileBar />
          {/* A page still loading keeps the menu and its bar around it. */}
          <Suspense fallback={<Notice>{t("common.loading")}</Notice>}>
            <Outlet />
          </Suspense>
        </SidebarInset>
      </SidebarProvider>
      <NewSessionDialog />
      <NewProjectDialog />
    </WorkspaceProvider>
  )
}

export default AppShell
