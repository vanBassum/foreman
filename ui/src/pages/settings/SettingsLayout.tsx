import { NavLink, Outlet, useLocation } from "react-router-dom"
import { useTranslation } from "react-i18next"
import { Bot, Server, Users, type LucideIcon } from "lucide-react"

import { buttonVariants } from "@/components/ui/button"
import type { TranslationKey } from "@/i18n"
import { cn } from "@/lib/utils"
import { useAuth } from "@/providers/AuthProvider"

type SettingsPage = {
  to: string
  labelKey: TranslationKey
}

type SettingsSection = SettingsPage & {
  icon: LucideIcon
  adminOnly?: boolean
  /** Its pages, shown below it while it is open; `to` then opens the first. */
  pages?: SettingsPage[]
}

/**
 * The settings screen's sections: what is the user's own or the whole
 * Foreman's, never one project's (that is managed in the project itself).
 * New ones are added here and get a route under /settings.
 */
export const SETTINGS_SECTIONS: SettingsSection[] = [
  {
    to: "/settings/workers",
    labelKey: "settings.workers",
    icon: Server,
  },
  {
    to: "/settings/ai",
    labelKey: "settings.ai",
    icon: Bot,
  },
  {
    to: "/settings/users",
    labelKey: "settings.users",
    icon: Users,
    adminOnly: true,
  },
]

export function useSettingsSections(): SettingsSection[] {
  const { user } = useAuth()
  return SETTINGS_SECTIONS.filter(
    (section) => !section.adminOnly || user?.isAdmin
  )
}

const linkClass = (isActive: boolean, extra?: string) =>
  cn(
    buttonVariants({ variant: isActive ? "secondary" : "ghost", size: "lg" }),
    "shrink-0 justify-start text-sm",
    isActive && "font-medium",
    extra
  )

export default function SettingsLayout() {
  const { t } = useTranslation()
  const { pathname } = useLocation()
  const sections = useSettingsSections()

  return (
    // On a phone the sections are a row above the page, scrolling sideways.
    <div className="flex min-h-0 flex-1 flex-col md:flex-row">
      <nav className="flex shrink-0 gap-1 overflow-x-auto border-b p-2 md:w-56 md:flex-col md:overflow-x-visible md:border-r md:border-b-0 md:p-3">
        <p className="hidden px-2 pb-2 text-sm font-semibold md:block">
          {t("settings.title")}
        </p>
        {sections.map(({ to, labelKey, icon: Icon, pages }) => {
          const open = pathname.startsWith(to)
          return (
            <div key={to} className="contents md:flex md:flex-col md:gap-1">
              <NavLink
                to={pages?.[0]?.to ?? to}
                className={() => linkClass(open && !pages)}
              >
                <Icon />
                {t(labelKey)}
              </NavLink>
              {open &&
                pages?.map((page) => (
                  <NavLink
                    key={page.to}
                    to={page.to}
                    className={({ isActive }) => linkClass(isActive, "md:ml-6")}
                  >
                    {t(page.labelKey)}
                  </NavLink>
                ))}
            </div>
          )
        })}
      </nav>
      <div className="flex min-h-0 min-w-0 flex-1 flex-col">
        <Outlet />
      </div>
    </div>
  )
}
