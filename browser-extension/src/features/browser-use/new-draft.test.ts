import { describe, expect, it } from 'vitest'
import { NewDraft } from './new-draft'

const title = { kind: 'title', node_id: 't', text: '', empty: true, images: 0 }
const body = { ...title, kind: 'body', node_id: 'b' }
const start = { capture_id: 'c', node_id: 'b', text: 'one' }
const file = { capture_id: 'c', file_ids: ['image'] }

describe('new draft checks', () => {
  it('reports source input constraints only for a verified empty source', () => {
    const draft = new NewDraft('scope')
    const source = { ...body, kind: 'source', value_matches_view: true }
    expect(draft.observe('c', 'doc', [source])).toBe('blank_body')
    expect(draft.feedback(true).draft_hint).toContain('源码')
    expect(draft.observe('d', 'doc', [{ ...source, value_matches_view: false }])).toBe('read_only')
    expect(draft.feedback(true).draft_hint).not.toContain('源码')
  })


  it('distinguishes auxiliary inputs from a stale capture and keeps the body usable', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [title, body])
    expect(draft.feedback(true, new Set(['b', 't'])).draft_hint).toBeUndefined()
    expect(draft.feedback(true, new Set(['b', 't', 'n3'])).draft_hint).toMatch(/n3.*辅助/)
    expect(() => draft.type({ ...start, node_id: 'n3' })).toThrow(/辅助.*重试/)
    expect(() => draft.type({ ...start, capture_id: 'old', node_id: 'n3' })).toThrow(/核对标题/)
    draft.type(start)('<p>one</p>')
    draft.observe('d', 'top', [{ ...body, empty: false, text: 'one', selection_active: true }])
    expect(draft.feedback(true, new Set(['n3'])).draft_hint).toBe(draft.readOnlyHint)
  })

  it('checks both fields and the exact capture, including an embedded body', () => {
    const draft = new NewDraft('s')
    const writeTitle = { ...start, node_id: 't' }
    expect(draft.observe('c', 'top', [title])).toBe('check_body')
    expect(draft.feedback(true).draft_hint).toContain('editable_body')
    expect(() => draft.type(writeTitle)).toThrow(/正文.*frame_id/)
    draft.observe('d', 'child', [body], false)
    expect(() => draft.type(writeTitle)).toThrow()
    expect(draft.feedback(false).draft_hint).toContain('frame_id=0')
    draft.observe('c', 'top', [title])
    expect(draft.feedback(true)).toEqual({})
    draft.type(writeTitle)()
    const filled = { ...title, text: 'one', empty: false }
    expect(draft.observe('e', 'top', [filled])).toBe('blank_body')
    expect(draft.feedback(true).draft_hint).toContain('frame_id')
    expect(() => draft.type({ ...start, capture_id: 'd' })).toThrow()
    draft.observe('d', 'child', [body], false)
    expect(draft.feedback(false)).toEqual({})
    expect(() => draft.type({ ...start, capture_id: 'd' })).not.toThrow()
    for (const unsafe of [{ empty: false }, { truncated: true }, { selection_active: true }, { value_matches_view: false }]) {
      const other = new NewDraft('s')
      other.observe('c', 'top', [title, { ...body, ...unsafe }])
      expect(() => other.type(writeTitle)).toThrow()
    }
  })

  it('reports an observed blank title across frames without adopting a later change', () => {
    const draft = new NewDraft('s')
    draft.observe('a', 'top', [title])
    expect(draft.observe('c', 'child', [body], false)).toBe('blank_body')
    expect(draft.feedback(false).draft_hint).toContain('主文档已有独立的空标题')
    // A body-only task is still possible. Never accept a later title change.
    draft.type(start)('<p>one</p>')
    expect(draft.observe('d', 'top', [{ ...title, text: 'External edit', empty: false }])).toBe('read_only')
    const untitled = new NewDraft('other')
    untitled.observe('a', 'top', [])
    untitled.observe('c', 'child', [body], false)
    expect(untitled.feedback(false).draft_hint).toBeUndefined()
  })

  it('does not request another frame when title and body are available together', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [title, body])
    draft.type({ ...start, node_id: 't' })()
    draft.observe('d', 'top', [{ ...title, text: 'one', empty: false }, body])
    expect(draft.feedback(true)).toEqual({})
  })

  it('stops after a confirmed body is cleared, even if a later capture looks blank', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [body])
    draft.type(start)('<p><strong>one</strong></p>')
    expect(() => draft.files(file, 'sha256:one')).toThrow(/本次未投递.*body_present/)
    expect(draft.observe('d', 'top', [body])).toBe('check_result')
    expect(draft.feedback(true).missing_formatting).toBeUndefined()
    const written = { ...body, empty: false, text: 'one' }
    expect(draft.observe('e', 'top', [written])).toBe('body_present')
    expect(draft.observe('f', 'top', [body])).toBe('read_only')
    expect(draft.feedback(true).draft_hint).toContain('只读')
    expect(draft.observe('g', 'top', [written])).toBe('read_only')
    expect(() => draft.type({ ...start, capture_id: 'g', mode: 'append' })).toThrow()
  })

  it('reports missing marks on body readback without replaying or locking the draft', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [body])
    const markup = '<h2>Title</h2><p><a href="https://example.org/">Name</a> <code>&lt;h2&gt;</code></p>'
    draft.type({ ...start, format: 'markdown' })(markup)
    const written = { ...body, text: 'Title Name <h2>', empty: false, formatting: { h1: 1 } }
    expect(draft.observe('d', 'top', [written])).toBe('body_present')
    expect(draft.feedback(true).missing_formatting).toEqual({ h2: 1, a: 1, code: 1 })
    const append = { ...start, mode: 'append', capture_id: 'd', format: 'markdown' }
    draft.type(append) // Rejected before dispatch. Its markup must not count.
    draft.observe('d', 'top', [written])
    draft.type(append)('<h2>Next</h2>')
    draft.observe('e', 'top', [{ ...written, formatting: { h2: 1, a: 1, code: 1 } }])
    expect(draft.feedback(true).missing_formatting).toEqual({ h2: 1 })
    draft.observe('f', 'top', [{ ...written, formatting: { h2: 2, a: 1, code: 1 } }])
    expect(draft.feedback(true)).toEqual({})
    draft.observe('g', 'top', [{ ...written, truncated: true }])
    expect(draft.feedback(true).draft_hint).toContain('只读')
    expect(draft.feedback(true).missing_formatting).toBeUndefined()
  })

  it('compares heading levels in order even when the counts match', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [body])
    draft.type({ ...start, format: 'markdown' })('<h2>Private</h2><h3>Sub</h3>')
    const written = { ...body, text: 'Private Sub', empty: false, formatting: { h2: 1, h3: 1 } }
    draft.observe('d', 'top', [{ ...written, heading_levels: '32' }])
    expect(draft.feedback(true).heading_changes).toEqual({ h2_to_h3: 1, h3_to_h2: 1 })
    expect(JSON.stringify(draft.feedback(true))).not.toContain('Private')
    draft.observe('e', 'top', [{ ...written, heading_levels: '23' }])
    expect(draft.feedback(true)).toEqual({})
    draft.observe('f', 'top', [{ ...written, formatting: { h2: 1 }, heading_levels: '2' }])
    expect(draft.feedback(true).heading_changes).toBeUndefined()
    expect(draft.feedback(true).missing_formatting).toEqual({ h3: 1 })
  })

  it('reports a duplicate top heading before dispatch, leaving the empty body available', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [title, body])
    draft.type({ ...start, node_id: 't' })()
    draft.observe('c', 'top', [{ ...title, text: 'one', empty: false }, body])
    const repeated = { ...start, format: 'markdown', text: '# one\r\n\r\nParagraph\n' }
    expect(() => draft.type(repeated)).toThrow(/标题/)
    expect(() => draft.type({ ...repeated, text: '# one more\n\nParagraph' })).not.toThrow()
    const withoutTitle = new NewDraft('s')
    withoutTitle.observe('c', 'top', [body])
    expect(() => withoutTitle.type(repeated)).not.toThrow()
  })

  it('rejects a standalone spacer before changing a rich draft or reserving the next image', () => {
    for (const kind of ['body', 'source']) {
      const draft = new NewDraft('s')
      draft.observe('c', 'top', [{ ...body, kind }])
      draft.type({ ...start })()
      draft.observe('c', 'top', [{ ...body, kind, text: 'one\n\n', empty: false }])
      const append = (text: string) => () => draft.type({ ...start, mode: 'append', text })
      if (kind === 'source') {
        expect(append('\n')).not.toThrow()
        continue
      }
      for (const spacer of ['\n', ' \r\n\t', '\u200b', '\ufeff\n']) expect(append(spacer)).toThrow(/未追加/)
      expect(() => draft.files(file, 'sha256:one')).not.toThrow()
      draft.observe('c', 'top', [{ ...body, kind, text: 'one\n\n', empty: false, images: 1 }])
      expect(append('\n\ntwo\n\n')).not.toThrow()
    }
  })

  it('explains that clearing a selection cannot reset a read-only draft', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [body])
    draft.type({ ...start })()
    const written = { ...body, text: 'one', empty: false }
    expect(draft.observe('d', 'top', [{ ...written, selection_active: true }])).toBe('read_only')
    expect(draft.observe('e', 'top', [written])).toBe('read_only')
    expect(() => draft.type({ ...start, mode: 'append', capture_id: 'e' })).toThrow(/只读/)
    expect(() => draft.files({ ...file, capture_id: 'e' }, 'sha256:one')).toThrow(/只读/)
  })

  it('does not start on a child alone or an ambiguous main view', () => {
    const draft = new NewDraft('s')
    expect(draft.observe('c', 'child', [body], false)).toBe('check_title')
    expect(() => draft.type({ ...start })).toThrow()
    expect(draft.observe('c', 'top', [title, { ...title, node_id: 'x' }])).toBe('read_only')
    expect(() => draft.type({ ...start, node_id: 'x' })).toThrow()
  })

  it('never adopts old text or authorizes append after a failed action', () => {
    const draft = new NewDraft('s')
    const append = { ...start, mode: 'append' }
    draft.observe('c', 'top', [body])
    expect(() => draft.type(append)).toThrow()
    expect(() => draft.files(file, 'sha256:one')).toThrow()
    draft.type({ ...start })
    draft.observe('c', 'top', [{ ...body, empty: false }])
    expect(() => draft.type(append)).toThrow()
    expect(() => draft.files(file, 'sha256:one')).toThrow()
  })

  it('reports a changed target as read-only instead of waiting for a file that was never sent', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [body])
    draft.type({ ...start })()
    const written = { ...body, empty: false, text: 'one' }
    draft.observe('c', 'top', [written])
    const rejected = draft.files(file, 'sha256:one')
    rejected(true)
    expect(draft.observe('d', 'top', [written])).toBe('read_only')
    expect(() => draft.files({ ...file, capture_id: 'd' }, 'sha256:one')).toThrow(/只读/)
  })

  it('requires another capture after a definite target mismatch, without counting a missing image', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [body])
    draft.type({ ...start })()
    const written = { ...body, empty: false, text: 'one' }
    draft.observe('c', 'top', [written])
    const rejected = draft.files(file, 'sha256:one')
    rejected()
    expect(() => draft.files(file, 'sha256:one')).toThrow()
    expect(draft.observe('d', 'top', [written])).toBe('body_present')
    const corrected = { ...file, capture_id: 'd' }
    draft.files(corrected, 'sha256:one')
    expect(draft.observe('e', 'top', [written])).toBe('check_result')
    expect(() => draft.files({ ...file, capture_id: 'e' }, 'sha256:one')).toThrow()
    expect(draft.observe('f', 'top', [{ ...written, images: 1 }])).toBe('body_present')
  })

  it('requires fresh readback between pieces and rejects unsafe or repeated delivery', () => {
    const draft = new NewDraft('s')
    draft.observe('c', 'top', [body])
    const initial = { ...start, empty_only: false }
    draft.type(initial)()
    expect(initial.empty_only).toBe(true)
    expect(() => draft.files(file, 'sha256:one')).toThrow()
    const written = { ...body, empty: false, text: 'one' }
    draft.observe('c', 'top', [written])
    expect(() => draft.files({ ...file, file_ids: ['a', 'b'] }, 'sha256:one')).toThrow()
    expect(() => draft.files({ ...file, capture_id: 'previous' }, 'sha256:one')).toThrow(/尚未投递/)
    draft.files(file, 'sha256:one')
    expect(() => draft.files({ ...file, file_ids: ['other'] }, 'sha256:one')).toThrow()
    draft.observe('c', 'top', [{ ...written, images: 1 }])
    expect(() => draft.files(file, 'sha256:two')).toThrow(/未重发/)
    expect(() => draft.files({ ...file, file_ids: ['renewed'] }, 'sha256:one')).toThrow(/未重发/)
    expect(() => draft.type({ ...start, mode: 'append' })).not.toThrow()
    draft.observe('c', 'top', [{ ...written, images: 1, changed_since_input: true }])
    expect(() => draft.type({ ...start, mode: 'append' })).toThrow()
    expect(() => draft.files({ ...file, file_ids: ['other'] }, 'sha256:one')).toThrow()
  })
})
