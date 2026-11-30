import { invoke } from '@tauri-apps/api/core'
import { getEntraConfig, validateEntraConfig } from './entra'

export class ApiRequestError extends Error {
  readonly status: number

  constructor(message: string, status: number) {
    super(message)
    this.status = status
  }
}

export async function requestApi<T>(
  path: string,
  token: string,
  sessionId: string | null,
  method = 'GET',
  body?: unknown,
): Promise<T> {
  const config = validateEntraConfig(getEntraConfig())
  let response: Response
  try {
    response = await fetch(new URL(path, `${config.apiBaseUrl}/`), {
      method,
      cache: 'no-store',
      headers: {
        Authorization: `Bearer ${token}`,
        ...(sessionId ? { 'X-Techspire-Session': sessionId } : {}),
        ...(body !== undefined ? { 'Content-Type': 'application/json' } : {}),
      },
      ...(body !== undefined ? { body: JSON.stringify(body) } : {}),
    })
  } catch {
    throw new Error('Could not reach the API. Check its HTTPS address and certificate trust.')
  }

  if (!response.ok) {
    const responseText = await response.text()
    let message = ''
    try {
      const payload = JSON.parse(responseText) as { error?: unknown }
      if (typeof payload.error === 'string') message = payload.error
    } catch {
      message = ''
    }

    if (response.status === 401) {
      throw new ApiRequestError('Your sign-in or 30-minute session has expired. Sign in again.', 401)
    }
    if (response.status === 403) {
      throw new ApiRequestError(message || 'Your Entra account is missing permission for this action.', 403)
    }
    throw new ApiRequestError(message || `The API request failed (HTTP ${response.status}).`, response.status)
  }

  if (response.status === 204) return undefined as T
  return await response.json() as T
}

export async function requestAuthenticatedApi<T>(
  path: string,
  method = 'GET',
  body?: unknown,
): Promise<T> {
  const [token, sessionId] = await Promise.all([
    invoke<string>('get_access_token'),
    invoke<string | null>('get_app_session_id'),
  ])
  if (!sessionId) throw new ApiRequestError('Your API session has expired. Sign in again.', 401)
  return requestApi<T>(path, token, sessionId, method, body)
}
