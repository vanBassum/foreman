import { Link, useLocation, useNavigate } from "react-router-dom"
import { useTranslation } from "react-i18next"
import {
  Check,
  EllipsisVertical,
  LogOut,
  Moon,
  Settings,
  Sun,
  type LucideIcon,
} from "lucide-react"

import { AppLogo } from "@/components/AppLogo"
import { PersonAvatar } from "@/components/PersonAvatar"
import { useTheme } from "@/components/theme/theme-provider"
import {
  DropdownMenu,
  DropdownMenuContent,
  DropdownMenuItem,
  DropdownMenuLabel,
  DropdownMenuPortal,
  DropdownMenuSeparator,
  DropdownMenuSub,
  DropdownMenuSubContent,
  DropdownMenuSubTrigger,
  DropdownMenuTrigger,
} from "@/components/ui/dropdown-menu"
import {
  Sidebar,
  SidebarContent,
  SidebarFooter,
  SidebarGroup,
  SidebarGroupContent,
  SidebarHeader,
  SidebarMenu,
  SidebarMenuButton,
  SidebarMenuItem,
  useSidebar,
} from "@/components/ui/sidebar"
import type { TranslationKey } from "@/i18n"
import { useSettingsSections } from "@/pages/settings/SettingsLayout"
import { UsageIndicator } from "@/pages/usage/UsageIndicator"
import { ProjectTree } from "@/pages/workspace/ProjectTree"
import { useAuth } from "@/providers/AuthProvider"

import { SidebarResizeHandle, type SidebarWidth } from "./SidebarResizeHandle"

/* -------------------------------------------------------------------------- */
/*  Foreman's main menu, on every screen (shadcn Sidebar, inset): projects  */
/*  and their sessions on top; settings and your account at the foot.        */
/* -------------------------------------------------------------------------- */

function NavItem({
  to,
  labelKey,
  icon: Icon,
}: {
  to: string
  labelKey: TranslationKey
  icon: LucideIcon
}) {
  const { t } = useTranslation()
  const { pathname } = useLocation()
  return (
    <SidebarMenuItem>
      <SidebarMenuButton
        asChild
        tooltip={t(labelKey)}
        isActive={pathname === to || pathname.startsWith(`${to}/`)}
      >
        <Link to={to}>
          <Icon />
          <span>{t(labelKey)}</span>
        </Link>
      </SidebarMenuButton>
    </SidebarMenuItem>
  )
}

function ThemeSubMenu() {
  const { t } = useTranslation()
  const { theme, setTheme } = useTheme()
  const ThemeIcon = theme === "dark" ? Moon : Sun

  return (
    <DropdownMenuSub>
      <DropdownMenuSubTrigger>
        <ThemeIcon className="mr-2 size-4" />
        <span>{t("rail.theme")}</span>
      </DropdownMenuSubTrigger>
      <DropdownMenuPortal>
        <DropdownMenuSubContent className="min-w-32">
          <DropdownMenuItem onClick={() => setTheme("light")} className="gap-2">
            <Sun className="size-4" />
            <span className="flex-1">{t("rail.themeLight")}</span>
            {theme === "light" && <Check className="size-4 text-primary" />}
          </DropdownMenuItem>
          <DropdownMenuItem onClick={() => setTheme("dark")} className="gap-2">
            <Moon className="size-4" />
            <span className="flex-1">{t("rail.themeDark")}</span>
            {theme === "dark" && <Check className="size-4 text-primary" />}
          </DropdownMenuItem>
        </DropdownMenuSubContent>
      </DropdownMenuPortal>
    </DropdownMenuSub>
  )
}

function AccountMenu() {
  const { t } = useTranslation()
  const navigate = useNavigate()
  const { isMobile } = useSidebar()
  const { user, logout } = useAuth()
  const name = user?.displayName || user?.email || ""

  return (
    <SidebarMenu>
      <SidebarMenuItem>
        <DropdownMenu>
          <DropdownMenuTrigger asChild>
            <SidebarMenuButton
              size="lg"
              aria-label={t("rail.account")}
              className="data-[state=open]:bg-sidebar-accent data-[state=open]:text-sidebar-accent-foreground"
            >
              <PersonAvatar name={name} className="size-8 rounded-lg" />
              <div className="grid flex-1 text-left text-sm leading-tight">
                <span className="truncate font-medium">{name}</span>
                <span className="truncate text-xs text-muted-foreground">
                  {user?.email}
                </span>
              </div>
              <EllipsisVertical className="ml-auto size-4" />
            </SidebarMenuButton>
          </DropdownMenuTrigger>
          <DropdownMenuContent
            side={isMobile ? "bottom" : "right"}
            align="end"
            sideOffset={4}
            className="min-w-56"
          >
            <DropdownMenuLabel className="text-xs font-normal text-muted-foreground">
              {user?.displayName}
              <div>{user?.email}</div>
            </DropdownMenuLabel>
            <DropdownMenuSeparator />
            <ThemeSubMenu />
            <DropdownMenuSeparator />
            <DropdownMenuItem
              onClick={() =>
                // On to the provider to sign out there too; it sends the
                // browser back to /login?signedOut.
                void logout().then((endSessionUrl) =>
                  endSessionUrl
                    ? window.location.assign(endSessionUrl)
                    : navigate("/login?signedOut", { replace: true })
                )
              }
            >
              <LogOut className="mr-2 size-4" />
              {t("rail.logout")}
            </DropdownMenuItem>
          </DropdownMenuContent>
        </DropdownMenu>
      </SidebarMenuItem>
    </SidebarMenu>
  )
}

export function MainSidebar({ sidebar }: { sidebar: SidebarWidth }) {
  const { t } = useTranslation()
  // Settings appear once there is a section this user may open.
  const showSettings = useSettingsSections().length > 0

  return (
    <Sidebar collapsible="icon">
      <SidebarHeader>
        <SidebarMenu>
          <SidebarMenuItem>
            <SidebarMenuButton
              asChild
              className="data-[slot=sidebar-menu-button]:p-1.5!"
            >
              <Link to="/">
                <AppLogo />
                <span className="text-base font-semibold">{t("app.name")}</span>
              </Link>
            </SidebarMenuButton>
          </SidebarMenuItem>
        </SidebarMenu>
      </SidebarHeader>

      <SidebarContent>
        <ProjectTree />

        <SidebarGroup className="mt-auto">
          <SidebarGroupContent>
            <SidebarMenu>
              {showSettings && (
                <NavItem
                  to="/settings"
                  labelKey="rail.settings"
                  icon={Settings}
                />
              )}
            </SidebarMenu>
          </SidebarGroupContent>
        </SidebarGroup>
      </SidebarContent>

      <SidebarFooter>
        <UsageIndicator />
        <AccountMenu />
      </SidebarFooter>
      {/* Drag the edge to resize the menu; click it (or Ctrl+B) to fold it to icons. */}
      <SidebarResizeHandle sidebar={sidebar} />
    </Sidebar>
  )
}

export default MainSidebar
