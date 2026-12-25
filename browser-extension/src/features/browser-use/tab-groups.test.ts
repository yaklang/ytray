import { expect, it, vi } from 'vitest'

vi.mock('wxt/browser', () => ({ browser: {} }))
import { matchesSiteGroup, siteKey } from './tab-groups'

it('uses registrable domains and isolates private-suffix tenants', () => {
  expect(siteKey('https://editor.news.co.uk/new?title=private')).toBe('news.co.uk')
  expect(siteKey('https://home.news.co.uk/')).toBe('news.co.uk')
  expect(siteKey('https://alpha.github.io/')).not.toBe(siteKey('https://beta.github.io/'))
  expect(siteKey('http://127.0.0.1:8080/')).toBe('127.0.0.1')
  expect(siteKey('https://user@news.co.uk')).toBeUndefined()
  expect(siteKey('about:blank')).toBeUndefined()
})

it('does not infer automatic grouping from a user-selected display name', () => {
  const manual = { title: 'sample.org', windowId: 1, chromeId: 2, id: 'manual' }
  const automatic = { ...manual, title: 'renamed', site: 'sample.org' }
  expect(matchesSiteGroup(manual, 'https://sample.org/')).toBe(false)
  expect(matchesSiteGroup(automatic, 'https://edit.sample.org')).toBe(true)
  expect(matchesSiteGroup(automatic, 'https://another-sample.org/')).toBe(false)
})
