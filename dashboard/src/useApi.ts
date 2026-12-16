import { useCallback, useEffect, useState } from 'react'
import { ApiError, api } from './api'

interface State<T> {
  data?: T
  error?: string
  path?: string
}

let onUnauthorized = () => {}
export const setUnauthorizedHandler = (handler: () => void) => (onUnauthorized = handler)

/** Loads a path and keeps it fresh. Old data stays visible while new data is on its way. */
export function useApi<T>(path: string, refreshMs?: number) {
  const [state, setState] = useState<State<T>>({})
  const [version, setVersion] = useState(0)
  const reload = useCallback(() => setVersion((current) => current + 1), [])

  useEffect(() => {
    const abort = new AbortController()
    const load = async () => {
      try {
        const data = await api<T>(path, { signal: abort.signal })
        setState({ data, path })
      } catch (error) {
        if (abort.signal.aborted) return
        if (error instanceof ApiError && error.status === 401) onUnauthorized()
        setState((current) => ({ ...current, error: error instanceof ApiError ? error.message : 'The gateway cannot be reached.' }))
      }
    }
    void load()
    const timer = refreshMs ? setInterval(() => document.visibilityState === 'visible' && void load(), refreshMs) : undefined
    return () => {
      abort.abort()
      clearInterval(timer)
    }
  }, [path, refreshMs, version])

  return { data: state.data, error: state.error, isStale: state.path !== path, reload }
}
