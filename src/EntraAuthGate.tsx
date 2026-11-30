 import { startTransition, useEffect, useRef, useState, type ReactNode } from 'react'
import { invoke } from '@tauri-apps/api/core'
import { cancel, onInvalidUrl, onUrl, start } from '@fabianlars/tauri-plugin-oauth'
import { openUrl } from '@tauri-apps/plugin-opener'
import { ApiRequestError, requestApi } from './apiClient'
import { loadLocalAppData } from './database'
import type { AppData } from './domain'
import {
  createAuthorizationUrl,
  createPkceParameters,
  getEntraConfig,
  parseOAuthCallback,
  validateEntraConfig,
} from './entra'
import {
  ENTRA_USER_PRESET_LOCKED_PAGES,
  SALES_MANAGER_PRESET_LOCKED_PAGES,
  SESSION_IDLE_MS,
  type UserProfile,
  type UserRole,
} from './auth'
import './auth.css'

type Props = {
  children: (
    user: UserProfile,
    users: UserProfile[],
    onSaveUsers: (users: UserProfile[]) => void,
    identityManaged?: boolean,
  ) => ReactNode
}

type ApiIdentity = {
  objectId: string
  displayName: string | null
  userPrincipalName: string | null
  roles: string[]
}

export default function EntraAuthGate({ children }: Props) {
  const [user, setUser] = useState<UserProfile | null>(null)
  const [sessionId, setSessionId] = useState<string | null>(null)
  const [workspaceReady, setWorkspaceReady] = useState(false)
  const [migrationData, setMigrationData] = useState<AppData | null>(null)
  const [workspaceAdminRequired, setWorkspaceAdminRequired] = useState(false)
  const [loading, setLoading] = useState(true)
  const [busy, setBusy] = useState(false)
  const [migrationBusy, setMigrationBusy] = useState(false)
  const [error, setError] = useState('')
  const lastActivity = useRef(0)
  const lastHeartbeat = useRef(0)
  const heartbeatInFlight = useRef(false)
  const endingSession = useRef(false)

  function toUser(identity: ApiIdentity): UserProfile {
    const role: UserRole = identity.roles.includes('admin')
      ? 'admin'
      : identity.roles.includes('sales_manager') ? 'sales_manager' : 'user'
    const username = identity.userPrincipalName || identity.objectId
    const fullName = identity.displayName || username
    return {
      id: identity.objectId,
      username,
      password: '',
      mustChangePassword: false,
      role,
      fullName,
      jobTitle: role === 'admin' ? 'Administrator' : role === 'sales_manager' ? 'Sales Manager' : 'User',
      email: identity.userPrincipalName || '',
      mobile: '',
      lockedPages: role === 'admin'
        ? []
        : [...(role === 'sales_manager'
          ? SALES_MANAGER_PRESET_LOCKED_PAGES
          : ENTRA_USER_PRESET_LOCKED_PAGES)],
    }
  }

  async function loadIdentity(token: string, activeSessionId: string) {
    const identity = await requestApi<ApiIdentity>('/api/me', token, activeSessionId)
    if (
      typeof identity.objectId !== 'string'
      || (identity.userPrincipalName != null && typeof identity.userPrincipalName !== 'string')
      || (identity.displayName != null && typeof identity.displayName !== 'string')
      || !Array.isArray(identity.roles)
      || !identity.roles.every((role) => typeof role === 'string')
    ) {
      throw new Error('The API returned an invalid Entra profile.')
    }
    return toUser(identity)
  }

  async function inspectWorkspace(token: string, activeSessionId: string, currentUser: UserProfile) {
    const snapshot = await requestApi<{ initialized: boolean }>(
      '/api/data/status',
      token,
      activeSessionId,
    )
    if (!snapshot || typeof snapshot.initialized !== 'boolean') {
      throw new Error('The API returned an invalid shared workspace status.')
    }

    if (snapshot.initialized) {
      setWorkspaceReady(true)
      setMigrationData(null)
      setWorkspaceAdminRequired(false)
      return
    }

    setWorkspaceReady(false)
    if (currentUser.role !== 'admin') {
      setMigrationData(null)
      setWorkspaceAdminRequired(true)
      return
    }

    setWorkspaceAdminRequired(false)
    setMigrationData(await loadLocalAppData())
  }

  async function restoreSession(showLoading = true) {
    if (showLoading) setLoading(true)
    try {
      const activeSessionId = await invoke<string | null>('get_app_session_id')
      if (!activeSessionId) {
        await invoke('clear_auth')
        return
      }
      const token = await invoke<string>('get_access_token')
      const currentUser = await loadIdentity(token, activeSessionId)
      await inspectWorkspace(token, activeSessionId, currentUser)
      setSessionId(activeSessionId)
      setUser(currentUser)
      lastActivity.current = Date.now()
      lastHeartbeat.current = lastActivity.current
      setError('')
    } catch (cause) {
      if (cause instanceof ApiRequestError && (cause.status === 401 || cause.status === 403)) {
        await invoke('clear_auth')
      }
      setError(cause instanceof Error ? cause.message : 'Could not restore the Entra session.')
    } finally {
      startTransition(() => setLoading(false))
    }
  }

  useEffect(() => {
    let active = true
    queueMicrotask(() => {
      if (active) void restoreSession(false)
    })
    return () => {
      active = false
    }
  }, [])

  async function signOut(message: string) {
    if (endingSession.current) return
    endingSession.current = true
    let endError = ''
    try {
      const activeSessionId = await invoke<string | null>('get_app_session_id')
      if (activeSessionId) {
        const token = await invoke<string>('get_access_token')
        await requestApi('/api/session/end', token, activeSessionId, 'POST')
      }
    } catch (cause) {
      endError = cause instanceof Error ? cause.message : 'The API did not confirm sign-out.'
    }
    try {
      await invoke('clear_auth')
    } catch (cause) {
      endError = cause instanceof Error ? cause.message : 'Could not clear the local sign-in.'
    }
    setUser(null)
    setSessionId(null)
    setWorkspaceReady(false)
    setMigrationData(null)
    setWorkspaceAdminRequired(false)
    setError(endError ? `${message} ${endError}` : message)
    endingSession.current = false
  }

  async function importCurrentDesktopData() {
    if (!migrationData || !sessionId || migrationBusy) return
    setMigrationBusy(true)
    setError('')
    try {
      const token = await invoke<string>('get_access_token')
      await requestApi('/api/data/import', token, sessionId, 'POST', migrationData)
      setWorkspaceReady(true)
      setMigrationData(null)
    } catch (cause) {
      setError(cause instanceof Error ? cause.message : 'Could not import this desktop’s data.')
    } finally {
      setMigrationBusy(false)
    }
  }

  useEffect(() => {
    if (!user || !sessionId) return

    const recordActivity = (event: Event) => {
      if (event.isTrusted) lastActivity.current = Date.now()
    }
    const events = ['pointerdown', 'keydown', 'input', 'wheel', 'drop']
    for (const event of events) window.addEventListener(event, recordActivity, true)
    const interval = window.setInterval(async () => {
      const now = Date.now()
      if (now - lastActivity.current >= SESSION_IDLE_MS) {
        await signOut('Your session ended after 30 minutes of inactivity.')
        return
      }
      if (
        now - lastActivity.current < 60_000
        && now - lastHeartbeat.current >= 60_000
        && !heartbeatInFlight.current
      ) {
        heartbeatInFlight.current = true
        try {
          const token = await invoke<string>('get_access_token')
          await requestApi('/api/session/heartbeat', token, sessionId, 'POST')
          lastHeartbeat.current = Date.now()
        } catch (cause) {
          await signOut(cause instanceof Error ? cause.message : 'The API session could not be renewed.')
        } finally {
          heartbeatInFlight.current = false
        }
      }
    }, 1000)

    return () => {
      for (const event of events) window.removeEventListener(event, recordActivity, true)
      window.clearInterval(interval)
    }
  }, [sessionId, user])

  async function signIn() {
    let port: number | undefined
    let unlistenUrl: (() => void) | undefined
    let unlistenInvalidUrl: (() => void) | undefined
    let callbackTimer: number | undefined
    let callbackReceived = false
    setBusy(true)
    setError('')

    try {
      const config = validateEntraConfig(getEntraConfig())
      const pkce = await createPkceParameters()
      await invoke('clear_auth')
      port = await start()
      const redirectUri = `http://localhost:${port}`
      let resolveCallback!: (url: string) => void
      let rejectCallback!: (cause: Error) => void
      const callbackPromise = new Promise<string>((resolve, reject) => {
        resolveCallback = resolve
        rejectCallback = reject
      })
      unlistenUrl = await onUrl((url) => {
        callbackReceived = true
        resolveCallback(url)
      })
      unlistenInvalidUrl = await onInvalidUrl(() => {
        callbackReceived = true
        rejectCallback(new Error('The Entra sign-in callback was invalid. Please try again.'))
      })
      callbackTimer = window.setTimeout(
        () => rejectCallback(new Error('Sign-in timed out. Please try again.')),
        5 * 60 * 1000,
      )
      await openUrl(createAuthorizationUrl(config, redirectUri, pkce).toString())
      const callback = await callbackPromise
      const code = parseOAuthCallback(callback, port, pkce.state)
      const scope = `openid profile offline_access api://${config.apiClientId}/access_as_user`
      await invoke('exchange_auth_code', {
        code,
        codeVerifier: pkce.verifier,
        redirectUri,
        tenantId: config.tenantId,
        clientId: config.desktopClientId,
        apiClientId: config.apiClientId,
        scope,
      })
      const token = await invoke<string>('get_access_token')
      const session = await requestApi<{ sessionId: string }>('/api/session/start', token, null, 'POST')
      if (!/^[\da-f]{64}$/i.test(session.sessionId)) {
        throw new Error('The API returned an invalid session identifier.')
      }
      await invoke('set_app_session_id', { sessionId: session.sessionId })
      const currentUser = await loadIdentity(token, session.sessionId)
      await inspectWorkspace(token, session.sessionId, currentUser)
      setSessionId(session.sessionId)
      setUser(currentUser)
      lastActivity.current = Date.now()
      lastHeartbeat.current = lastActivity.current
      setError('')
    } catch (cause) {
      try {
        await invoke('clear_auth')
      } catch {
        setError('Sign-in failed, and the local token could not be cleared. Restart the app before trying again.')
        setBusy(false)
        return
      }
      setSessionId(null)
      setUser(null)
      setError(
        cause instanceof Error
          ? cause.message
          : typeof cause === 'string' ? cause : 'Entra sign-in failed.',
      )
    } finally {
      if (callbackTimer !== undefined) window.clearTimeout(callbackTimer)
      unlistenUrl?.()
      unlistenInvalidUrl?.()
      if (port !== undefined && !callbackReceived) {
        try {
          await cancel(port)
        } catch {
          await invoke('clear_auth')
          setSessionId(null)
          setUser(null)
          setError('Could not stop the temporary sign-in listener. Restart the app before trying again.')
        }
      }
      setBusy(false)
    }
  }

  if (loading) {
    return <main className="auth-shell"><section className="auth-card">
      <div className="auth-brand"><span>ts</span><div><strong>TECHSPIRE IT</strong><small>QUOTATION BUILDER</small></div></div>
      <div className="auth-heading"><small>SECURE WORKSPACE</small><h1>Checking sign-in</h1><p>Verifying your Entra session with the API.</p></div>
    </section></main>
  }

  if (!user) {
    return <main className="auth-shell">
      <section className="auth-card">
        <div className="auth-brand"><span>ts</span><div><strong>TECHSPIRE IT</strong><small>QUOTATION BUILDER</small></div></div>
        <div className="auth-heading"><small>SECURE ENTRA WORKSPACE</small><h1>Welcome</h1><p>Sign in with your Techspire Microsoft account to continue.</p></div>
        {error && <p className="auth-error" role="alert">{error}</p>}
        <div className="auth-form">
          <button type="button" disabled={busy} onClick={() => void signIn()}>
            {busy ? 'Waiting for Microsoft sign-in…' : 'Sign in with Microsoft'}
          </button>
          {error.startsWith('Could not reach the API') && <button type="button" disabled={busy} onClick={() => void restoreSession()}>Retry connection</button>}
        </div>
        <p className="auth-help">If access is denied, ask an administrator to assign your Entra app role.</p>
      </section>
    </main>
  }

  if (!workspaceReady) {
    const localCounts = migrationData
      ? [
          `${migrationData.clients.length} clients`,
          `${migrationData.catalogue.length} catalogue items`,
          `${migrationData.quotations.length} quotations`,
          `${migrationData.packages.length} packages`,
          `${migrationData.templates.length} smart templates`,
          `${migrationData.quoteTemplates.length} quotation templates`,
        ].join(', ')
      : ''
    return <main className="auth-shell">
      <section className="auth-card">
        <div className="auth-brand"><span>ts</span><div><strong>TECHSPIRE IT</strong><small>QUOTATION BUILDER</small></div></div>
        <div className="auth-heading">
          <small>SHARED WORKSPACE</small>
          <h1>{workspaceAdminRequired ? 'Administrator setup required' : 'Import this desktop’s data'}</h1>
          <p>
            {workspaceAdminRequired
              ? 'The SQL workspace is empty. Ask an Entra administrator to sign in and import the primary desktop’s data.'
              : migrationData
                ? `The shared SQL workspace is empty. This desktop has ${localCounts}. Importing is allowed only while the server is empty; the local SQLite database will be kept as a backup.`
                : 'Preparing a preview of this desktop’s local data…'}
          </p>
        </div>
        {error && <p className="auth-error" role="alert">{error}</p>}
        <div className="auth-form">
          {migrationData && <button type="button" disabled={migrationBusy} onClick={() => void importCurrentDesktopData()}>
            {migrationBusy ? 'Importing shared data…' : 'Import this desktop’s data'}
          </button>}
          <button type="button" disabled={migrationBusy} onClick={() => void signOut('You have been signed out.')}>Sign out</button>
        </div>
      </section>
    </main>
  }

  const initials = user.fullName.split(/\s+/).filter(Boolean).slice(0, 2).map((part) => part[0]).join('').toUpperCase() || 'TS'
  return <div className="authenticated-app">
    <div className="session-bar">
      <div className="session-profile">
        <span className="session-avatar">{initials}</span>
        <span><strong>{user.fullName}</strong><small>{user.jobTitle}</small></span>
      </div>
      <button className="session-signout" disabled={busy} onClick={() => void signOut('You have been signed out.')}>Sign out</button>
    </div>
    {children(user, [user], () => undefined, true)}
  </div>
}
