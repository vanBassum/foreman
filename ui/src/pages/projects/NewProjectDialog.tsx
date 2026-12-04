import { useNavigate } from "react-router-dom"

import { Dialog } from "@/components/ui/dialog"
import { useWorkspace } from "@/pages/workspace/WorkspaceProvider"

import { ProjectForm } from "./ProjectForms"

/**
 * Makes a project, from wherever it was asked for (the sidebar, the
 * projects overview), and opens it: a new project's next step is its
 * repositories.
 */
export function NewProjectDialog() {
  const navigate = useNavigate()
  const { newProjectOpen, closeNewProject } = useWorkspace()

  return (
    <Dialog
      open={newProjectOpen}
      onOpenChange={(open) => !open && closeNewProject()}
    >
      {newProjectOpen && (
        <ProjectForm
          project={null}
          onCancel={closeNewProject}
          onDone={(project) => {
            closeNewProject()
            navigate(`/projects/${project.id}`)
          }}
        />
      )}
    </Dialog>
  )
}
