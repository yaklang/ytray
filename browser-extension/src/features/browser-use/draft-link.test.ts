import { expect, it } from 'vitest'
import { draftEditorLink } from './draft-link'

it('only returns native destinations on a previously observed same-origin editor route', () => {
  for (const [source, base, query] of [
    ['https://mp.toutiao.com/profile_v4/manage/draft', 'https://mp.toutiao.com/profile_v4/graphic/publish', '?pgc_id=12345'],
    ['https://write.example.org/library', 'https://write.example.org/create', '?article_id=12345'],
    ['https://novel.test/library', 'https://novel.test/compose', '?id=12345']
  ]) {
    const editor = base + query
    expect(draftEditorLink(source, editor, [base])).toBe(editor)
    expect(draftEditorLink(source, editor, [])).toBeUndefined()
    expect(draftEditorLink(source, editor, [base + '/other'])).toBeUndefined()
    expect(draftEditorLink('https://other.test/library', editor, [base])).toBeUndefined()
    for (const url of [undefined, 'about:blank', editor + '&more=1', editor + '#fragment', editor + 'x',
      base + '?token=123', base + '?id=0', base + '/other' + query,
      editor.replace('//', '//another.'), editor.replace('//', '//user@'), editor.replace('https:', 'http:')]) {
      expect(draftEditorLink(source, url, [base])).toBeUndefined()
    }
  }
})
