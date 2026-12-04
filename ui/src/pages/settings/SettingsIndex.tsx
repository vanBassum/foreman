import { Navigate } from "react-router-dom"

import { useSettingsSections } from "./SettingsLayout"

/** /settings opens the first section this user may see. */
export default function SettingsIndex() {
  const sections = useSettingsSections()
  return <Navigate to={sections[0]?.to ?? "/"} replace />
}
