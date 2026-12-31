import { browser } from 'wxt/browser';
import { scriptingTarget } from '@/platform/browser/targets';
import { ExtensionError } from '@/shared/errors';
import type { NewDraft } from './new-draft'
import type { SharedDocument } from './frame-capture';
import { isWorkflowReference } from './workflow';

interface ApprovedFile {
  name: string;
  type: string;
  size: number;
  received: number;
  chunks: string[];
}

// The native host sends only explicitly approved bytes, never paths. Keep one
// batch per shared document, outside page JS, extension storage and MCP output.
const batches = new Map<SharedDocument, {
  id: string
  expires: number;
  timer: ReturnType<typeof setTimeout>;
  files: Map<string, ApprovedFile>;
}>();

export function currentFileBatch(page: SharedDocument) {
  const batch = batches.get(page)
  return batch && batch.expires > Date.now() ? batch.id : undefined
}

export function clearFiles(page: SharedDocument) {
  const batch = batches.get(page);
  if (batch) clearTimeout(batch.timer);
  batches.delete(page);
}

export function receiveFileChunk(page: SharedDocument, params: Record<string, unknown>) {
  const { file_id: id, name, mime, offset, size, data } = params;
  if (!isWorkflowReference(id) || typeof name !== 'string' || !name || name.length > 255
    || /[\x00-\x1f/\\]/.test(name) || typeof mime !== 'string' || !/^[\w.+-]+\/[\w.+-]+$/.test(mime)
    || typeof size !== 'number' || !Number.isSafeInteger(size) || size < 1
    || typeof data !== 'string' || !data.length || data.length > 196_608 || data.length % 4 !== 0
    || !/^[A-Za-z0-9+/]+={0,2}$/.test(data)) {
    throw new ExtensionError('invalid_arguments', '文件数据无效');
  }
  const bytes = atob(data).length;
  if (params.reset === true && offset === 0) {
    clearFiles(page);
    batches.set(page, {
      id: crypto.randomUUID(),
      expires: Date.now() + 600_000,
      timer: setTimeout(() => clearFiles(page), 600_000),
      files: new Map(),
    });
  }
  const batch = batches.get(page);
  if (!batch || batch.expires <= Date.now()) throw new ExtensionError('files_expired', '文件授权已过期');
  const file = batch.files.get(id) ?? { name, type: mime, size, chunks: [], received: 0 };
  if (file.name !== name || file.type !== mime || file.size !== size || file.received !== offset
    || file.received + bytes > size || (bytes !== 147_456 && file.received + bytes !== size)
    || (!batch.files.has(id) && (batch.files.size >= 12
      || [...batch.files.values()].reduce((sum, item) => sum + item.size, size) > 8 * 1024 * 1024))) {
    throw new ExtensionError('invalid_arguments', '文件分段不完整或超出限制');
  }
  file.chunks.push(data);
  file.received += bytes;
  batch.files.set(id, file);
  return { received: file.received };
}

