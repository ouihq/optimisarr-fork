const ADMIN_TOKEN_KEY = 'optimisarr.adminToken'

/** Earlier versions kept the admin token in localStorage. It is read once to sign in without asking. */
export function storedAdminToken(): string | null {
  try {
    return localStorage.getItem(ADMIN_TOKEN_KEY)?.trim() || null
  } catch {
    return null
  }
}

/** Call once the token has signed in, was refused, or is not needed: not after a failed request. */
export function forgetStoredAdminToken() {
  try {
    localStorage.removeItem(ADMIN_TOKEN_KEY)
  } catch {
    // Storage is unavailable, so there is nothing to remove.
  }
}
