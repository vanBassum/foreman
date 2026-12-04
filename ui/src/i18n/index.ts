import i18n from "i18next"
import { initReactI18next } from "react-i18next"

import en from "./en.json"

/* -------------------------------------------------------------------------- */
/*  All UI text lives in en.json, bundled with the app: no server, no         */
/*  language detection. A text change is an edit to that file.                */
/*                                                                            */
/*  Keys are flat ("login.title"), so the key and namespace separators are   */
/*  off: a dot is part of the key, not a path into nested JSON.              */
/*  i18next.d.ts types t() against en.json, so an unknown key fails tsc.     */
/* -------------------------------------------------------------------------- */

export type TranslationKey = keyof typeof en

void i18n.use(initReactI18next).init({
  lng: "en",
  fallbackLng: "en",
  resources: { en: { translation: en } },
  keySeparator: false,
  nsSeparator: false,
  // React escapes what it renders; escaping here as well would show &amp;.
  interpolation: { escapeValue: false },
  // Resources are inline, so init is synchronous and the first render already
  // has its text.
  initAsync: false,
})

export default i18n
