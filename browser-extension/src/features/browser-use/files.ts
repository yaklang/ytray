import { browser } from 'wxt/browser';
import { scriptingTarget } from '@/platform/browser/targets';
import { ExtensionError } from '@/shared/errors';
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
  expires: number;
  timer: ReturnType<typeof setTimeout>;
  files: Map<string, ApprovedFile>;
}>();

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
  nodeId: string, ids: unknown, mode: unknown) {
  if (!Array.isArray(ids) || !ids.length || ids.length > 12 || new Set(ids).size !== ids.length
    || !ids.every(isWorkflowReference) || (mode !== 'input' && mode !== 'paste' && mode !== 'drop')) {
    throw new ExtensionError('invalid_arguments', '请选择已授权的文件及操作方式');
  }
  const batch = batches.get(page);
  const files = ids.map((id) => {
    const file = batch?.files.get(id);
    if (!batch || batch.expires <= Date.now() || !file || file.received !== file.size) {
      throw new ExtensionError('files_expired', '请为当前页面重新申请文件授权');
    }
    return file;
  });
  const [injection] = await browser.scripting.executeScript({
    target: scriptingTarget(target.target),
    world: 'ISOLATED',
    args: [target, captureId, nodeId, files, mode],
    func: (doc: SharedDocument, captureId: string, nodeId: string, files: ApprovedFile[], mode: string) => {
      const registry = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1'));
      const element = registry?.nodes?.get(nodeId);
      if (location.href !== doc.url || globalThis.origin !== new URL(doc.url).origin
        || Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.grant.v1')) !== doc.id
        || Reflect.has(globalThis, Symbol.for('com.yaklang.browser.use.picker'))
        || registry?.captureId !== captureId || !(element instanceof HTMLElement)
        || !registry.targets.get(nodeId)?.(element)) return { error: 'stale_node' };
      const visible = (node: Element) => node.getClientRects().length > 0 && getComputedStyle(node).visibility === 'visible';
      const input = element instanceof HTMLInputElement && element.type === 'file' ? element : undefined;
      if (registry.disabled(element) || registry.readOnly(element)
        || (!visible(element) && !(input && Array.from(input.labels || []).some(visible)))) {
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
      } else if (mode === 'paste' && !element.isContentEditable && !(element instanceof HTMLTextAreaElement && !element.readOnly)) {
        return { error: 'file_target_mismatch' };
      }
      const transfer = new DataTransfer();
      for (const file of files) {
        const parts = file.chunks.map((chunk) => Uint8Array.from(atob(chunk), (char) => char.charCodeAt(0)));
        transfer.items.add(new File(parts, file.name, { type: file.type }));
      }
      const dispatchedAt = Date.now();
      if (mode === 'input' && input) {
        input.files = transfer.files;
        if (input.files.length !== files.length || files.some(({ name, size }, index) =>
          input.files?.[index]?.name !== name || input.files[index].size !== size)) return { error: 'action_unconfirmed' };
        input.dispatchEvent(new Event('input', { bubbles: true, composed: true }));
        input.dispatchEvent(new Event('change', { bubbles: true }));
        return { dispatchedAt, selected: input.isConnected && input.files?.length === files.length };
      }
      const options = { bubbles: true, cancelable: true, composed: true };
      const event = mode === 'paste' ? new ClipboardEvent('paste', { ...options, clipboardData: transfer })
        : new DragEvent('drop', { ...options, dataTransfer: transfer });
      return { dispatchedAt, handled: !element.dispatchEvent(event) };
    },
  }).catch(() => { throw new ExtensionError('action_unconfirmed', '文件操作结果未知，请先核对网页'); });
  const result = injection?.result;
  if (!result || result.error) throw new ExtensionError(result?.error ?? 'action_unconfirmed', '请核对目标控件和文件要求');
  // A form change or a handled paste/drop is not evidence of a server upload.
  return { status: 'dispatched', mode, file_count: files.length, ...result, requires_verification: true };
}
