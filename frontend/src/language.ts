import { createContext, useCallback, useContext } from 'react'

export type Language = 'tr' | 'en'
export const LanguageContext = createContext<Language>('tr')
import { turkish } from './translations'

export function useText() {
  const language = useContext(LanguageContext)
  return useCallback((text: string) => language === 'tr' && Object.prototype.hasOwnProperty.call(turkish, text) ? turkish[text] : text, [language])
}
