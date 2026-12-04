import { Fragment, useState } from "react"
import { usePanelRef } from "react-resizable-panels"

import { useIsMobile } from "@/hooks/use-mobile"
import {
  ResizableHandle,
  ResizablePanel,
  ResizablePanelGroup,
} from "@/components/ui/resizable"

import { MobileWorkspace } from "./MobileWorkspace"
import { SessionPane } from "./SessionPane"
import { ToolPanel } from "./ToolPanel"
import { useWorkspace } from "./WorkspaceProvider"

/** Height of the tool panel's bar: what is left of the panel when it is folded away. */
const TOOL_BAR = 37

/**
 * The start screen: open sessions on top, side by side, and the workers'
 * terminals and files below. Every boundary can be dragged; the
 * bottom panel folds down to its bar. A phone gets one session at a time,
 * with tabs instead.
 */
export default function WorkspacePage() {
  return useIsMobile() ? <MobileWorkspace /> : <SplitWorkspace />
}

function SplitWorkspace() {
  const { panes } = useWorkspace()
  const tools = usePanelRef()
  const [toolsCollapsed, setToolsCollapsed] = useState(false)

  return (
    <ResizablePanelGroup orientation="vertical" className="min-h-0 flex-1">
      <ResizablePanel id="sessions" minSize={160}>
        <ResizablePanelGroup orientation="horizontal">
          {panes.map((pane, i) => (
            <Fragment key={pane.id}>
              {i > 0 && <ResizableHandle />}
              <ResizablePanel id={pane.id} minSize={280}>
                <SessionPane pane={pane} />
              </ResizablePanel>
            </Fragment>
          ))}
        </ResizablePanelGroup>
      </ResizablePanel>
      <ResizableHandle />
      <ResizablePanel
        id="tools"
        panelRef={tools}
        defaultSize="35"
        minSize={140}
        collapsible
        collapsedSize={TOOL_BAR}
        onResize={(size) => setToolsCollapsed(size.inPixels <= TOOL_BAR + 1)}
      >
        <ToolPanel
          collapsed={toolsCollapsed}
          onCollapsedChange={(collapse) =>
            collapse ? tools.current?.collapse() : tools.current?.expand()
          }
        />
      </ResizablePanel>
    </ResizablePanelGroup>
  )
}
