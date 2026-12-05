import { Suspense, lazy } from "react"
import { useTranslation } from "react-i18next"
import { Navigate, Route, Routes } from "react-router-dom"
import { Toaster } from "sonner"

import { AppShell } from "@/components/shell/AppShell"
import { TooltipProvider } from "@/components/ui/tooltip"
import { AdminGuard, AuthGuard } from "@/lib/AuthGuard"

const LoginPage = lazy(() => import("./pages/LoginPage"))
const ConnectPage = lazy(() => import("./pages/ConnectPage"))
const PairPage = lazy(() => import("./pages/PairPage"))
const WorkspacePage = lazy(() => import("./pages/workspace/WorkspacePage"))
const ProjectPage = lazy(() => import("./pages/workspace/ProjectPage"))
const EnvironmentPage = lazy(() => import("./pages/workspace/EnvironmentPage"))
const SettingsLayout = lazy(() => import("./pages/settings/SettingsLayout"))
const SettingsIndex = lazy(() => import("./pages/settings/SettingsIndex"))
const UsersPage = lazy(() => import("./pages/settings/UsersPage"))
const AiPage = lazy(() => import("./pages/settings/AiPage"))
const ProjectsPage = lazy(() => import("./pages/settings/ProjectsPage"))
const WorkersPage = lazy(() => import("./pages/settings/WorkersPage"))

export default function App() {
  const { t } = useTranslation()

  return (
    <TooltipProvider>
      <Suspense
        fallback={
          <div className="p-4 text-sm text-muted-foreground">
            {t("common.loading")}
          </div>
        }
      >
        <Routes>
          <Route path="/login" element={<LoginPage />} />
          {/* An AI client's consent screen (OAuth): signed in, outside the menu. */}
          <Route
            path="/connect"
            element={
              <AuthGuard>
                <ConnectPage />
              </AuthGuard>
            }
          />

          {/* A daemon's pairing (device flow): signed in, outside the menu. */}
          <Route
            path="/pair"
            element={
              <AuthGuard>
                <PairPage />
              </AuthGuard>
            }
          />

          <Route
            element={
              <AuthGuard>
                <AppShell />
              </AuthGuard>
            }
          >
            <Route path="/" element={<WorkspacePage />} />
            <Route path="/projects/:projectId" element={<ProjectPage />} />
            <Route
              path="/projects/:projectId/environment"
              element={<EnvironmentPage />}
            />

            {/* Settings: one screen, a section per subject. Sections are
                listed in SettingsLayout (SETTINGS_SECTIONS). */}
            <Route path="/settings" element={<SettingsLayout />}>
              <Route index element={<SettingsIndex />} />
              <Route path="projects" element={<ProjectsPage />} />
              <Route path="workers" element={<WorkersPage />} />
              <Route path="ai" element={<AiPage />} />
              <Route
                path="users"
                element={
                  <AdminGuard>
                    <UsersPage />
                  </AdminGuard>
                }
              />
            </Route>
          </Route>

          <Route path="*" element={<Navigate to="/" replace />} />
        </Routes>
      </Suspense>
      <Toaster richColors />
    </TooltipProvider>
  )
}
