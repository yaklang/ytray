// Only a native draft-edit click may produce this hint. Never enroll the
// popup automatically, pass through tokens, or invent an unknown route.
export function draftEditorLink(source: string, target: string | undefined, editors: readonly string[]): string | undefined {
  if (!target || !URL.canParse(source) || !URL.canParse(target)) return
  const list = new URL(source)
  const editor = new URL(target)
  if (list.protocol !== 'https:' || editor.origin !== list.origin || editor.username || editor.password ||
    editor.hash || editor.href === list.href || !/^\?(?:[a-z][a-z0-9_]{0,28}_)?id=[1-9][0-9]{0,23}$/i.test(editor.search)) return
  if (editors.includes(editor.origin + editor.pathname)) return editor.href
}
