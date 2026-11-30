import { describe, expect, it } from 'vitest'
import {
  createAuthorizationUrl,
  parseOAuthCallback,
  type EntraConfig,
} from './entra'

const config: EntraConfig = {
  tenantId: '221dfe68-639d-40c7-adfd-e613fc3e6098',
  desktopClientId: '4a1a2cf2-34bf-4b9f-984b-d3a58e91b308',
  apiClientId: 'c586f11c-f9e4-49b0-8c95-a8c238d79304',
  apiBaseUrl: 'https://api.example.test',
}

describe('Entra native OAuth helpers', () => {
  it('creates a PKCE authorization request for the registered loopback URI', () => {
    const url = createAuthorizationUrl(
      config,
      'http://localhost:49152',
      { challenge: 'challenge-value', state: 'random-state' },
    )

    expect(url.origin).toBe('https://login.microsoftonline.com')
    expect(url.pathname).toBe(`/${config.tenantId}/oauth2/v2.0/authorize`)
    expect(url.searchParams.get('redirect_uri')).toBe('http://localhost:49152')
    expect(url.searchParams.get('scope')).toContain(`api://${config.apiClientId}/access_as_user`)
    expect(url.searchParams.get('code_challenge_method')).toBe('S256')
  })

  it('accepts only a state-matched callback on the temporary localhost port', () => {
    expect(parseOAuthCallback(
      'http://127.0.0.1:49152/?code=one-time-code&state=random-state',
      49152,
      'random-state',
    )).toBe('one-time-code')
    expect(() => parseOAuthCallback(
      'http://127.0.0.1:49153/?code=one-time-code&state=random-state',
      49152,
      'random-state',
    )).toThrow(/unexpected callback/i)
    expect(() => parseOAuthCallback(
      'http://127.0.0.1:49152/?code=one-time-code&state=wrong',
      49152,
      'random-state',
    )).toThrow(/could not be verified/i)
  })
})
