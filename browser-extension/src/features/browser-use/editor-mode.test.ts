import { expect, it, vi } from 'vitest'

vi.mock('wxt/browser', () => ({ browser: {} }))
import { editorMode, switchDestination, switchOrigin } from './editor-mode'

it('distinguishes a requested mode from the current mode', () => {
  expect(switchDestination('使用 MD 编辑器')).toBe('markdown')
  expect(switchDestination('切换至 Markdown 模式')).toBe('markdown')
  expect(switchDestination('Switch to rich text editor')).toBe('rich_text')
  expect(switchDestination('使用富文本编辑器')).toBe('rich_text')
  for (const title of ['Markdown', '如何使用 MD 编辑器', '使用 MD 编辑器教程', '发布到富文本编辑器']) {
    expect(switchDestination(title)).toBeUndefined()
  }
})

it('requires matching editor structure and exactly one reverse action', () => {
  const source = [{ kind: 'source' }]
  expect(editorMode(['rich_text'], source, false)).toBe('markdown')
  expect(editorMode(['markdown'], [], true)).toBe('rich_text')
  expect(editorMode(['markdown'], [{ kind: 'body' }], false)).toBe('rich_text')
  expect(editorMode(['markdown'], source, false)).toBeUndefined()
  expect(editorMode(['rich_text'], [], false)).toBeUndefined()
  expect(editorMode([], source, false)).toBeUndefined()
  expect(editorMode(['rich_text', 'markdown'], source, false)).toBeUndefined()
  expect(editorMode(['rich_text'], source, true)).toBeUndefined()
})

it('allows one site across HTTPS hosts without exposing its path, query or fragment', () => {
  const from = 'https://write.news.co.uk/editor'
  expect(switchOrigin(from, 'https://compose.news.co.uk/source?opaque=1#secret')).toBe('https://compose.news.co.uk/')
  expect(switchOrigin('https://a.github.io/', 'https://b.github.io/')).toBeUndefined()
  for (const target of ['https://news.co.uk.example.org/', 'http://news.co.uk/', 'https://news.co.uk:8443/',
    'https://user@news.co.uk/', 'data:text/plain,body', 'about:blank', 'javascript:void(0)']) {
    expect(switchOrigin(from, target)).toBeUndefined()
  }
})
