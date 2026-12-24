import {
  api,
  AuthRequiredError,
  setAuthRequiredHandler,
} from '../api'
import { forgetStoredAdminToken, storedAdminToken } from '../stored-admin-token'

function createAuth() {
  let checked = $state(false)
  let required = $state(false)
  let signedIn = $state(false)
  let error = $state<string | null>(null)
  let checking = $state(false)

  function requireLogin() {
    required = true
    checked = true
    signedIn = false
    error = 'Enter the Optimisarr admin token to continue.'
  }

  async function check() {
    checking = true
    const stored = storedAdminToken()
    try {
      const status = await api.authStatus()
      required = status.required
      if (!required) forgetStoredAdminToken()
      if (required && stored) {
        await login(stored)
        return
      }
      if (required) {
        await api.settings()
        signedIn = true
      }
      error = null
    } catch (err) {
      error = err instanceof AuthRequiredError
        ? 'Enter the Optimisarr admin token to continue.'
        : err instanceof Error ? err.message : 'Unable to check authentication'
    } finally {
      checked = true
      checking = false
    }
  }

  async function login(nextToken: string) {
    const trimmed = nextToken.trim()
    if (!trimmed) {
      error = 'Enter the admin token.'
      return
    }

    checking = true
    try {
      await api.signIn(trimmed)
      forgetStoredAdminToken()
      signedIn = true
      error = null
    } catch (err) {
      signedIn = false
      // Refused outright: keeping it would only repeat the refusal. Throttled or offline: keep it.
      if (err instanceof AuthRequiredError && trimmed === storedAdminToken()) forgetStoredAdminToken()
      error = err instanceof AuthRequiredError
        ? 'That admin token was not accepted.'
        : err instanceof Error ? err.message : 'Unable to sign in'
    } finally {
      checking = false
    }
  }

  async function signOut() {
    await api.signOut()
    // Drops every live connection and cached page along with the session.
    location.reload()
  }

  setAuthRequiredHandler(requireLogin)

  return {
    check,
    login,
    signOut,
    get checked() {
      return checked
    },
    get required() {
      return required
    },
    get signedIn() {
      return signedIn
    },
    get error() {
      return error
    },
    get checking() {
      return checking
    },
    get canUseApp() {
      return checked && (!required || signedIn)
    },
  }
}

export const auth = createAuth()
