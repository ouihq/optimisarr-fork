import { test } from 'node:test'
import assert from 'node:assert/strict'
import { readFileSync } from 'node:fs'
import { join } from 'node:path'
import { forgetStoredAdminToken, storedAdminToken } from './stored-admin-token.ts'

test('a token stored by an earlier version stays until it is forgotten', () => {
  const stored = new Map([['optimisarr.adminToken', ' old-token ']])
  Object.assign(globalThis, {
    localStorage: {
      getItem: (key: string) => stored.get(key) ?? null,
      removeItem: (key: string) => stored.delete(key),
    },
  })

  assert.equal(storedAdminToken(), 'old-token')
  assert.equal(storedAdminToken(), 'old-token')
  forgetStoredAdminToken()
  assert.equal(stored.size, 0)
  assert.equal(storedAdminToken(), null)
})

test('the stored token is forgotten only after sign-in, a refusal, or when none is needed', () => {
  const auth = readFileSync(join(import.meta.dirname, 'stores/auth.svelte.ts'), 'utf8')

  assert.match(auth, /await api\.signIn\(trimmed\)\s+forgetStoredAdminToken\(\)/)
  assert.match(auth, /instanceof AuthRequiredError && trimmed === storedAdminToken\(\)\) forgetStoredAdminToken\(\)/)
  assert.match(auth, /if \(!required\) forgetStoredAdminToken\(\)/)
})

test('the admin token is never stored or handed to the hub connection', () => {
  const source = (name: string) => readFileSync(join(import.meta.dirname, name), 'utf8')

  assert.doesNotMatch(source('api.ts') + source('stores/auth.svelte.ts'), /localStorage/)
  assert.doesNotMatch(source('realtime.ts'), /accessTokenFactory|access_token/)
})
