export interface EntraConfig {
  tenantId: string
  desktopClientId: string
  apiClientId: string
  apiBaseUrl: string
}

export interface PkceParameters {
  verifier: string
  challenge: string
  state: string
}

export function getEntraConfig(): EntraConfig {
  return {
    tenantId: import.meta.env.VITE_ENTRA_TENANT_ID?.trim() ?? '',
    desktopClientId: import.meta.env.VITE_ENTRA_DESKTOP_CLIENT_ID?.trim() ?? '',
    apiClientId: import.meta.env.VITE_ENTRA_API_CLIENT_ID?.trim() ?? '',
    apiBaseUrl: import.meta.env.VITE_API_BASE_URL?.trim().replace(/\/+$/, '') ?? '',
  }
}

export function validateEntraConfig(config: EntraConfig) {
  for (const id of [config.tenantId, config.desktopClientId, config.apiClientId]) {
    if (!/^[\da-f]{8}-([\da-f]{4}-){3}[\da-f]{12}$/i.test(id)) {
      throw new Error('Entra tenant and application IDs must be configured before sign-in.')
    }
  }
  if (!config.apiBaseUrl) {
    throw new Error('The API URL is not configured. Contact the administrator.')
  }
  let apiUrl: URL
  try {
    apiUrl = new URL(config.apiBaseUrl)
  } catch {
    throw new Error('The configured API URL is invalid.')
  }
  const isLocalHttp = import.meta.env.DEV
    && apiUrl.protocol === 'http:'
    && ['localhost', '127.0.0.1', '[::1]'].includes(apiUrl.hostname)
  if (apiUrl.protocol !== 'https:' && !isLocalHttp) {
    throw new Error('The API must use HTTPS outside local development.')
  }
  return { ...config, apiBaseUrl: apiUrl.origin }
}

export function createAuthorizationUrl(
  config: Pick<EntraConfig, 'tenantId' | 'desktopClientId' | 'apiClientId'>,
  redirectUri: string,
  pkce: Pick<PkceParameters, 'challenge' | 'state'>,
) {
  const url = new URL(`https://login.microsoftonline.com/${config.tenantId}/oauth2/v2.0/authorize`)
  url.search = new URLSearchParams({
    client_id: config.desktopClientId,
    response_type: 'code',
    redirect_uri: redirectUri,
    response_mode: 'query',
    scope: `openid profile offline_access api://${config.apiClientId}/access_as_user`,
    state: pkce.state,
    code_challenge: pkce.challenge,
    code_challenge_method: 'S256',
    prompt: 'select_account',
  }).toString()
  return url
}

export async function createPkceParameters(): Promise<PkceParameters> {
  const verifier = base64Url(crypto.getRandomValues(new Uint8Array(32)))
  const digest = await crypto.subtle.digest('SHA-256', new TextEncoder().encode(verifier))
  const state = base64Url(crypto.getRandomValues(new Uint8Array(32)))
  return {
    verifier,
    challenge: base64Url(new Uint8Array(digest)),
    state,
  }
}

export function parseOAuthCallback(callback: string, port: number, expectedState: string) {
  let url: URL
  try {
    url = new URL(callback)
  } catch {
    throw new Error('The Entra sign-in returned an invalid callback.')
  }
  const host = url.hostname.replace(/^\[|\]$/g, '')
  if (
    url.protocol !== 'http:'
    || !['localhost', '127.0.0.1', '::1'].includes(host)
    || url.port !== String(port)
    || url.pathname !== '/'
  ) {
    throw new Error('The Entra sign-in returned an unexpected callback address.')
  }
  if (url.searchParams.get('state') !== expectedState) {
    throw new Error('The Entra sign-in could not be verified. Please try again.')
  }
  const providerError = url.searchParams.get('error')
  if (providerError) {
    const description = url.searchParams.get('error_description')?.slice(0, 240)
    throw new Error(description || 'Entra sign-in was not completed.')
  }
  const code = url.searchParams.get('code')
  if (!code) throw new Error('Entra did not return an authorization code.')
  return code
}

function base64Url(bytes: Uint8Array) {
  let binary = ''
  for (const byte of bytes) binary += String.fromCharCode(byte)
  return btoa(binary).replace(/\+/g, '-').replace(/\//g, '_').replace(/=+$/, '')
}
