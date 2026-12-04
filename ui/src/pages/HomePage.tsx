import { useTranslation } from "react-i18next"
import { House } from "lucide-react"

import { PageBody, PageHeader } from "@/components/Page"
import { useAuth } from "@/providers/AuthProvider"

/** The start screen. Foreman's own features come here. */
export default function HomePage() {
  const { t } = useTranslation()
  const { user } = useAuth()
  return (
    <div className="flex min-h-0 flex-1 flex-col">
      <PageHeader icon={<House />} title={t("home.title")} />
      <PageBody>
        <p className="text-sm text-muted-foreground">
          {t("home.welcome", { name: user?.displayName })}
        </p>
      </PageBody>
    </div>
  )
}