export async function setSharedFiles(page: SharedDocument, target: SharedDocument, captureId: string,
  nodeId: string, ids: unknown, mode: unknown, draft?: NewDraft) {
  if (!Array.isArray(ids) || !ids.length || ids.length > 12 || new Set(ids).size !== ids.length
    || !ids.every(isWorkflowReference) || (mode !== 'input' && mode !== 'paste' && mode !== 'drop')) {
    throw new ExtensionError('invalid_arguments', '请选择已授权的文件及操作方式');
  }
  const batch = batches.get(page);
  const files = ids.map((id) => {
    const file = batch?.files.get(id);
    if (!batch || batch.expires <= Date.now() || !file || file.received !== file.size) {
      throw new ExtensionError('files_expired', '当前文件授权已失效或标识不可用，本次未投递。请先核对页面与已完成的操作，仅对尚需交付的文件申请新授权。');
    }
    return file;
  });
  let releaseReservation: ((lockDraft?: boolean) => void) | undefined
  if (draft) {
    if (files.length !== 1) throw new ExtensionError('draft_check_required', '新稿一次只投递一张图片。')
    // Renewing a grant changes the ID. Keep only a content digest on this
    // draft, and never pass it to the page or the MCP client.
    const file = files[0]
    const bytes = new Uint8Array(file.size)
    let offset = 0
    for (const chunk of file.chunks) {
      const decoded = atob(chunk)
      for (let i = 0; i < decoded.length; i++) bytes[offset++] = decoded.charCodeAt(i)
    }
    const digest = await crypto.subtle.digest('SHA-256', bytes)
    if (!batch || batch.id !== currentFileBatch(page)) throw new ExtensionError('files_expired', '文件授权已过期')
    releaseReservation = draft.files({ capture_id: captureId, file_ids: ids }, 'sha256:' + btoa(String.fromCharCode(...new Uint8Array(digest))))
  }
  const [injection] = await browser.scripting.executeScript({
    target: scriptingTarget(target.target),
    world: 'ISOLATED',
    args: [target, captureId, nodeId, files, mode, batch!.expires, !!draft],
    func: async (doc: SharedDocument, captureId: string, nodeId: string, files: ApprovedFile[], mode: string, expires: number, draftOnly: boolean) => {
      const registry = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1'));
      const element = registry?.nodes?.get(nodeId);
      if (location.href !== doc.url || globalThis.origin !== (doc.editorOrigin ?? new URL(doc.url).origin)
        || Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.grant.v1')) !== doc.id
        || Reflect.has(globalThis, Symbol.for('com.yaklang.browser.use.picker'))
        || registry?.captureId !== captureId || !(element instanceof HTMLElement)
        || !registry.targets.get(nodeId)?.(element)) return { error: 'stale_node' };
      const visible = (node: Element) => node.getClientRects().length > 0 && getComputedStyle(node).visibility === 'visible';
      const input: HTMLInputElement | undefined = element instanceof HTMLInputElement && element.type === 'file'
        ? element : mode === 'input' ? registry.fileForButton?.(element) : undefined
      if (registry.disabled(element) || registry.readOnly(element)
        || (input && (registry.disabled(input) || registry.readOnly(input)))
        || (!visible(element) && !(input === element && Array.from(input.labels || []).some(visible)))) {
        return { error: 'node_not_actionable' };
      }
      if (mode === 'input') {
        if (!input || input.webkitdirectory || (!input.multiple && files.length > 1)) return { error: 'file_target_mismatch' };
        const accept = input.accept.toLowerCase().split(',').map((s) => s.trim()).filter(Boolean);
        if (accept.length && files.some((file) => !accept.some((rule) =>
          rule.startsWith('.') ? file.name.toLowerCase().endsWith(rule) : rule === file.type
            || rule === '*/*' || (rule.endsWith('/*') && file.type.startsWith(rule.slice(0, -1)))))) {
          return { error: 'file_type_mismatch' };
        }
      } else if (mode === 'paste' && !registry.summaries.get(nodeId)?.editable && !(element instanceof HTMLTextAreaElement && !element.readOnly)) {
        return { error: 'file_target_mismatch' };
      }
      // Recheck inside the target document before delivering any files.
      // A fresh toolbar snapshot alone does not establish editor stability.
      const pendingKey = Symbol.for('com.yaklang.browser.use.pending-editor')
      const pending = Reflect.get(globalThis, pendingKey)
      // Renewing file access never authorizes changes to the destination.
      if (pending?.grant === doc.id) {
        if (!registry.editorUnchanged(pending)) return { error: 'editor_changed' }
        if (registry.hasEditorSelection(pending.ref.deref())) return { error: 'editor_selection' }
      }
      if (draftOnly && mode === 'paste' && registry.hasEditorSelection(element)) return { error: 'editor_selection' }
      const transfer = new DataTransfer();
      for (const file of files) {
        const parts = file.chunks.map((chunk) => Uint8Array.from(atob(chunk), (char) => char.charCodeAt(0)));
        transfer.items.add(new File(parts, file.name, { type: file.type }));
      }
      const dispatchedAt = Date.now();
      // The batch can expire while the script is queued or decoding bytes.
      if (dispatchedAt >= expires) return { error: 'files_expired' }
      if (pending?.grant === doc.id) {
        clearTimeout(pending.timer)
        Reflect.deleteProperty(globalThis, pendingKey)
      }
      if (mode === 'input' && input) {
        if (input !== element) Reflect.deleteProperty(globalThis, Symbol.for('com.yaklang.browser.use.file-trigger'))
        input.files = transfer.files;
        if (input.files.length !== files.length || files.some(({ name, size }, index) =>
          input.files?.[index]?.name !== name || input.files[index].size !== size)) return { error: 'action_unconfirmed' };
        input.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
        input.dispatchEvent(new Event('change', { bubbles: true }));
        // A handler can consume the file synchronously and clear or replace its control.
        const state = !input.isConnected ? 'detached' : !input.files?.length ? 'cleared'
          : input.files.length === files.length && files.every((_, i) => input.files?.[i] === transfer.files[i]) ? 'retained' : 'changed'
        return { dispatchedAt, selected: state === 'retained', input_state: state }
      }
      const options = { bubbles: true, cancelable: true, composed: true };
      const event = mode === 'paste' ? new ClipboardEvent('paste', { ...options, clipboardData: transfer })
        : new DragEvent('drop', { ...options, dataTransfer: transfer });
      // CKEditor uses a temporary selection proxy for a newly pasted image.
      // Only follow this paste from a known end of the final paragraph.
      const selection = document.getSelection()
      const paragraph = element.lastChild
      // Only a continuous, editable chain of inline marks can share a
      // text endpoint. Never cross a link, widget or sibling boundary.
      const markedText = (node: ChildNode | null) => {
        while (node instanceof HTMLElement && node.isContentEditable && node.childNodes.length === 1
          && node.matches('strong,b,em,i,code,s,u,mark,sub,sup')) node = node.firstChild
        if (node instanceof Text && node.length) return node
      }
      // Let a block editor consume its own generated placeholder in the
      // same paste. No deletion, synthetic key, DOM rewrite or second event.
      if (draftOnly && mode === 'paste' && pending?.grant === doc.id && pending.ref.deref() === element
        && paragraph instanceof HTMLParagraphElement && paragraph === pending.placeholder?.deref()
        && !paragraph.hasAttributes() && paragraph.isContentEditable && paragraph.childNodes.length === 1
        && paragraph.firstChild instanceof HTMLBRElement && document.activeElement === element
        && selection?.isCollapsed && selection.rangeCount === 1 && selection.anchorNode === paragraph && selection.anchorOffset === 0) {
        const slot = document.createRange()
        slot.selectNode(paragraph)
        const emptySlot = () => selection.rangeCount === 1 && document.activeElement === element
          && paragraph.isContentEditable && !paragraph.hasAttributes() && paragraph.childNodes.length === 1
          && paragraph.firstChild instanceof HTMLBRElement
        const previous = paragraph.previousSibling
        const trailingText = () => {
          if (!(previous instanceof HTMLParagraphElement) || paragraph.previousSibling !== previous
            || !previous.isContentEditable || registry.hasEditorMedia(previous)) return
          return markedText(previous.lastChild)
        }
        const end = trailingText()
        const offset = end?.length
        const restored = () => emptySlot() && selection.isCollapsed && selection.anchorNode === paragraph && selection.anchorOffset === 0
        const ownsSlot = () => emptySlot() && selection.getRangeAt(0) === slot
          && ((slot.startContainer === element && slot.endContainer === element
            && slot.endOffset === slot.startOffset + 1 && element.childNodes[slot.startOffset] === paragraph)
            || (end && trailingText() === end && end.length === offset
              && slot.startContainer === end && slot.startOffset === offset && slot.endContainer === paragraph && slot.endOffset === 0))
        const guard = new AbortController()
        for (const name of ['pointerdown', 'keydown', 'beforeinput', 'visibilitychange', 'focusout']) {
          document.addEventListener(name, () => guard.abort(), { capture: true, signal: guard.signal })
        }
        try {
          selection.removeAllRanges()
          selection.addRange(slot)
          // Give editors that mirror the native selection a turn before paste.
          // Revalidate the grant, editor and exact range after yielding.
          await new Promise<void>(resolve => setTimeout(resolve, 45))
          // A text-only selection model can collapse a node selection.
          // Represent the same separator by two adjacent text positions.
          // Never extend it across a character, a mark or a media node.
          if (!guard.signal.aborted && restored() && paragraph === element.lastChild && registry.editorUnchanged(pending)
            && end && trailingText() === end && end.length === offset) {
            slot.setStart(end, end.length)
            slot.setEnd(paragraph, 0)
            selection.removeAllRanges()
            selection.addRange(slot)
            await new Promise<void>(resolve => setTimeout(resolve, 45))
          }
          if (guard.signal.aborted || paragraph !== element.lastChild || (!restored() && !ownsSlot()) || !registry.editorUnchanged(pending)
            || location.href !== doc.url || Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.grant.v1')) !== doc.id
            || Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1')) !== registry
            || Reflect.has(globalThis, Symbol.for('com.yaklang.browser.use.picker'))
            || !registry.targets.get(nodeId)?.(element) || registry.disabled(element) || registry.readOnly(element) || !visible(element)) {
            return { error: 'editor_changed' }
          }
          const sentAt = Date.now()
          if (sentAt >= expires) return { error: 'files_expired' }
          return { dispatchedAt: sentAt, handled: !element.dispatchEvent(event) }
        } finally {
          guard.abort()
          // An append-only editor may leave the same empty range before the image.
          if (ownsSlot()) selection.collapse(paragraph, 0)
        }
      }
      if (!draftOnly || mode !== 'paste' || element !== document.body || document.activeElement !== element
        || !(paragraph instanceof HTMLParagraphElement) || paragraph.childNodes.length !== 1
        || !selection?.isCollapsed || selection.rangeCount !== 1) {
        return { dispatchedAt, handled: !element.dispatchEvent(event) }
      }
      const first = paragraph.firstChild
      const empty = first instanceof HTMLBRElement && selection.anchorNode === paragraph
      // The same end boundary can be represented on the paragraph,
      // the mark or its text. Still require the new widget to be outside
      // the entire unchanged run before releasing a temporary selection.
      const atEnd = (node: Node, offset: number) => selection.anchorNode === node && selection.anchorOffset === offset
      const run = markedText(first)
      const inline = run !== undefined
        && (atEnd(paragraph, 1) || (first instanceof HTMLElement && atEnd(first, 1)) || atEnd(run, run.length))
      if (!empty && !inline) return { dispatchedAt, handled: !element.dispatchEvent(event) }
      const prefix = inline ? first?.cloneNode(true) : undefined
      const guard = new AbortController()
      const interrupt = () => guard.abort()
      for (const name of ['keydown', 'pointerdown', 'beforeinput', 'focusout', 'visibilitychange']) {
        document.addEventListener(name, interrupt, { capture: true, signal: guard.signal })
      }
      try {
        const handled = !element.dispatchEvent(event)
        if (handled && !guard.signal.aborted) {
          await new Promise<void>(resolve => setTimeout(resolve, 120))
          // Upload editors can replace the temporary widget and select
          // the final one again. Keep the same input guard until that update.
          const preview = paragraph.querySelector(':scope > [data-cke-widget-wrapper="1"] > img')
          if (preview instanceof HTMLImageElement && !guard.signal.aborted && !selection.isCollapsed) {
            await new Promise<void>(resolve => {
              const initial = preview.src
              const changes = new MutationObserver(() => {
                if (!paragraph.contains(preview) || preview.src !== initial) finish()
              })
              const timer = setTimeout(finish, 2000)
              function finish() {
                clearTimeout(timer)
                changes.disconnect()
                guard.signal.removeEventListener('abort', finish)
                resolve()
              }
              guard.signal.addEventListener('abort', finish, { once: true })
              changes.observe(paragraph, { childList: true, subtree: true, attributes: true, attributeFilter: ['src'] })
            })
          }
          // The editor can rebuild the text node when inserting a widget.
          // Keep the original paragraph and compare the entire prefix.
          const leading = paragraph.firstChild
          const widget = prefix ? paragraph.lastElementChild : paragraph.firstElementChild
          const proxy = paragraph.nextSibling
          if (!guard.signal.aborted && document.activeElement === element && element === document.body
            && Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.grant.v1')) === doc.id
            && registry === Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1'))
            && paragraph.parentNode === element && element.lastChild === proxy
            && proxy instanceof HTMLDivElement && proxy.matches('[data-cke-hidden-sel="1"][data-cke-temp="1"]')
            && selection.rangeCount === 1 && selection.anchorNode === proxy && selection.focusNode === proxy
            && selection.anchorOffset === 0 && selection.focusOffset === 1 && proxy.childNodes.length === 1
            && (prefix ? leading?.isEqualNode(prefix)
              && leading.nextSibling === widget && widget === paragraph.lastChild : widget === leading)
            && widget?.matches('[data-cke-widget-wrapper="1"][contenteditable="false"]')
            && widget.firstElementChild instanceof HTMLImageElement && proxy.textContent
            && proxy.textContent === widget.getAttribute('aria-label')) {
            selection.collapse(paragraph, inline ? 2 : 1)
            // The editor listens on its editing host. A native document
            // selectionchange alone leaves its internal widget selected.
            element.dispatchEvent(new Event('selectionchange'))
          }
        }
        return { dispatchedAt, handled }
      } finally {
        guard.abort()
      }
    },
  }).catch(() => { throw new ExtensionError('action_unconfirmed', '文件操作结果未知，请先核对网页'); });
  const result = injection?.result;
  if (result?.error === 'files_expired') {
    releaseReservation?.()
    throw new ExtensionError('files_expired', '授权在投递前到期，未发送文件。请核对当前目标，仅为未交付的文件申请新授权。')
  }
  if (result?.error === 'file_target_mismatch') {
    // The isolated script checks the target before assigning files or firing events.
    releaseReservation?.()
    throw new ExtensionError('file_target_mismatch', '控件或文件类型不匹配，未投递。请重新观察目标，核对文件要求。富文本正文粘贴用 mode=paste，文件输入框用 mode=input。')
  }
  if (result?.error === 'editor_selection' || result?.error === 'editor_changed') {
    // Nothing was dispatched, but the editor is no longer a confirmed target.
    // Do not count a phantom upload or invite a retry after a focus change.
    releaseReservation?.(true)
    const reason = result.error === 'editor_selection' ? '正文仍有选区，插图可能覆盖所选内容。' : '正文、选区或投递目标有变化。'
    throw new ExtensionError(result.error, reason + '未交付文件。' + (draft?.readOnlyHint ?? '请核对正文与光标位置，不要自动重发。'))
  }
  if (!result || result.error) throw new ExtensionError(result?.error ?? 'action_unconfirmed', '请核对目标控件和文件要求');
  // A form change or a handled paste/drop is not evidence of a server upload.
  return { status: 'dispatched', mode, file_count: files.length, ...result, requires_verification: true, automatic_replay_allowed: false };
}
