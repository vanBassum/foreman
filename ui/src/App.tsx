import { Suspense, lazy } from "react"
import { useTranslation } from "react-i18next"
import { Navigate, Route, Routes, useParams } from "react-router-dom"
import { Toaster } from "sonner"

import { AppShell } from "@/components/shell/AppShell"
import { TooltipProvider } from "@/components/ui/tooltip"
import { AdminGuard, AuthGuard } from "@/lib/AuthGuard"

const LoginPage = lazy(() => import("./pages/LoginPage"))
const ConnectPage = lazy(() => import("./pages/ConnectPage"))
const PairPage = lazy(() => import("./pages/PairPage"))
const WorkspacePage = lazy(() => import("./pages/workspace/WorkspacePage"))
const ProjectsOverview = lazy(() => import("./pages/projects/ProjectsOverview"))
const ProjectLayout = lazy(() => import("./pages/projects/ProjectLayout"))
const ProjectOverview = lazy(() => import("./pages/projects/ProjectOverview"))
const ProjectRepositories = lazy(
  () => import("./pages/projects/ProjectRepositories")
)
const ProjectPeople = lazy(() => import("./pages/projects/ProjectPeople"))
const ProjectRunners = lazy(() => import("./pages/projects/ProjectRunners"))
const ProjectSessions = lazy(() => import("./pages/projects/ProjectSessions"))
const ProjectGoals = lazy(() => import("./pages/projects/ProjectGoals"))
const ProjectGeneral = lazy(() => import("./pages/projects/ProjectGeneral"))
const EnvironmentPage = lazy(() => import("./pages/workspace/EnvironmentPage"))
const SettingsLayout = lazy(() => import("./pages/settings/SettingsLayout"))
const SettingsIndex = lazy(() => import("./pages/settings/SettingsIndex"))
const UsersPage = lazy(() => import("./pages/settings/UsersPage"))
const AiPage = lazy(() => import("./pages/settings/AiPage"))
const WorkersPage = lazy(() => import("./pages/settings/WorkersPage"))

/** A part of a project that does not exist: its overview instead. */
function ProjectIndexRedirect() {
  const { projectId = "" } = useParams()
  return <Navigate to={`/projects/${projectId}`} replace />
}

/** A part's old address under Settings: its own tab now. */
function ProjectSettingsRedirect() {
  const { projectId = "", part = "" } = useParams()
  return <Navigate to={`/projects/${projectId}/${part}`} replace />
}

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

            {/* Projects: the overview of all, and one workspace per project
                with its parts as tabs. Everything about a project is here. */}
            <Route path="/projects" element={<ProjectsOverview />} />
            <Route path="/projects/:projectId" element={<ProjectLayout />}>
              <Route index element={<ProjectOverview />} />
              <Route path="sessions" element={<ProjectSessions />} />
              <Route path="goals" element={<ProjectGoals />} />
              <Route path="environment" element={<EnvironmentPage />} />
              <Route path="general" element={<ProjectGeneral />} />
              <Route path="repositories" element={<ProjectRepositories />} />
              <Route path="people" element={<ProjectPeople />} />
              <Route path="runners" element={<ProjectRunners />} />
              {/* Where these were when they were grouped under Settings. */}
              <Route
                path="settings"
                element={<Navigate to="../general" replace />}
              />
              <Route
                path="settings/:part"
                element={<ProjectSettingsRedirect />}
              />
              <Route path="*" element={<ProjectIndexRedirect />} />
            </Route>

            {/* Settings: one screen, a section per subject. Sections are
                listed in SettingsLayout (SETTINGS_SECTIONS). */}
            <Route path="/settings" element={<SettingsLayout />}>
              <Route index element={<SettingsIndex />} />
              {/* Projects moved out of the settings: old links land on the overview. */}
              <Route
                path="projects/*"
                element={<Navigate to="/projects" replace />}
              />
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
