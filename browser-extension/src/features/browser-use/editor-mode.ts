import { siteKey } from './tab-groups'

export type EditorMode = 'markdown' | 'rich_text'

// Only an explicit action describes the *other* mode. Plain tab names,
// help text and document contents say nothing about the current mode.
export function switchDestination(label: string): EditorMode | undefined {
  const action = label.trim().match(/^(?:使用|切换(?:到|至|为)?|use\s+|switch\s+to\s+)\s*(markdown|md|富文本|rich\s*text|wysiwyg)\s*(?:编辑器|模式|editor|mode)?$/i)
  if (action) return /^(md|markdown)$/i.test(action[1]) ? 'markdown' : 'rich_text'
}

export function editorMode(destinations: EditorMode[], editors: { kind: string }[], editableFrame: boolean) {
  if (destinations.length !== 1) return
  const source = editors.some(e => e.kind === 'source')
  const rich = editableFrame || editors.some(e => e.kind === 'body')
  if (source === rich) return
  if (source && destinations[0] === 'rich_text') return 'markdown'
  if (rich && destinations[0] === 'markdown') return 'rich_text'
}

// A mode handoff may cross HTTPS subdomains, never private-suffix tenants.
// The client receives only the origin until it explicitly opens the target.
export function switchOrigin(source: string, target: string) {
  if (!siteKey(source) || siteKey(source) !== siteKey(target)) return
  const from = new URL(source)
  const to = new URL(target)
  if (from.origin !== to.origin && (from.protocol !== 'https:' || to.protocol !== 'https:' || from.port !== to.port)) return
  return to.origin + '/'
}
