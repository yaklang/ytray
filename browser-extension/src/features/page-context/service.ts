import { browser } from 'wxt/browser';
import type {
  ActiveTabInfo, BrowserStorageInventory, BrowserTarget, PageAuthenticationSignals, PageContext, PageContextChange,
  PageContextDiff, PageContextOptions, PageEvalResult, PageNodeAction, PageNodeActionResult,
  PageDialog, PageFormSummary, PageNodeDetails, PageNodeSummary, PageStorageSummary,
} from '@/types/models';
import { executePageOperation } from '@/features/page-context/execution-adapter';
import { getFrameInventory } from '@/features/page-context/frames';
import { getPageLifecycle } from '@/features/page-context/lifecycle';
import { CONTEXT_DIGEST_STORAGE_KEY } from '@/protocol/storage';
import { listCookies } from '@/features/cookies/service';
import { ExtensionError } from '@/shared/errors';
import { getTab, resolveDocumentTarget, scriptingTarget } from '@/platform/browser/targets';
import { resolveTabCookieStoreId } from '@/platform/browser/isolation';
import { beginPageDialogCapture, endPageDialogCapture } from './dialogs';
import { draftEditorLink } from '../browser-use/draft-link'

type SharedDocument = Pick<import('../browser-use/frame-capture').SharedDocument, 'id' | 'url' | 'editorOrigin'>;

async function collectDocumentContext(input: {
  options: PageContextOptions; captureId: string; shared?: SharedDocument;
  selectionId?: string; focus?: string; filter?: boolean; watch?: boolean; summary?: boolean;
  probeToolbar?: boolean; editor?: boolean;
}) {
  if (input.shared && (location.href !== input.shared.url
    || (window !== window.top && globalThis.origin !== (input.shared.editorOrigin ?? new URL(input.shared.url).origin))
    || Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.grant.v1')) !== input.shared.id)) return;
  const MAX_SCANNED_ELEMENTS = 10_000;
  const MAX_NODES = 400;
  const QUERY_LIMIT = 24;
  const VIEW_LIMIT = 160;
  const countOnly = input.shared && input.summary && !input.focus && !input.selectionId;
  const MAX_FORMS = 50;
  const MAX_HEADINGS = 80;
  const MAX_BODY_TEXT = 20 * 1024;
  const MAX_STORAGE_ENTRIES = 100;
  const MAX_STORAGE_VALUE = 4 * 1024;
  const MAX_STORAGE_BYTES = 128 * 1024;
  const encoder = new TextEncoder();
  const decoder = new TextDecoder('utf-8', { fatal: true });
  const trim = (value: string | null | undefined, max = 240) => (value || '').replace(/\s+/g, ' ').trim().slice(0, max);
  // Reuse a small buffer for list labels. One UTF-16 code unit needs at
  // most three UTF-8 bytes. Keep the original truncation path at the limit.
  const shortTextLimit = 256;
  let scratch: Uint8Array | undefined;
  const truncateUtf8 = (value: string, maxBytes: number) => {
    if (value.length <= maxBytes) {
      if (!/[^\x00-\x7f]/.test(value)) return { value, byteLength: value.length, truncated: false };
      if (value.length <= shortTextLimit && value.length * 3 <= maxBytes) {
        scratch ??= new Uint8Array(shortTextLimit * 3);
        const { written } = encoder.encodeInto(value, scratch);
        return { value, byteLength: written, truncated: false };
      }
    }
    const bytes = encoder.encode(value);
    if (bytes.byteLength <= maxBytes) return { value, byteLength: bytes.byteLength, truncated: false };
    let end = maxBytes;
    while (end > 0) {
      try { return { value: decoder.decode(bytes.subarray(0, end)), byteLength: bytes.byteLength, truncated: true }; }
      catch { end -= 1; }
    }
    return { value: '', byteLength: bytes.byteLength, truncated: true };
  };
  const registryKey = Symbol.for('com.yaklang.browser.context.registry.v1');
  const pickerKey = Symbol.for('com.yaklang.browser.use.file-trigger')
  const trigger = input.shared && Reflect.get(globalThis, pickerKey)
  const fileForButton = (element: Element): HTMLInputElement | undefined =>
    trigger && trigger === Reflect.get(globalThis, pickerKey) && trigger.button === element && trigger.valid()
      ? trigger.field : undefined
  const nodes = new Map<string, Element>();
  const summaries = new Map<string, PageNodeSummary>();
  const fields = new Map<string, (expected?: string) => Element | null | undefined>();
  const targets = new Map<string, (candidate: Element) => boolean>();
  const nodeIds = new WeakMap<Element, string>();
  const semanticOccurrences = new Map<string, number>();
  const interactive: PageNodeSummary[] = [];
  const forms: PageFormSummary[] = [];
  const declarations: Array<{ name: string; first: string }> = [];
  const headings: Array<{ level: number; text: string }> = [];
  const meta: Record<string, string> = {};
  const limitsReached = new Set<string>();
  let scannedElementCount = 0;
  let passwordFieldCount = 0;
  let hasLoginControl = false;
  let hasLogoutControl = false;
  let hasAccountControl = false;
  let metaCount = 0;

  const selectorHint = (element: Element) => {
    if (element.id) return `#${CSS.escape(element.id)}`.slice(0, 240);
    const testId = element.getAttribute('data-testid');
    if (testId) return `[data-testid="${CSS.escape(testId)}"]`.slice(0, 240);
    const name = element.getAttribute('name');
    if (name) return `${element.tagName.toLowerCase()}[name="${CSS.escape(name)}"]`.slice(0, 240);
    const role = element.getAttribute('role');
    return `${element.tagName.toLowerCase()}${role ? `[role="${CSS.escape(role)}"]` : ''}`.slice(0, 240);
  };
  const labelledByText = (element: Element) => {
    const labelledBy = element.getAttribute('aria-labelledby');
    if (!labelledBy) return '';
    const root = element.getRootNode() as Document | ShadowRoot;
    return trim(labelledBy.split(/\s+/).map((id) => root.getElementById(id)?.textContent || '').join(' '));
  };
  const toolbarHints = new WeakMap<Element, { markup: string; name: string }>();
  const uploadClose = (element: Element) => {
    if (!input.shared || !(element instanceof HTMLElement)
      || !/^(?:i|span|div|button)$/.test(element.localName)
      || !/(^|[-_\s])close($|[-_\s])/i.test(element.className)
      || !/^[×✕✖]?$/.test(element.textContent?.trim() || '')
      || element.matches('[title],[aria-label],[aria-labelledby],[data-tooltip],[data-tip]')
      || (element instanceof HTMLButtonElement && element.type !== 'button'
        && (element.form !== null || element.hasAttribute('type') || element.hasAttribute('form')))
      || element.closest('[inert],[aria-hidden="true"],[contenteditable],a,form [type="submit"]')
      || element.parentElement?.closest('button,[role="button"]')) return false
    // An untyped button submits only when associated with a form. Require
    // a named close control inside the upload dialog, never a bare ×.
    let inHeader = false
    for (let parent = element.parentElement; parent && parent !== document.body; parent = parent.parentElement) {
      const classes = Array.from(parent.classList)
      if (parent.matches('header') || classes.some(token => /(?:^|[-_])header$/i.test(token))) inHeader = true
      const drawer = classes.some(token => /(?:^|[-_])drawer$/i.test(token))
      if (parent.matches('dialog,[role="dialog"],[aria-modal="true"]')
        || classes.some(token => /(?:^|[-_])(?:modal|dialog)$/i.test(token))
        || (drawer && inHeader && element instanceof HTMLButtonElement)) {
        return Boolean(parent.querySelector('input[type="file"]') && getComputedStyle(element).cursor === 'pointer')
      }
      if (drawer) return false
    }
    return false
  }
  const accessibleName = (element: Element) => {
    if (uploadClose(element)) return '关闭上传窗口'
    const labelledText = labelledByText(element);
    if (input.shared && labelledText) return labelledText;
    // Resolving the live labels collection can walk the document. Only
    // request it if neither higher-priority naming source supplied a label.
    const aria = element.getAttribute('aria-label');
    if (aria || labelledText) return trim(aria || labelledText);
    // Without an id only a wrapping label can name the control. Avoid
    // enumerating the live HTML labels collection for every plain button.
    const labels = 'labels' in element && (element.id || element.closest('label'))
      ? Array.from((element as HTMLInputElement).labels || []).map((label) => {
        if (!label.contains(element)) return label.textContent || '';
        // A wrapping label contributes its prose, not the field's options or current value.
        const range = document.createRange();
        range.selectNodeContents(label);
        range.setEndBefore(element);
        const before = range.toString();
        range.selectNodeContents(label);
        range.setStartAfter(element);
        return before + ' ' + range.toString();
      }).join(' ')
      : '';
    const name = trim(labels || element.getAttribute('alt')
      || element.getAttribute('title') || element.getAttribute('placeholder') || (input.shared && element instanceof HTMLSelectElement ? element.name || element.id : element.textContent));
    if (name || !input.shared || !element.matches('button,[role="button"]')) return name;
    // Prefer an explicitly named icon. A description only names an otherwise
    // anonymous button if it references a single tooltip, not form help text.
    const icon = element.querySelector(':scope > :is(img,svg,[role="img"]):only-child:not([aria-hidden="true"])');
    const iconName = icon && trim(icon.getAttribute('aria-label') || icon.getAttribute('alt') || icon.getAttribute('title'));
    if (iconName) return iconName;
    const hint = trim(element.getAttribute('data-tooltip') || element.getAttribute('data-tip')
      || element.querySelector(':scope > svg:only-child > title')?.textContent);
    if (hint && hint.length <= 80) return hint;
    const id = element.getAttribute('aria-describedby')?.trim();
    if (id && !/\s/.test(id)) {
      const tooltip = (element.getRootNode() as Document | ShadowRoot).getElementById(id);
      if (tooltip?.getAttribute('role') === 'tooltip') return trim(tooltip.textContent);
    }
    const known = toolbarHints.get(element);
    return known && element.innerHTML === known.markup ? known.name : '';
  };
  // executeScript calls run separately. Keep these predicates and their DOM references
  // in the capture's isolated world, never in the observation sent to a client.
  const disabled = (element: Element) => {
    if (element.matches(':disabled')) return true;
    const selector = '[inert],[aria-disabled="true" i],[aria-busy="true" i]';
    for (let current: Element | null = element; current;) {
      if (Element.prototype.matches.call(current, selector)) return true;
      const parent: Element | null = current.assignedSlot ?? current.parentElement;
      current = parent ?? (current.parentNode instanceof ShadowRoot ? current.parentNode.host : null);
    }
    return false;
  };
  const readOnly = (element: Element) => Boolean((element as HTMLInputElement).readOnly)
    || element.matches('[aria-readonly="true" i]');
  const hasEditorMedia = (editor: HTMLElement) => Boolean(editor.querySelector(editor.matches('.ProseMirror')
    ? 'video,figure,iframe,img:not(.ProseMirror-separator[alt=""]:not([src]):not([srcset]))'
    : 'img,video,figure,iframe'))
  // Non-editable placeholder widgets contribute textContent even when the
  // editor contains zero characters. Never infer this from wording alone.
  const placeholderOnly = (editor: HTMLElement) => {
    const text = editor.textContent?.trim();
    if (!text || text.length > 80 || hasEditorMedia(editor)) return false
    const hints = editor.querySelectorAll<HTMLElement>('[data-placeholder],[class*="placeholder" i],.ProseMirror-widget,[contenteditable="false"]')
    return Array.from(hints).some((hint) => {
      if (hint.textContent?.trim() !== text) return false
      if (!hint.isContentEditable && hint.matches('[data-placeholder],[class*="placeholder" i]')) return true
      if (!/^请输入(?:文章)?正文[.。…]*$/.test(text)) return false
      if (hint.matches('.ProseMirror-widget')) return true
      return editor.matches('.ProseMirror') && !hint.isContentEditable
        && !!editor.querySelector('br.ProseMirror-trailingBreak')
    })
  };
  // A widget may remain mounted after Chromium inserts the first paragraph.
  const isBodyHint = (node: Node) => node instanceof HTMLElement
    && node.matches('[contenteditable="false"][class*="placeholder" i], [contenteditable="false"][data-placeholder]')
    && !hasEditorMedia(node) && !node.querySelector('a,button,input,textarea')
    && (node.matches('.ProseMirror-widget') || node.hasAttribute('data-placeholder'))
  // Native multiline input in a plain PRE produces one DIV per line.
  // A lone BR holds the caret, not another newline. Keep complex markup
  // (media, hidden or unrecognized nested nodes) on the regular path.
  const sourceLines = (editor: HTMLElement) => {
    if (editor.localName !== 'pre') return
    // Some highlighters pair a single visible break with a hidden LF.
    // Read it once. Never discard other text, additional lines or media.
    if (editor.textContent === '\n' && editor.innerText === '\n'
      && editor.querySelectorAll('br').length === 1
      && !editor.querySelector(':not(div,span,br),[contenteditable="false"]')
      && Array.from(editor.querySelectorAll('span')).some(span =>
        span.textContent === '\n' && !span.childElementCount && getComputedStyle(span).display === 'none')) {
      return '\n'
    }
    // A highlighted source may encode line endings in text nodes and end
    // with a separate caret BR. Only trust explicit, visible line endings.
    if (editor.lastChild instanceof HTMLBRElement && editor.firstChild instanceof HTMLDivElement) {
      let source = ''
      for (const line of editor.childNodes) {
        if (line === editor.lastChild) break
        if (!(line instanceof HTMLDivElement) || !line.textContent?.endsWith('\n')
          || !isVisible(line) || !line.isContentEditable || getComputedStyle(line).opacity === '0'
          || line.matches('[hidden],[aria-hidden="true"]')
          || Array.from(line.querySelectorAll('*')).some(el => !(el instanceof HTMLSpanElement)
            || !el.isContentEditable || !isVisible(el) || getComputedStyle(el).opacity === '0'
            || el.matches('[hidden],[aria-hidden="true"]'))) return
        source += line.textContent
      }
      return source
    }
    const lines: string[] = []
    for (const line of editor.childNodes) {
      if (line instanceof Text && lines.length === 0) {
        lines.push(line.data)
        continue
      }
      if (!(line instanceof HTMLDivElement) || line.hasAttributes() || !line.isContentEditable
        || !isVisible(line) || getComputedStyle(line).display !== 'block') return
      if (line.childElementCount && !(line.childNodes.length === 1 && line.firstChild instanceof HTMLBRElement)) return
      lines.push(line.textContent ?? '')
    }
    return lines.join('\n')
  }
  // Chromium renders adjacent paragraphs with two newlines for one Enter.
  // Compare logical paragraph boundaries while retaining actual blank paragraphs.
  const editorText = (editor: HTMLElement) => {
    if (placeholderOnly(editor)) return '';
    const source = sourceLines(editor)
    if (source !== undefined) return source
    const blocks = Array.from(editor.childNodes);
    if (!blocks.length) return '';
    const lines: string[] = [];
    for (const block of blocks) {
      if (isBodyHint(block)) continue
      if (block instanceof HTMLParagraphElement || (editor.matches('.ProseMirror')
        && block instanceof HTMLDivElement && block.isContentEditable
        && !block.querySelector('p,div,ul,ol,table,img,video,figure,iframe'))) {
        lines.push(block.childNodes.length === 1 && block.firstChild instanceof HTMLBRElement ? '' : block.innerText);
      } else if (block instanceof HTMLElement && !block.isContentEditable && block.querySelector('img')) {
        // A media card's controls change during upload. Preserve its place in
        // the document without comparing toolbar labels as user-entered text.
        lines.push('\uFFFC');
      } else {
        return editor.innerText;
      }
    }
    return lines.join('\n');
  };
  const selectionKey = (options: HTMLOptionElement[]) => JSON.stringify(
    options.map((option) => [option.value, option.label]).sort(([a], [b]) => a < b ? -1 : a > b ? 1 : 0),
  );
  const matchesValue = (element: Element, expected: string) => {
    if (element.getAttribute('aria-invalid') === 'true') return false;
    if (element instanceof HTMLSelectElement) {
      return element.validity.valid && selectionKey(Array.from(element.selectedOptions)) === expected;
    }
    if (element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement) {
      return element.validity.valid && element.value === expected;
    }
    const normalize = (text: string) => text.replace(/\r\n?/g, '\n').replace(/\u00a0/g, ' ');
    if (!(element instanceof HTMLElement) || !element.isContentEditable) return false
    const actual = normalize(editorText(element))
    const wanted = normalize(expected)
    if (actual === wanted) return true
    // Some ProseMirror editors retain an empty caret paragraph after a write.
    // Keep every user-entered newline and compare the complete preceding text.
    const last = element.lastElementChild
    // This editor serializes its final caret as a bare <p><br></p>.
    // Ignore exactly that one generated line, never trim the article.
    if (element.matches('.ProseMirror') && last instanceof HTMLParagraphElement
      && last === element.lastChild && last.childNodes.length === 1 && !last.hasAttributes()
      && last.firstChild instanceof HTMLBRElement && !last.firstChild.hasAttributes()
      && actual === wanted + '\n') return true
    return element.matches('.ProseMirror') && last instanceof HTMLElement && last === element.lastChild
      && last.matches('p,div') && !last.textContent && !hasEditorMedia(last)
      && !!last.lastElementChild?.matches('br.ProseMirror-trailingBreak')
      && Array.from(last.childNodes).every(child => child === last.lastElementChild
        || (child instanceof HTMLElement && child.matches('span.ProseMirror-widget[contenteditable="false"]:empty')))
      && (actual === wanted + '\n' || actual === wanted + '\n\n')
  };
  const rowSelector = 'tr,li,[role="row"],[role="listitem"],[data-row-key],[data-row-id],article,[class$="-item"],[class*="-item "]'
  const rowHeading = (el: Element, row: Element | null) => {
    // A recycled row can keep both the button object and its generic label.
    // Compare a nearby heading, not the entire page or the field's own editable contents.
    const sibling = el.previousElementSibling;
    const headingText = (cell: Element | null) => cell && !cell.contains(el) && !cell.closest('[contenteditable]')
      && cell.closest(rowSelector) === row ? trim(cell.textContent) : '';
    if (row) {
      const title = headingText(row.querySelector('h1,h2,h3,h4,h5,h6,[role="heading"],.title,[class$="-title"]'))
      if (title) return title
    }
    if ((row || el.parentElement && Element.prototype.matches.call(el.parentElement, 'section,article'))
      && sibling?.matches('span,strong,h1,h2,h3,h4,h5,h6')) {
      const text = headingText(sibling);
      if (text) return text;
    }
    // Virtual lists can recycle a button and only change a bare text node.
    if (row && row !== el && !row.closest('[contenteditable]')) {
      let child = row.firstChild;
      for (let i = 0; child && i < 8; i++, child = child.nextSibling) {
        if (child.nodeType !== Node.TEXT_NODE) continue;
        const text = trim(child.nodeValue);
        if (text) return text;
      }
    }
    return '';
  };
  const targetContext = (element: Element, row: Element | null) => {
    const group = element.closest('fieldset,[role="group"],[role="radiogroup"],[role="listbox"],[role="tree"]');
    const label = row && (labelledByText(row) || trim(row.getAttribute('aria-label')));
    // Keep cell boundaries and the full comparison separate from the short
    // context shown to the caller. A virtual grid can reuse the entire row.
    const parts = [label || '', rowHeading(element, row)];
    if (row) {
      const cells = row.querySelectorAll('th,td,[role="rowheader"],[role="cell"],[role="gridcell"]');
      const list = !cells.length && row.matches('li,[role="listitem"],[role="row"],[data-row-key],[data-row-id]');
      for (const cell of list ? row.children : cells) {
        if (!(cell instanceof HTMLElement) || cell.contains(element) || cell.closest(rowSelector) !== row
          || cell.isContentEditable || cell.closest('[aria-hidden="true"]') || !isVisible(cell)
          || cell.matches('button,input,textarea,select,[role="button"],[role="textbox"]')
          || cell.querySelector('input,textarea,select,[contenteditable],[role="textbox"]')) continue;
        parts.push(cell.innerText.replace(/\s+/g, ' ').trim());
      }
    }
    if (!parts.some(Boolean) && group) {
      parts.push(labelledByText(group) || trim(group.getAttribute('aria-label')
        || group.querySelector(':scope > legend')?.textContent));
    }
    return parts;
  };
  const identity = (el: Element, name: string, row: Element | null, context: string[]) => {
    const editableText = el instanceof HTMLElement && el.isContentEditable
      && !el.hasAttribute('aria-label') && !el.hasAttribute('aria-labelledby');
    const link = el.closest('a[href]');
    const form = (el as HTMLInputElement).form;
    return JSON.stringify([el.tagName, el.getAttribute('contenteditable'), el.hasAttribute('multiple'),
      el.id, el.getAttribute('name'), el.getAttribute('role'), el.getAttribute('type'),
      el.getAttribute('data-testid'), editableText ? '' : name,
      link instanceof HTMLAnchorElement ? [link.href, link.target] : null,
      form && Element.prototype.getAttribute.call(form, 'action'), el.getAttribute('formaction'), row?.id, row?.getAttribute('data-row-key'),
      row?.getAttribute('data-row-id'), row?.getAttribute('aria-rowindex'), row?.getAttribute('aria-posinset'), context]);
  };
  const semanticBase = (element: Element, name: string) => {
    const tag = element.tagName.toLowerCase();
    if (element.id) return `${tag}#${trim(element.id, 120)}`;
    const testId = element.getAttribute('data-testid');
    if (testId) return `${tag}[testid=${trim(testId, 120)}]`;
    const fieldName = element.getAttribute('name');
    if (fieldName) return `${tag}[name=${trim(fieldName, 120)}]`;
    let href = '';
    const rawHref = element.getAttribute('href');
    if (rawHref) {
      try {
        const parsed = new URL(rawHref, location.href);
        href = `${parsed.origin}${parsed.pathname}`;
      } catch {
        href = rawHref.split('?')[0];
      }
    }
    return `${tag}|${element.getAttribute('role') || ''}|${element.getAttribute('type') || ''}|${trim(href, 180)}|${name}`;
  };
  // A background tab may move the viewport long before its virtual rows render.
  // Share sampled positions across sibling rows and check only before dispatch.
  const origins = new WeakMap<Element, [number, number]>();
  const scrollParent = (el: Element) => el.assignedSlot ?? el.parentElement
    ?? (el.parentNode instanceof ShadowRoot ? el.parentNode.host : null);
  const enclosingRow = (el: Element): Element | null => {
    let row = el.closest(rowSelector);
    while (!row) {
      const root = el.getRootNode();
      if (!(root instanceof ShadowRoot)) break;
      el = root.host;
      row = el.closest(rowSelector);
    }
    return row;
  };
  // A scroller can be inside the row, between the row and the control.
  const rowStart = (el: Element, row: Element | null) => !row || el === row ? row : scrollParent(el);
  const rowMoved = (el: Element) => {
    const seen = new Set<Element>();
    for (let parent = rowStart(el, enclosingRow(el)); parent; parent = scrollParent(parent)) {
      const origin = origins.get(parent);
      // Named form controls may shadow properties used for ancestry.
      if (!origin || seen.has(parent) || parent.scrollLeft !== origin[0] || parent.scrollTop !== origin[1]) return true;
      seen.add(parent);
    }
    return false;
  };
  // For readback only, an editor may replace a short chain of named
  // wrappers. Require the same unique path back to a surviving container.
  const editorParent = (parent: Element | null, root: Document | ShadowRoot) => {
    const path: Array<{ original: Element; selector: string; key: string }> = [];
    const key = (el: Element) => JSON.stringify([el.tagName, el.getAttribute('role'), el.getAttribute('aria-label'),
      el.getAttribute('data-testid'), el.getAttribute('data-row-key'), el.getAttribute('data-row-id')]);
    let anchor = parent;
    while (anchor && path.length < 4 && anchor.id && anchor.id.length <= 128
      && !anchor.matches('form,body,html,[contenteditable],' + rowSelector)) {
      const selector = '#' + CSS.escape(anchor.id);
      if (root.querySelectorAll(selector).length !== 1) break;
      path.push({ original: anchor, selector, key: key(anchor) });
      anchor = anchor.parentElement;
    }
    return (candidate: Element | null) => {
      for (const { original, selector, key: expected } of path) {
        if ((original.isConnected && candidate !== original) || !candidate || !candidate.matches(selector) || key(candidate) !== expected
          || root.querySelectorAll(selector).length !== 1) return false;
        candidate = candidate.parentElement;
      }
      return candidate === anchor && (anchor ? anchor.isConnected : root instanceof ShadowRoot && root.host.isConnected);
    };
  };
  let enabledMatches = 0;
  let disabledMatches = 0;
  let omittedMatches = 0;
  const omittedLabels = new Set<string>();
  const isVisible = (element: Element) => {
    const style = getComputedStyle(element);
    return element.getClientRects().length > 0 && style.display !== 'none' && style.visibility !== 'hidden';
  };
  // Only accept a generated title when the editor itself still requires
  // a title before saving. Re-evaluate the body and status at dispatch.
  const defaultTitle = (field: Element) => {
    if (!(field instanceof HTMLInputElement) || field.type !== 'text' || !isVisible(field)
      || !/标题|title/i.test(field.placeholder)
      || !/^(?:【无标题】|\[Untitled\])$/i.test(field.value)
      || location.search || location.hash || field.closest('[contenteditable]')) return false
    const bodies = Array.from(document.querySelectorAll<HTMLElement>('[contenteditable="true"],[contenteditable=""],[contenteditable="plaintext-only"]'))
      .filter(el => isVisible(el) && !el.parentElement?.isContentEditable)
    if (bodies.length !== 1 || bodies[0].textContent?.trim() || hasEditorMedia(bodies[0])) return false
    return Array.from(document.querySelectorAll('button,[role="status"],[role="button"]')).some(el =>
      !el.closest('[contenteditable]') && isVisible(el)
      && /^(?:(?:请先)?(?:填写|输入)(?:文章)?标题才(?:可|能)(?:自动)?保存|enter (?:a )?title to (?:auto)?save)$/i.test(el.textContent?.trim() || ''))
  }
  const viaVisibleLabel = (element: Element) => element instanceof HTMLInputElement && element.type === 'file'
    && Array.from(element.labels || []).some((label) =>
      label.getClientRects().length > 0 && getComputedStyle(label).visibility === 'visible');
  const register = (element: Element, shadowDepth: number) => {
    const existing = nodeIds.get(element);
    if (existing) return summaries.get(existing);
    if (nodes.size >= MAX_NODES) {
      limitsReached.add('interactive_nodes');
      return undefined;
    }
    const name = accessibleName(element);
    // Keep room for late matches without enlarging the document's action registry.
    if (input.focus && (input.filter || nodes.size >= MAX_NODES - QUERY_LIMIT)) {
      const label = name || trim(element.getAttribute('name')) || selectorHint(element);
      if (!label.toLowerCase().includes(input.focus)) {
        if (!input.filter) limitsReached.add('interactive_nodes');
        return undefined;
      }
    }
    const visible = isVisible(element);
    const viaLabel = input.shared && !visible && viaVisibleLabel(element);
    if (input.filter && !visible && !viaLabel) return undefined;
    // Query results put enabled matches first. Count the rest through the
    // scan limit, without building identities or recovery closures for them.
    const full = input.filter && enabledMatches >= QUERY_LIMIT;
    const unavailable = !full && (input.shared ? disabled(element)
      : Boolean((element as HTMLInputElement).disabled || element.getAttribute('aria-disabled') === 'true'));
    if (input.filter) {
      if (full || (unavailable && disabledMatches >= QUERY_LIMIT)) {
        omittedMatches++;
        omittedLabels.add(name || trim(element.getAttribute('name')) || selectorHint(element));
        limitsReached.add('interactive_nodes');
        return undefined;
      }
      if (unavailable) disabledMatches++;
      else enabledMatches++;
    } else if (input.focus && nodes.size >= MAX_NODES - 1 && (unavailable || (!visible && !viaLabel))) {
      // Keep one slot for a late enabled match during wait_for.
      limitsReached.add('interactive_nodes');
      return undefined;
    }
    // Cross-capture diff keys belong to page context. Browser Use binds
    // actions to the current capture and independently rechecks identity.
    let semanticKey = '';
    if (!input.shared) {
      const base = semanticBase(element, name);
      const occurrence = semanticOccurrences.get(base) || 0;
      semanticOccurrences.set(base, occurrence + 1);
      semanticKey = `${base}|${occurrence}`.slice(0, 500);
    }
    const nodeId = `n${(nodes.size + 1).toString(36)}`;
    const rawHref = !input.shared && element.getAttribute('href');
    let href: string | undefined;
    if (rawHref) {
      try { href = new URL(rawHref, location.href).href.slice(0, 2_048); } catch { href = rawHref.slice(0, 2_048); }
    }
    const control = element as HTMLInputElement;
    const file = element instanceof HTMLInputElement && element.type === 'file' ? element : fileForButton(element)
    const summary: PageNodeSummary = {
      nodeId,
      semanticKey,
      tag: element.tagName.toLowerCase(),
      role: trim(element.getAttribute('role'), 120),
      type: trim(element.getAttribute('type'), 120),
      name: trim(element.getAttribute('name'), 240),
      text: input.shared && name ? '' : trim(element.textContent),
      accessibleName: name,
      selectorHint: selectorHint(element),
      visible,
      disabled: unavailable,
      ...(input.shared && readOnly(element) ? { readOnly: true } : {}),
      required: Boolean(control.required || element.getAttribute('aria-required') === 'true'),
      ...(input.shared && file ? {
        fileInput: { accept: file.accept.slice(0, 240), multiple: file.multiple, directory: file.webkitdirectory,
          selected_count: file.files?.length ?? 0, via_label: Boolean(viaLabel), ...(file !== element ? { via_button: true } : {}) },
      } : {}),
      // Inline links and other controls inherit editability, but only the
      // editing host owns the document and can receive a whole-body write.
      ...(input.shared && element instanceof HTMLElement && element.isContentEditable
        && (!element.parentElement?.isContentEditable || element === document.body)
        && !element.matches('[data-cke-widget-wrapper="1"] [data-cke-widget-editable]') ? { editable: true } : {}),
      ...(input.shared && element instanceof HTMLSelectElement && visible ? {
        ...(element.multiple ? { multiple: true } : {}),
        options: Array.from(element.options).filter((option) => !option.closest('[hidden]')).slice(0, 16).map((option) => ({
          label: trim(option.label, 100),
          ...(option.matches(':disabled') ? { disabled: true } : {}),
          ...(option.selected ? { selected: true } : {}),
        })),
        optionsTruncated: element.options.length > 16,
      } : {}),
      ...(input.shared && element instanceof HTMLInputElement && element.type === 'range' ? {
        range: { min: element.min || '0', max: element.max || '100', step: element.step || '1', value: element.value },
      } : {}),
      ...(element instanceof HTMLInputElement && ['checkbox', 'radio'].includes(element.type) ? { checked: element.checked } : {}),
      ...(href ? { href } : {}),
      ...(element.getAttribute('placeholder') ? { placeholder: trim(element.getAttribute('placeholder')) } : {}),
      ...(element.getAttribute('autocomplete') ? { autocomplete: trim(element.getAttribute('autocomplete')) } : {}),
      shadowDepth,
    };
    // Only plain fields with an unchanged initial value can be rebound before
    // writing. Named editors and selects can recover solely for readback.
    const replaceable = element instanceof HTMLTextAreaElement || (element instanceof HTMLInputElement
      && ['text', 'search', 'email', 'url', 'tel', 'number', 'range'].includes(element.type));
    if (input.shared && !input.selectionId && element.id && element.id.length <= 128
      && (replaceable || element instanceof HTMLSelectElement
        || (summary.editable && name && element.matches('[aria-label],[aria-labelledby]')))) {
      const { id, parentElement } = element;
      // IDs are local to the original root. A remounted host or another
      // shadow tree with identical IDs cannot supply the readback.
      const root = element.getRootNode() as Document | ShadowRoot;
      const initial = replaceable ? element.value : undefined;
      const selector = '#' + CSS.escape(id);
      if (root.querySelectorAll(selector).length === 1) {
        const sameParent = summary.editable ? editorParent(parentElement, root) : (next: Element | null) => next === parentElement;
        fields.set(nodeId, (expected) => {
          if ((!replaceable || shadowDepth) && expected === undefined) return;
          if (!root.isConnected) return;
          const candidates = root.querySelectorAll(selector);
          // Only an empty slot may still be mounting. The caller checks the
          // original target identity (including form, row and accessible name).
          if (!candidates.length) return null;
          const next = candidates[0];
          if (candidates.length !== 1 || !sameParent(next.parentElement) || next.tagName !== element.tagName) return;
          if (expected === undefined ? (next as HTMLInputElement).value !== initial : !matchesValue(next, expected)) return;
          return next;
        });
      }
    }
    if (input.shared) {
      const owner = (candidate: Element) => summary.editable ? candidate.closest('form') : (candidate as HTMLInputElement).form;
      const form = owner(element);
      const capturedRoot = shadowDepth ? element.getRootNode() : document;
      const row = enclosingRow(element);
      for (let parent = rowStart(element, row); parent && !origins.has(parent); parent = scrollParent(parent)) {
        origins.set(parent, [parent.scrollLeft, parent.scrollTop]);
      }
      const context = targetContext(element, row);
      const original = identity(element, name, row, context);
      const hint = [...new Set(context.filter(Boolean))].join(' · ');
      if (hint) summary.context = trim(hint, 100);
      const expanded = element.getAttribute('aria-expanded');
      const selected = element.getAttribute('aria-selected');
      const checked = element.getAttribute('aria-checked');
      if (expanded === 'true' || expanded === 'false') summary.expanded = expanded === 'true';
      if (selected === 'true' || selected === 'false') summary.selected = selected === 'true';
      if (checked === 'true' || checked === 'false') summary.checked ??= checked === 'true';
      targets.set(nodeId, (candidate) => candidate.isConnected && candidate.ownerDocument === document
        && candidate.getRootNode() === capturedRoot && owner(candidate) === form && enclosingRow(candidate) === row
        && identity(candidate, accessibleName(candidate), row, targetContext(candidate, row)) === original);
    }
    nodes.set(nodeId, element);
    nodeIds.set(element, nodeId);
    summaries.set(nodeId, summary);
    return summary;
  };

  // Avoid matching the full selector list on every element. Use prototype
  // accessors because named controls can shadow methods on their form.
  const nativeControls = new Set(['button', 'input', 'select', 'textarea', 'summary']);
  const roles = new Set(['button', 'link', 'checkbox', 'radio', 'tab']);
  if (input.shared) {
    for (const role of ['combobox', 'listbox', 'option', 'treeitem', 'menuitem', 'switch', 'textbox',
      'slider', 'spinbutton', 'searchbox']) roles.add(role);
  }
  const isControl = (element: Element) => {
    if (input.shared?.editorOrigin && element === document.body && document.body.isContentEditable) return true;
    if (nativeControls.has(element.localName)) return true;
    const { getAttribute, hasAttribute } = Element.prototype;
    if (element.localName === 'a' && hasAttribute.call(element, 'href')) return true;
    const role = getAttribute.call(element, 'role');
    if (role && roles.has(role)) return true;
    if (uploadClose(element)) return true
    // The draft list exposes its actions as plain links inside a layout
    // landmark. The cursor depends on the host stylesheet and is not a role.
    if (input.shared && element.localName === 'a' && element.closest(rowSelector)
      && /^(编辑(草稿|文章)?|edit( draft)?)$/i.test(element.textContent?.trim() || '')
      && !element.closest('[inert],[aria-hidden="true"],[contenteditable]')) return true
    // Some editors use a link without href or display the title as text until
    // clicked. Only surface matching labels on an explicit query.
    if (input.shared && input.filter && input.focus && element instanceof HTMLElement
      && (element.localName === 'a' || (!element.childElementCount
        && (element.localName === 'span' || element.localName === 'div')))
      && !element.isContentEditable
      && trim(element.textContent).toLowerCase().includes(input.focus)
      && !element.closest('button,label,[role="button"],[role="link"],[contenteditable],[inert],[aria-hidden="true"]')
      && !element.parentElement?.closest('a')) {
      const cursor = getComputedStyle(element).cursor;
      if (cursor === 'pointer' || (element.localName !== 'a' && cursor === 'text')) return true;
    }
    return hasAttribute.call(element, 'contenteditable')
      && Element.prototype.matches.call(element, '[contenteditable="true"],[contenteditable=""],[contenteditable="plaintext-only"]');
  };
  let selected: PageNodeSummary | undefined;
  if (input.shared && input.selectionId) {
    const selections = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.selections')) as Map<string, Element> | undefined;
    const element = selections?.get(input.selectionId);
    if (element?.isConnected && element.ownerDocument === document && isControl(element) && !element.closest('[inert]')) {
      let shadowDepth = 0;
      for (let root = element.getRootNode(); root instanceof ShadowRoot; root = root.host.getRootNode()) shadowDepth++;
      selected = register(element, shadowDepth);
      if (selected?.visible) interactive.push(selected);
    }
  }
  // A form annotation is untrusted page metadata. Never invoke a tool or
  // forward its description, field values or schema to the native peer.
  const annotated: HTMLFormElement[] = [];
  const discoverForm = (form: HTMLFormElement) => {
    try {
      // Fields can shadow form properties, including action and elements.
      const attr = (key: string) => Element.prototype.getAttribute.call(form, key);
      const name = attr('toolname')?.trim();
      if (!name || !/^[a-zA-Z][a-zA-Z0-9_.-]{0,63}$/.test(name) || !attr('tooldescription')?.trim()) return;
      const target = attr('target') ?? document.querySelector('base[target]')?.getAttribute('target');
      if (target && target.toLowerCase() !== '_self') return;
      const url = new URL(Reflect.get(HTMLFormElement.prototype, 'action', form));
      if (url.origin !== location.origin || !['http:', 'https:'].includes(url.protocol) || url.username || url.password) return;
      const controls: HTMLFormControlsCollection = Reflect.get(HTMLFormElement.prototype, 'elements', form);
      if (controls.length > 100) return;
      let first: string | undefined;
      for (const control of Array.from(controls)) {
        if (control.matches('input[type=file i],input[type=password i],[formaction],[formtarget]')) return;
        const id = nodeIds.get(control);
        const summary = id && summaries.get(id);
        if (!first && summary && summary.visible && !summary.disabled && !summary.readOnly) first = id;
      }
      if (first) declarations.push({ name, first });
    } catch { /* Unsupported declarations must not block ordinary DOM access. */ }
  };
  let counted = 0;
  let visibleCount = 0;
  const watchedRoots: Array<Document | ShadowRoot> = [];
  const visitRoot = (root: Document | ShadowRoot, shadowDepth: number) => {
    if (root instanceof ShadowRoot && root.host.tagName.toLowerCase() === 'yakit-browser-agent') return;
    if (input.watch && watchedRoots.length < 64) watchedRoots.push(root);
    const walker = document.createTreeWalker(root, NodeFilter.SHOW_ELEMENT);
    let current = walker.nextNode();
    while (current) {
      const element = current as Element;
      if (countOnly && limitsReached.size) return;
      if (scannedElementCount >= MAX_SCANNED_ELEMENTS) {
        limitsReached.add('scanned_elements');
        return;
      }
      scannedElementCount += 1;
      // Shared captures only return interactive controls. Do not pre-register
      // each form and walk its subtree twice, or use up a control slot on it.
      if (!countOnly && input.shared && element instanceof HTMLFormElement && !input.focus && !input.selectionId
        && annotated.length < MAX_FORMS
        && Element.prototype.matches.call(element, 'form[toolname][tooldescription]:not([toolautosubmit])')) {
        annotated.push(element);
      }
      if (isControl(element)) {
        // A plain summary returns no handles. Only the truncation bit
        // depends on controls, so avoid labels, identities and field recovery.
        if (countOnly) {
          counted++;
          if (isVisible(element) || viaVisibleLabel(element)) visibleCount++;
          if (counted > MAX_NODES || visibleCount > VIEW_LIMIT) limitsReached.add('interactive_nodes');
        }
        const summary = countOnly ? undefined : register(element, shadowDepth);
        if (summary) {
          if (summary !== selected) interactive.push(summary);
        }
        if (summary && !input.shared) {
          const label = String(summary.accessibleName || summary.text || '');
          if (element instanceof HTMLInputElement && element.type === 'password') passwordFieldCount += 1;
          if (/\b(log\s?in|sign\s?in)\b|登录|登入/i.test(label)) hasLoginControl = true;
          if (/\b(log\s?out|sign\s?out)\b|退出|注销/i.test(label)) hasLogoutControl = true;
          if (/\b(account|profile|dashboard)\b|账户|账号|个人中心/i.test(label)) hasAccountControl = true;
        }
      }
      if (!input.shared && /^H[1-6]$/.test(element.tagName) && headings.length < MAX_HEADINGS) {
        headings.push({ level: Number(element.tagName.slice(1)), text: trim(element.textContent, 500) });
      }
      if (!input.shared && input.options.includeDom !== false && element instanceof HTMLFormElement && forms.length < MAX_FORMS) {
        const formSummary = register(element, shadowDepth);
        if (formSummary) {
          const fieldNodeIds: string[] = [];
          const fieldWalker = document.createTreeWalker(element, NodeFilter.SHOW_ELEMENT);
          let field = fieldWalker.nextNode();
          while (field && fieldNodeIds.length < 100) {
            const fieldElement = field as Element;
            if (fieldElement.matches('input,select,textarea,button')) {
              const fieldNodeId = register(fieldElement, shadowDepth)?.nodeId;
              if (fieldNodeId) fieldNodeIds.push(fieldNodeId);
            }
            field = fieldWalker.nextNode();
          }
          // Named fields can shadow the action, method and name properties.
          const action: string = Reflect.get(HTMLFormElement.prototype, 'action', element);
          forms.push({
            nodeId: formSummary.nodeId,
            semanticKey: formSummary.semanticKey,
            action: action.slice(0, 2_048),
            method: Reflect.get(HTMLFormElement.prototype, 'method', element) || 'get',
            name: (element.getAttribute('name') || '').slice(0, 240),
            fieldNodeIds,
          });
        }
      }
      if (!input.shared && element instanceof HTMLMetaElement && metaCount < 80) {
        const key = element.getAttribute('name') || element.getAttribute('property') || '';
        if (key) {
          meta[key.slice(0, 240)] = (element.content || '').slice(0, 2_048);
          metaCount += 1;
        }
      }
      if (element.shadowRoot) visitRoot(element.shadowRoot, shadowDepth + 1);
      current = walker.nextNode();
    }
  };
  let hovered = 0
  let identified = 0
  let incomplete = false
  if (input.shared && input.probeToolbar && input.focus && input.filter) {
    // Only an explicit toolbar probe may fire hover events. Require a new
    // visible tooltip adjacent to this button and retain the icon identity.
    const grant = input.shared;
    const valid = () => location.href === grant.url
      && Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.grant.v1')) === grant.id;
    // Some toolbars park the same tooltip offscreen between hovers.
    // Its wrapper may span the viewport even while the text is hidden.
    const tips = () => Array.from(document.querySelectorAll('[role="tooltip"],[class$="-tooltip"],[class*="-tooltip "],.tippy-box'))
      .flatMap((tip) => {
        if (!isVisible(tip) || getComputedStyle(tip).opacity === '0') return [];
        const text = trim(tip.textContent);
        if (!text || text.length > 80) return [];
        const walker = document.createTreeWalker(tip, NodeFilter.SHOW_TEXT);
        const range = document.createRange();
        const boxes: DOMRect[] = [];
        for (let part = walker.nextNode(); part; part = walker.nextNode()) {
          if (!part.nodeValue?.trim()) continue;
          range.selectNodeContents(part);
          boxes.push(...Array.from(range.getClientRects()).filter((box) =>
            box.width > 0 && box.height > 0 && box.left < innerWidth && box.right > 0 && box.top < innerHeight && box.bottom > 0));
        }
        return boxes.length ? [{ tip, text, boxes }] : [];
      });
    const buttons = document.querySelectorAll<HTMLButtonElement>('[role="toolbar"] button,[class*="toolbar" i] button,button[class*="toolbar" i]');
    const deadline = performance.now() + 4_500;
    for (const button of Array.from(buttons).slice(0, 24)) {
      if (!valid()) return;
      if (performance.now() >= deadline) {
        incomplete = true
        break
      }
      if (!isVisible(button) || disabled(button) || accessibleName(button)
        || !button.querySelector('svg,img,i,[role="img"],[class*="icon" i]')) continue;
      const rect = button.getBoundingClientRect();
      const x = rect.left + rect.width / 2;
      const y = rect.top + rect.height / 2;
      if (!button.contains(document.elementFromPoint(x, y))) continue;
      const before = new Map(tips().map(({ tip, text }) => [tip, text]));
      const fire = (type: string) => button.dispatchEvent(new MouseEvent(type, {
        bubbles: type === 'mouseover' || type === 'mouseout', clientX: x, clientY: y, view: window,
      }));
      hovered++
      fire('mouseover');
      fire('mouseenter');
      try {
        const readHint = () => {
          const names = new Set(tips().flatMap(({ tip, text, boxes }) =>
            before.get(tip) !== text && boxes.some((box) => x >= box.left - 6 && x <= box.right + 6
              && Math.min(Math.abs(box.top - rect.bottom), Math.abs(box.bottom - rect.top)) < 40) ? [text] : []));
          return names.size === 1 ? [...names][0] : undefined
        }
        // Hidden tabs may throttle a 50 ms timer to a full second. React to
        // the tooltip itself, including synchronous and CSS-transition cases.
        const name = readHint() ?? await new Promise<string | undefined>(resolve => {
          const check = () => {
            if (!button.isConnected || !valid()) return finish()
            const hint = readHint()
            if (hint) finish(hint)
          }
          const observer = new MutationObserver(check)
          const timeout = setTimeout(() => finish(valid() && button.isConnected ? readHint() : undefined), 250)
          function finish(hint?: string) {
            observer.disconnect()
            clearTimeout(timeout)
            document.removeEventListener('transitionend', check, true)
            resolve(hint)
          }
          observer.observe(document, { childList: true, subtree: true, characterData: true,
            attributes: true, attributeFilter: ['class', 'style', 'hidden', 'aria-hidden'] })
          document.addEventListener('transitionend', check, true)
        })
        if (!button.isConnected || !valid()) return
        if (!name) continue
        identified++
        if (name.toLowerCase().includes(input.focus)) toolbarHints.set(button, { markup: button.innerHTML, name })
      } finally {
        if (button.isConnected && valid()) {
          fire('mouseout');
          fire('mouseleave');
        }
      }
    }
  }
  if (input.options.includeDom !== false) visitRoot(document, 0);
  // Controls associated by form=id may appear after the closing form tag.
  for (const form of annotated) {
    discoverForm(form);
    if (declarations.length === 4) break;
  }
  if (headings.length >= MAX_HEADINGS) limitsReached.add('headings');
  if (forms.length >= MAX_FORMS) limitsReached.add('forms');

  const storageError = (error: unknown) => {
    try { return (error instanceof Error ? error.message : String(error)).slice(0, 500); }
    catch { return 'Storage access failed'; }
  };
  const readStorage = (name: 'localStorage' | 'sessionStorage'): PageStorageSummary => {
    const entries: Array<{ key: string; value: string; byteLength: number; authRelated: boolean; truncated: boolean }> = [];
    let approximateBytes = 0;
    let storage: Storage | undefined;
    try {
      storage = globalThis[name];
    } catch (error) {
      return { supported: false, entries, totalEntries: 0, approximateBytes, truncated: false, error: storageError(error) };
    }
    if (!storage) return { supported: false, entries, totalEntries: 0, approximateBytes, truncated: false };
    let totalEntries = 0;
    try {
      totalEntries = storage.length;
      for (let index = 0; index < totalEntries && entries.length < MAX_STORAGE_ENTRIES; index += 1) {
        const key = storage.key(index);
        if (!key) continue;
        const raw = storage.getItem(key) || '';
        if (approximateBytes >= MAX_STORAGE_BYTES) break;
        const bounded = truncateUtf8(raw, Math.min(MAX_STORAGE_VALUE, MAX_STORAGE_BYTES - approximateBytes));
        approximateBytes += encoder.encode(bounded.value).byteLength;
        entries.push({ key: key.slice(0, 500), value: bounded.value, byteLength: bounded.byteLength, authRelated: /(auth|token|jwt|session|login|user|csrf|sid)/i.test(key), truncated: bounded.truncated });
      }
      return { supported: true, entries, totalEntries, approximateBytes, truncated: entries.length < totalEntries };
    } catch (error) {
      return { supported: true, entries, totalEntries, approximateBytes, truncated: true, error: storageError(error) };
    }
  };

  const collectStorageInventory = async (): Promise<BrowserStorageInventory> => {
    const normalizeKey = (key: IDBValidKey): string | number => {
      if (typeof key === 'string') return key.slice(0, 500);
      if (typeof key === 'number') return key;
      if (key instanceof Date) return key.toISOString();
      if (Array.isArray(key)) return JSON.stringify(key).slice(0, 500);
      return `[binary key: ${key.byteLength} bytes]`;
    };
    const requestValue = <T,>(request: IDBRequest<T>, timeoutMs = 700): Promise<T> => new Promise((resolve, reject) => {
      const timer = globalThis.setTimeout(() => reject(new Error('IndexedDB request timed out')), timeoutMs);
      request.onsuccess = () => { globalThis.clearTimeout(timer); resolve(request.result); };
      request.onerror = () => { globalThis.clearTimeout(timer); reject(request.error || new Error('IndexedDB request failed')); };
    });
    let indexedDBApi: IDBFactory | undefined;
    let indexedDBAccessError: string | undefined;
    try { indexedDBApi = globalThis.indexedDB; }
    catch (error) { indexedDBAccessError = storageError(error); }
    const openDatabase = (api: IDBFactory, name: string): Promise<IDBDatabase> => new Promise((resolve, reject) => {
      const request = api.open(name);
      let settled = false;
      const timer = globalThis.setTimeout(() => { settled = true; reject(new Error('IndexedDB open timed out')); }, 700);
      request.onsuccess = () => {
        globalThis.clearTimeout(timer);
        if (settled) request.result.close(); else { settled = true; resolve(request.result); }
      };
      request.onerror = () => { globalThis.clearTimeout(timer); if (!settled) { settled = true; reject(request.error || new Error('IndexedDB open failed')); } };
      request.onblocked = () => { globalThis.clearTimeout(timer); if (!settled) { settled = true; reject(new Error('IndexedDB open was blocked')); } };
    });
    const indexedResult: BrowserStorageInventory['indexedDB'] = {
      supported: Boolean(indexedDBApi && typeof indexedDBApi.databases === 'function'),
      databases: [],
      truncated: false,
      ...(indexedDBAccessError ? { error: indexedDBAccessError } : {}),
    };
    if (indexedResult.supported && indexedDBApi) {
      try {
        const allDatabases = await Promise.race([
          indexedDBApi.databases(),
          new Promise<never>((_, reject) => globalThis.setTimeout(() => reject(new Error('IndexedDB inventory timed out')), 1_000)),
        ]);
        const databases = allDatabases.filter((database) => database.name).slice(0, 10);
        indexedResult.truncated = allDatabases.length > databases.length;
        let remainingStores = 50;
        for (const databaseInfo of databases) {
          const name = databaseInfo.name!;
          try {
            const database = await openDatabase(indexedDBApi, name);
            const storeNames = Array.from(database.objectStoreNames).slice(0, Math.min(20, remainingStores));
            const databaseSummary: BrowserStorageInventory['indexedDB']['databases'][number] = {
              name: name.slice(0, 500), version: database.version, stores: [],
              truncated: database.objectStoreNames.length > storeNames.length,
            };
            if (storeNames.length > 0) {
              for (const storeName of storeNames) {
                try {
                  const store = database.transaction(storeName, 'readonly').objectStore(storeName);
                  const [count, keys] = await Promise.all([
                    requestValue(store.count()),
                    requestValue(store.getAllKeys(undefined, 10)),
                  ]);
                  databaseSummary.stores.push({
                    name: storeName.slice(0, 500),
                    keyPath: typeof store.keyPath === 'string'
                      ? store.keyPath.slice(0, 500)
                      : Array.isArray(store.keyPath) ? store.keyPath.map((item) => item.slice(0, 500)).slice(0, 20) : null,
                    autoIncrement: store.autoIncrement,
                    count,
                    sampleKeys: keys.map(normalizeKey),
                    truncated: count > keys.length,
                  });
                } catch (error) {
                  databaseSummary.stores.push({
                    name: storeName.slice(0, 500), keyPath: null, autoIncrement: false, sampleKeys: [], truncated: true,
                    error: storageError(error),
                  });
                }
                remainingStores -= 1;
              }
            }
            database.close();
            indexedResult.databases.push(databaseSummary);
            if (remainingStores <= 0) { indexedResult.truncated = true; break; }
          } catch (error) {
            indexedResult.databases.push({
              name: name.slice(0, 500), version: databaseInfo.version || 0, stores: [], truncated: true,
              error: storageError(error),
            });
          }
        }
      } catch (error) {
        indexedResult.error = storageError(error);
      }
    }
    let cacheStorageApi: CacheStorage | undefined;
    let cacheStorageAccessError: string | undefined;
    try { cacheStorageApi = globalThis.caches; }
    catch (error) { cacheStorageAccessError = storageError(error); }
    const cacheResult: BrowserStorageInventory['cacheStorage'] = {
      supported: Boolean(cacheStorageApi && typeof cacheStorageApi.keys === 'function'),
      names: [],
      truncated: false,
      ...(cacheStorageAccessError ? { error: cacheStorageAccessError } : {}),
    };
    if (cacheResult.supported && cacheStorageApi) {
      try {
        const names = await cacheStorageApi.keys();
        cacheResult.names = names.slice(0, 50).map((name) => name.slice(0, 500));
        cacheResult.truncated = names.length > cacheResult.names.length;
      } catch (error) {
        cacheResult.error = storageError(error);
      }
    }
    return { indexedDB: indexedResult, cacheStorage: cacheResult };
  };

  const cryptoCandidates: Array<{ path: string; kind: string }> = [];
  if (!input.shared) {
    const cryptoPattern = /(encrypt|decrypt|crypto|cipher|sign|hash|md5|sha|aes|rsa|sm2|sm3|sm4|encode|decode)/i;
    for (const key of Object.getOwnPropertyNames(window).slice(0, 5_000)) {
      if (!cryptoPattern.test(key)) continue;
      try { cryptoCandidates.push({ path: key, kind: typeof Reflect.get(window, key) }); }
      catch { cryptoCandidates.push({ path: key, kind: 'unreadable' }); }
      if (cryptoCandidates.length >= 100) break;
    }
  }
  const watchTargets = new Set<Element>();
  const collectBodyText = () => {
    if (input.options.includeDom === false || !document.body) return { value: '', truncated: false };
    const parts: string[] = [];
    const walker = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    let remaining = MAX_BODY_TEXT;
    let visited = 0;
    let truncated = false;
    let current = walker.nextNode();
    while (current && remaining > 0 && visited < 5_000) {
      visited += 1;
      const parent = current.parentElement;
      if (parent && !parent.closest('script,style,noscript,template,[hidden],[aria-hidden="true"],yakit-browser-agent')) {
        const raw = current.nodeValue || '';
        // A hidden text node can contain a large markup payload ahead of the readable page content.
        if (input.shared && (parent.checkVisibility?.({ visibilityProperty: true }) === false
          || /^\s*<(?:style|script)\b/i.test(raw))) {
          if (input.watch && input.focus && raw.slice(0, MAX_BODY_TEXT).toLowerCase().includes(input.focus)) {
            watchTargets.add(parent);
          }
          current = walker.nextNode();
          continue;
        }
        const normalized = raw.slice(0, MAX_BODY_TEXT).replace(/\s+/g, ' ').trim();
        if (normalized) {
          const separatorBytes = parts.length ? 1 : 0;
          if (remaining <= separatorBytes) { truncated = true; break; }
          const bounded = truncateUtf8(normalized, remaining - separatorBytes);
          parts.push(bounded.value);
          remaining -= bounded.byteLength + separatorBytes;
          truncated ||= bounded.truncated || raw.length > MAX_BODY_TEXT;
        }
      }
      current = walker.nextNode();
    }
    if (current || visited >= 5_000) truncated = true;
    return { value: parts.join('\n'), truncated };
  };
  const bodyText = collectBodyText();
  let storageInventory: BrowserStorageInventory | undefined;
  if (input.options.includeStorage) {
    try {
      storageInventory = await collectStorageInventory();
    } catch (error) {
      const message = storageError(error);
      storageInventory = {
        indexedDB: { supported: false, databases: [], truncated: false, error: message },
        cacheStorage: { supported: false, names: [], truncated: false, error: message },
      };
    }
  }
  const localStorageSummary = input.options.includeStorage ? readStorage('localStorage') : undefined;
  const sessionStorageSummary = input.options.includeStorage ? readStorage('sessionStorage') : undefined;
  // Arm before returning the snapshot. An event between the read and the next
  // executeScript must remain observable, including in a throttled background tab.
  Reflect.get(globalThis, registryKey)?.wake?.stop();
  const watch = () => {
    let resolve!: () => void;
    const changed = new Promise<void>((done) => { resolve = done; });
    // Unrelated clocks and animated styles can invalidate the entire tree
    // every frame. Watch the matched controls and their composed ancestors.
    const focus = input.focus!;
    const related = new WeakSet<Node>();
    for (const summary of interactive) {
      const name = summary.accessibleName || summary.text || summary.placeholder || summary.name || summary.selectorHint;
      if (!name.toLowerCase().includes(focus)) continue;
      watchTargets.add(nodes.get(summary.nodeId)!);
    }
    for (const match of watchTargets) {
      let node: Element | undefined = match;
      while (node && !related.has(node)) {
        related.add(node);
        const root = node.getRootNode();
        node = node.assignedSlot ?? node.parentElement ?? (root instanceof ShadowRoot ? root.host : undefined);
      }
    }
    const relevant = (change: MutationRecord) => {
      if (related.has(change.target)) return true;
      if (change.type === 'attributes') {
        const attribute = change.attributeName!;
        return attribute !== 'style' && attribute !== 'class' && !attribute.startsWith('data-');
      }
      const node = change.type === 'characterData' ? change.target
        : change.addedNodes.length === 1 ? change.addedNodes[0] : undefined;
      // Only exclude a single unrelated text update. A structural change
      // can introduce an entire new subtree, including a shadow host.
      return !(node instanceof Text) || node.length > 512 || node.data.toLowerCase().includes(focus);
    };
    const observer = new MutationObserver((records) => {
      if (records.length > 64 || records.some(relevant)) stop();
    });
    const events = ['input', 'change', 'pagehide', 'transitionend', 'animationend'];
    const timeout = setTimeout(stop, 4000);
    function stop() {
      observer.disconnect();
      for (const event of events) window.removeEventListener(event, stop, true);
      clearTimeout(timeout);
      resolve();
    }
    for (const root of watchedRoots) observer.observe(root, {
      subtree: true, childList: true, characterData: true, attributes: true,
    });
    for (const event of events) window.addEventListener(event, stop, true);
    return { changed, stop };
  };
  const hasEditorSelection = (editor?: HTMLElement) => {
    // A collapsed DOM range can still replace a widget while the editor
    // retains its temporary selection proxy.
    if (editor === document.body && editor.lastElementChild?.matches('div[data-cke-hidden-sel="1"][data-cke-temp="1"]')) return true
    const selection = window.getSelection()
    return !!editor && !!selection?.rangeCount && !selection.isCollapsed && selection.getRangeAt(0).intersectsNode(editor)
  }
  const editorUnchanged = (pending: { ref: WeakRef<HTMLElement>; expected?: string }) => {
    const editor = pending.ref.deref()
    return !!editor?.isConnected && editor.isContentEditable && editor.ownerDocument === document
      && pending.expected !== undefined && matchesValue(editor, pending.expected)
  }
  const pendingEditor = input.shared && Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.pending-editor'))
  const registry = { captureId: input.captureId, nodes, summaries, fields, targets, rowMoved, disabled, readOnly, editorText, placeholderOnly, defaultTitle, hasEditorMedia, matchesValue, selectionKey,
    fileForButton, editorUnchanged, hasEditorSelection, sourceLines,
    collect: input.shared ? collectDocumentContext : undefined,
    wake: input.watch ? watch() : undefined };
  Reflect.set(globalThis, registryKey, registry);
  const feedbackBox = input.shared
    ? Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.feedback-box.v1')) as HTMLElement | undefined
    : undefined;
  const bounds = feedbackBox?.isConnected && !feedbackBox.hidden && !document.hidden ? feedbackBox.getBoundingClientRect() : undefined;
  // Only inspect the isolated world's API surface. Never enter the page's
  // main world or use experimental testing APIs to enumerate or run tools.
  let api = 'unavailable';
  if (declarations.length) {
    for (const [key, host] of [['document', document], ['navigator', navigator]] as const) {
      try {
        const context = Reflect.get(host, 'modelContext');
        if (typeof context?.registerTool === 'function' || typeof context?.getTools === 'function') { api = key; break; }
      } catch { /* The browser can deny access to the API. */ }
    }
  }
  // Project inside the isolated world. Only the bounded observation crosses
  // the extension bridge. Keep full summaries and live references in the registry.
  if (input.shared) {
    const { captureId, selectionId, focus, filter } = input;
    const feedback = bounds && bounds.width > 0 && bounds.height > 0 ? {
      label: feedbackBox!.textContent || '',
      border_color: getComputedStyle(feedbackBox!).borderTopColor,
      bounds: { x: bounds.x, y: bounds.y, width: bounds.width, height: bounds.height },
    } : null;
    const controls = interactive.filter((node) => node.visible || node.fileInput?.via_label);
    const label = (node: PageNodeSummary) => node.accessibleName || node.text || node.placeholder || node.name || node.selectorHint;
    const matches = focus ? controls.filter((node) => label(node).toLowerCase().includes(focus)) : [];
    matches.sort((a, b) => Number(a.disabled) - Number(b.disabled));
    const ordered = filter ? matches : matches.length ? [...new Set([...matches, ...controls])] : controls;
    const labels = new Set<string>();
    const repeated = new Set<string>();
    for (const node of ordered) {
      const name = label(node);
      if (labels.has(name) || omittedLabels.has(name)) repeated.add(name);
      labels.add(name);
    }
    const hints = new Map(declarations.map(({ first, name }) => [first, { name, api, mode: 'dom_only' }]));
    const nodeLimit = filter ? QUERY_LIMIT : VIEW_LIMIT;
    // Keep editor readback separate from truncated page text. Only return
    // visible text and media positions, never HTML, image URLs or DOM IDs.
    let remaining = 16_000;
    const editors: { node_id: string; kind: string; text: string; empty: boolean; default_title?: boolean; changed_since_input?: boolean; selection_active?: boolean; value_matches_view?: boolean; formatting?: Record<string, number>; heading_levels?: string; images_sharing_text_block?: number[]; images: number; truncated: boolean }[] = [];
    const editorFrames: string[] = []
    if (input.editor) {
      // Report eligibility separately from frame grants. Never read the
      // content of an unshared frame or send its document URL or identifiers.
      if (window === window.top) {
        for (const frame of Array.from(document.querySelectorAll('iframe')).slice(0, 12)) {
          if (!isVisible(frame)) editorFrames.push('hidden')
          else if (frame.hasAttribute('sandbox')) editorFrames.push('sandboxed')
          else {
            const child = frame.contentDocument
            if (!child || child.defaultView?.origin !== location.origin) editorFrames.push('unavailable')
            else if (!child.body || child.readyState === 'loading') editorFrames.push('loading')
            else if (child.body.isContentEditable) {
              const source = child.location.href
              editorFrames.push(source === location.href ? 'inherited_editor'
                : source === 'about:blank' ? 'blank_editor' : source === 'about:srcdoc' ? 'srcdoc_editor' : 'same_origin_editor')
            } else editorFrames.push('no_editable_body')
          }
        }
      }
      for (const node of ordered.slice(0, nodeLimit)) {
        const el = registry.nodes.get(node.nodeId);
        if (!(el instanceof HTMLElement) || !node.visible || el.closest('[inert],[aria-hidden="true"]')) continue;
        const title = (el instanceof HTMLTextAreaElement || (el instanceof HTMLInputElement && el.type === 'text'))
          && /标题|\btitle\b/i.test(el.placeholder || node.accessibleName || '');
        if (!title && !node.editable) continue;
        let text = '';
        let images = 0;
        const formatting: Record<string, number> = {}
        let headings = ''
        let truncated = false;
        const add = (value: string) => {
          if (value.length > remaining) truncated = true;
          const part = value.slice(0, remaining);
          text += part;
          remaining -= part.length;
        };
        // Keep block identities until traversal finishes. Text can follow a
        // photo, and user content can itself contain a literal image marker.
        const imageBlocks: { hasText: boolean }[] = []
        const visit = (item: Node, depth: number, parentBlock: { hasText: boolean }, mediaOnly = false) => {
          if (truncated || depth > 64) { truncated = true; return; }
          if (item.nodeType === Node.TEXT_NODE) {
            if (!mediaOnly) {
              const value = item.nodeValue || ''
              add(value)
              if (!truncated && value.trim()) parentBlock.hasText = true
            }
            return
          }
          if (isBodyHint(item) || (item instanceof HTMLDivElement && item.matches('[data-cke-hidden-sel="1"][data-cke-temp="1"]'))) return
          if (!(item instanceof HTMLElement) || item.matches('script,style,noscript,button,input,textarea,[hidden],[aria-hidden="true"]')) return;
          const style = getComputedStyle(item);
          if (style.display === 'none' || style.visibility !== 'visible' || style.opacity === '0') return;
          const block = /^(block|list-item|table-row|flex|grid)$/.test(style.display)
          const currentBlock = block ? { hasText: false } : parentBlock
          if (item.localName === 'br') {
            if (!mediaOnly) add('\n')
            return
          }
          if (item instanceof HTMLImageElement) {
            if (item.matches('.cke_widget_drag_handler,.ProseMirror-separator[alt=""]:not([src]):not([srcset])')) return
            if (images < 128) imageBlocks.push(currentBlock)
            add('[图片' + (++images) + ']')
            return
          }
          // A non-editable widget can contain multiple photos alongside
          // hidden previews, drag handles and buttons. Visit visible media only.
          if (mediaOnly || (item.contentEditable === 'false' && item.querySelector('img'))) {
            for (let child = item.firstChild; child && !truncated; child = child.nextSibling) visit(child, depth + 1, currentBlock, true)
            return
          }
          if (item !== el && item.matches('h1,h2,h3,h4,h5,h6,strong,b,blockquote,ul,ol,li,code,pre,a[href],i,em')) {
            const tag = item.localName === 'b' ? 'strong' : item.localName === 'i' ? 'em' : item.localName
            // Empty anchors are placeholders, not retained hyperlinks.
            if (tag !== 'a' || item.getAttribute('href')?.trim()) formatting[tag] = (formatting[tag] || 0) + 1
            if (/^h[1-6]$/.test(tag) && headings.length <= 128) headings += tag[1]
          }
          if (block && text && !text.endsWith('\n')) add('\n');
          const before = text.length;
          for (let child = item.firstChild; child && !truncated; child = child.nextSibling) visit(child, depth + 1, currentBlock);
          if (block && (text.length === before || !text.endsWith('\n'))) add('\n');
        };
        const generatedTitle = title && defaultTitle(el)
        const source = sourceLines(el)
        if (title) add(el.value);
        else if (source !== undefined) add(source)
        else if (!placeholderOnly(el)) visit(el, 0, { hasText: false });
        editors.push({
          node_id: node.nodeId, kind: title ? 'title' : el.localName === 'pre' ? 'source' : 'body',
          text, images, truncated, empty: !truncated && (!text.trim() || generatedTitle) && !hasEditorMedia(el),
          ...(generatedTitle ? { default_title: true } : {}),
          ...(!title && hasEditorSelection(el) ? { selection_active: true } : {}),
          ...(pendingEditor?.grant === input.shared?.id && pendingEditor?.ref.deref() === el && !editorUnchanged(pendingEditor)
            ? { changed_since_input: true } : {}),
          ...(el.localName === 'pre' && !truncated ? { value_matches_view: matchesValue(el, text) } : {}),
          ...(!title && el.localName !== 'pre' ? { formatting } : {}),
          ...(images && imageBlocks.length === images && !truncated
            ? { images_sharing_text_block: imageBlocks.flatMap((block, i) => block.hasText ? [i + 1] : []) } : {}),
          ...(headings && headings.length <= 128 ? { heading_levels: headings } : {}),
        });
        if (editors.length >= 8) break;
      }
    }
    const nodes = input.summary ? [] : ordered.slice(0, nodeLimit).map((node) => ({
      ...(hints.has(node.nodeId) ? { webmcp: hints.get(node.nodeId) } : {}),
      node_id: node.nodeId,
      tag: node.tag,
      label: label(node),
      ...(node.role ? { role: node.role } : {}),
      ...(node.context && (repeated.has(label(node)) || (node.tag === 'a' && /^(编辑|edit)/i.test(label(node)))) ? { context: node.context } : {}),
      ...(node.expanded !== undefined ? { expanded: node.expanded } : {}),
      ...(node.selected !== undefined ? { selected: node.selected } : {}),
      ...(node.type ? { type: node.type } : {}),
      ...(node.disabled ? { disabled: true } : {}),
      ...(node.readOnly ? { readonly: true } : {}),
      ...(node.range ? { range: node.range } : {}),
      ...(node.fileInput ? { file_input: node.fileInput } : {}),
      ...(node.editable ? { contenteditable: true } : {}),
      ...(filter && !node.editable && (node.tag === 'div' || node.tag === 'span') ? { click_only: true } : {}),
      ...(node.multiple ? { multiple: true } : {}),
      ...(node.options ? { options: node.options } : {}),
      ...(node.optionsTruncated ? { options_truncated: true } : {}),
      ...(node.checked !== undefined ? { checked: node.checked } : {}),
    }));
    const selectedNode = selectionId && nodes.find((node) => node.node_id === selected?.nodeId);
    const body = bodyText.value;
    const hit = focus ? body.toLowerCase().indexOf(focus) : -1;
    // Keep the evidence inside the small preview returned with an action.
    let start = filter || hit > 1000 ? Math.max(0, hit - 200) : 0;
    if (start && /[\uDC00-\uDFFF]/.test(body[start])) start--;
    let end = Math.min(body.length, start + (filter ? 600 : 5000));
    if (end < body.length && /[\uDC00-\uDFFF]/.test(body[end])) end--;
    const text = filter && hit < 0 ? '' : body.slice(start, end);
    return {
      capture_id: captureId,
      title: document.title.slice(0, 1_000),
      url: location.href.slice(0, 8_192),
      text,
      ...(filter ? { matched_controls: matches.length + omittedMatches } : {}),
      feedback,
      visibility: document.visibilityState,
      nodes,
      ...(input.editor ? { editors } : {}),
      ...(editorFrames.length ? { editor_frames: editorFrames } : {}),
      ...(input.probeToolbar ? { toolbar_probe: { hovered, identified, incomplete } } : {}),
      ...(input.probeToolbar && document.hidden && matches.length === 0
        ? { probe_status: 'page_hidden', hint: '页面在后台，无法确认悬停提示。恢复前台后再观察，不能按图标顺序猜测。' } : {}),
      ...(selectedNode ? { selection_id: selectionId, selected_node: selectedNode } : {}),
      truncated: bodyText.truncated || start > 0 || end < body.length
        || ordered.length > nodeLimit || limitsReached.size > 0,
    };
  }
  return {
    document: {
      title: document.title.slice(0, 1_000),
      url: location.href.slice(0, 8_192),
      referrer: document.referrer.slice(0, 8_192),
      language: (document.documentElement.lang || navigator.language).slice(0, 100),
      charset: document.characterSet,
      readyState: document.readyState,
      bodyText: bodyText.value,
      bodyTextTruncated: bodyText.truncated,
      headings,
      forms,
      interactive,
      meta,
      localStorage: localStorageSummary,
      sessionStorage: sessionStorageSummary,
      storageInventory,
      cryptoCandidates,
      scannedElementCount,
      limitsReached: [...limitsReached],
    },
    authenticationSeed: { passwordFieldCount, hasLoginControl, hasLogoutControl, hasAccountControl },
  };
}

interface ContextDigest {
  captureId: string;
  documentId?: string;
  title: string;
  url: string;
  authentication: PageAuthenticationSignals['status'];
  included: string;
  nodes: Map<string, PageContextChange & { signature: string }>;
  formSignature: string;
  storageKeys: Set<string>;
  cookieNames: Set<string>;
}

const contextDigests = new Map<string, ContextDigest>();
const MAX_MEMORY_CONTEXT_DIGESTS = 32;
const MAX_PERSISTED_CONTEXT_DIGESTS = 8;
const contextSessionStorage = (browser.storage as unknown as {
  session?: { get(key: string): Promise<Record<string, unknown>>; set(items: Record<string, unknown>): Promise<void> };
}).session;
let contextPersistTimer: ReturnType<typeof globalThis.setTimeout> | undefined;

interface StoredContextDigest extends Omit<ContextDigest, 'nodes' | 'storageKeys' | 'cookieNames'> {
  nodes: Array<[string, PageContextChange & { signature: string }]>;
  storageKeys: string[];
  cookieNames: string[];
}

function storedDigest(input: ContextDigest): StoredContextDigest {
  return { ...input, nodes: [...input.nodes], storageKeys: [...input.storageKeys], cookieNames: [...input.cookieNames] };
}

function normalizeStoredContextDigest(input: unknown): { key: string; digest: ContextDigest } | undefined {
  if (!input || typeof input !== 'object' || Array.isArray(input)) return undefined;
  const entry = input as Partial<StoredContextDigest> & { key?: unknown };
  if (typeof entry.key !== 'string' || !/^\d+:\d+$/.test(entry.key)
    || typeof entry.captureId !== 'string' || !entry.captureId
    || typeof entry.title !== 'string' || typeof entry.url !== 'string'
    || !Array.isArray(entry.nodes) || !Array.isArray(entry.storageKeys) || !Array.isArray(entry.cookieNames)
    || !['authenticated', 'unauthenticated', 'unknown'].includes(String(entry.authentication))) return undefined;
  const nodes = entry.nodes.slice(-400).flatMap((item) => {
    if (!Array.isArray(item) || item.length !== 2 || typeof item[0] !== 'string'
      || !item[1] || typeof item[1] !== 'object' || Array.isArray(item[1])) return [];
    const value = item[1] as Partial<PageContextChange & { signature: string }>;
    if (typeof value.semanticKey !== 'string' || typeof value.tag !== 'string'
      || typeof value.text !== 'string' || typeof value.signature !== 'string') return [];
    return [[item[0].slice(0, 500), {
      semanticKey: value.semanticKey.slice(0, 500),
      tag: value.tag.slice(0, 120),
      text: value.text.slice(0, 500),
      nodeId: typeof value.nodeId === 'string' ? value.nodeId.slice(0, 240) : undefined,
      signature: value.signature.slice(0, 2_048),
    }] as [string, PageContextChange & { signature: string }]];
  });
  return {
    key: entry.key,
    digest: {
      captureId: entry.captureId.slice(0, 240),
      documentId: typeof entry.documentId === 'string' ? entry.documentId.slice(0, 500) : undefined,
      title: entry.title.slice(0, 1_000),
      url: entry.url.slice(0, 8_192),
      authentication: entry.authentication as PageAuthenticationSignals['status'],
      included: typeof entry.included === 'string' && /^(true|false):(true|false):(true|false)$/.test(entry.included)
        ? entry.included
        : 'true:false:false',
      nodes: new Map(nodes),
      formSignature: typeof entry.formSignature === 'string' ? entry.formSignature.slice(0, 64 * 1024) : '',
      storageKeys: new Set(entry.storageKeys.filter((value): value is string => typeof value === 'string').slice(-200)),
      cookieNames: new Set(entry.cookieNames.filter((value): value is string => typeof value === 'string').slice(-200)),
    },
  };
}

async function restoreContextDigests(): Promise<void> {
  if (!contextSessionStorage) return;
  try {
    const stored = await contextSessionStorage.get(CONTEXT_DIGEST_STORAGE_KEY);
    const values = stored[CONTEXT_DIGEST_STORAGE_KEY];
    if (!Array.isArray(values)) return;
    for (const item of values.slice(-MAX_PERSISTED_CONTEXT_DIGESTS)) {
      const normalized = normalizeStoredContextDigest(item);
      if (normalized) contextDigests.set(normalized.key, normalized.digest);
    }
  } catch {
    // Context diff remains available in memory when session storage is unavailable.
  }
}

const contextDigestRestore = restoreContextDigests();

function scheduleContextDigestPersist(): void {
  if (!contextSessionStorage || contextPersistTimer) return;
  contextPersistTimer = globalThis.setTimeout(() => {
    contextPersistTimer = undefined;
    const values = [...contextDigests].slice(-MAX_PERSISTED_CONTEXT_DIGESTS).map(([key, digest]) => ({ key, ...storedDigest(digest) }));
    void contextSessionStorage.set({ [CONTEXT_DIGEST_STORAGE_KEY]: values }).catch(() => undefined);
  }, 250);
}

browser.tabs.onRemoved.addListener((tabId) => {
  let changed = false;
  for (const key of contextDigests.keys()) {
    if (!key.startsWith(`${tabId}:`)) continue;
    contextDigests.delete(key);
    changed = true;
  }
  if (changed) scheduleContextDigestPersist();
});

function difference(left: Set<string>, right: Set<string>, limit = 100): string[] {
  return [...left].filter((item) => !right.has(item)).slice(0, limit);
}

async function contextDiff(context: Omit<PageContext, 'diff'>): Promise<PageContextDiff> {
  await contextDigestRestore;
  const key = `${context.target.tabId}:${context.target.frameId}`;
  const nodes = new Map(context.document.interactive.map((node) => [node.semanticKey, {
    semanticKey: node.semanticKey, tag: node.tag, text: node.accessibleName || node.text, nodeId: node.nodeId,
    signature: `${node.visible}|${node.disabled}|${node.required}|${node.checked ?? ''}|${node.href || ''}`,
  }]));
  const storageKeys = new Set([
    ...(context.document.localStorage?.entries.map((entry) => `local:${entry.key}`) || []),
    ...(context.document.sessionStorage?.entries.map((entry) => `session:${entry.key}`) || []),
  ]);
  const cookieNames = new Set(context.authentication.cookieNames);
  const current: ContextDigest = {
    captureId: context.captureId,
    documentId: context.target.documentId,
    title: context.document.title,
    url: context.document.url,
    authentication: context.authentication.status,
    included: `${context.included.dom}:${context.included.storage}:${context.included.cookies}`,
    nodes,
    formSignature: context.document.forms.map((form) => `${form.semanticKey}|${form.method}|${form.action}|${form.fieldNodeIds.length}`).join('\n'),
    storageKeys,
    cookieNames,
  };
  const previous = contextDigests.get(key);
  contextDigests.delete(key);
  contextDigests.set(key, current);
  while (contextDigests.size > MAX_MEMORY_CONTEXT_DIGESTS) contextDigests.delete(contextDigests.keys().next().value!);
  scheduleContextDigestPersist();
  if (!previous) {
    return {
      kind: 'initial', toCaptureId: context.captureId, changedSections: [],
      addedNodes: [], removedNodes: [], addedStorageKeys: [], removedStorageKeys: [], addedCookieNames: [], removedCookieNames: [],
    };
  }
  const changedSections = new Set<PageContextDiff['changedSections'][number]>();
  const sameOptions = previous.included === current.included;
  const [previousDom, previousStorage, previousCookies] = previous.included.split(':').map((value) => value === 'true');
  if (!sameOptions) changedSections.add('capture_options');
  if (previous.title !== current.title || previous.url !== current.url || previous.documentId !== current.documentId) changedSections.add('document');
  if (sameOptions && previous.authentication !== current.authentication) changedSections.add('authentication');
  if (previousDom && context.included.dom && previous.formSignature !== current.formSignature) changedSections.add('forms');
  const addedNodes = previousDom && context.included.dom ? [...current.nodes.entries()].filter(([semanticKey, node]) => {
    const old = previous.nodes.get(semanticKey);
    return !old || old.signature !== node.signature;
  }).map(([, node]) => node).slice(0, 50) : [];
  const removedNodes = previousDom && context.included.dom ? [...previous.nodes.entries()].filter(([semanticKey, node]) => {
    const next = current.nodes.get(semanticKey);
    return !next || next.signature !== node.signature;
  }).map(([, node]) => ({ semanticKey: node.semanticKey, tag: node.tag, text: node.text })).slice(0, 50) : [];
  if (addedNodes.length || removedNodes.length) changedSections.add('interactive');
  const addedStorageKeys = previousStorage && context.included.storage ? difference(current.storageKeys, previous.storageKeys) : [];
  const removedStorageKeys = previousStorage && context.included.storage ? difference(previous.storageKeys, current.storageKeys) : [];
  if (addedStorageKeys.length || removedStorageKeys.length) changedSections.add('storage');
  const addedCookieNames = previousCookies && context.included.cookies ? difference(current.cookieNames, previous.cookieNames) : [];
  const removedCookieNames = previousCookies && context.included.cookies ? difference(previous.cookieNames, current.cookieNames) : [];
  if (addedCookieNames.length || removedCookieNames.length) changedSections.add('cookies');
  const documentChanged = Boolean(previous.documentId && current.documentId && previous.documentId !== current.documentId);
  return {
    kind: documentChanged ? 'document_changed' : changedSections.size ? 'changed' : 'unchanged',
    fromCaptureId: previous.captureId,
    toCaptureId: context.captureId,
    changedSections: [...changedSections], addedNodes, removedNodes,
    addedStorageKeys, removedStorageKeys, addedCookieNames, removedCookieNames,
  };
}

function authenticationSignals(
  seed: { passwordFieldCount: number; hasLoginControl: boolean; hasLogoutControl: boolean; hasAccountControl: boolean },
  documentContext: PageContext['document'],
  cookieNames: string[],
): PageAuthenticationSignals {
  const evidence: string[] = [];
  let score = 0;
  if (seed.hasLogoutControl) { score += 3; evidence.push('页面存在退出登录控件'); }
  if (seed.hasAccountControl) { score += 2; evidence.push('页面存在账户或个人中心控件'); }
  if (seed.passwordFieldCount > 0) { score -= 2; evidence.push(`页面存在 ${seed.passwordFieldCount} 个密码输入框`); }
  if (seed.hasLoginControl) { score -= 1; evidence.push('页面存在登录控件'); }
  const authCookieNames = cookieNames.filter((name) => /(auth|token|jwt|session|login|sid)/i.test(name));
  if (authCookieNames.length > 0) { score += 2; evidence.push(`发现 ${authCookieNames.length} 个疑似认证 Cookie 名称`); }
  const storageKeys = [
    ...(documentContext.localStorage?.entries || []),
    ...(documentContext.sessionStorage?.entries || []),
  ].filter((entry) => entry.authRelated).map((entry) => entry.key);
  if (storageKeys.length > 0) { score += 2; evidence.push(`发现 ${storageKeys.length} 个疑似认证 Storage 键`); }
  return {
    status: score >= 2 ? 'authenticated' : score <= -2 ? 'unauthenticated' : 'unknown',
    confidence: Math.min(0.95, Math.round((0.3 + Math.abs(score) * 0.1) * 100) / 100),
    evidence: evidence.slice(0, 8),
    passwordFieldCount: seed.passwordFieldCount,
    cookieNames: cookieNames.slice(0, 200),
    storageKeys: storageKeys.slice(0, 200),
  };
}

function isCollectedDocumentContext(
  input: unknown,
): input is Extract<Awaited<ReturnType<typeof collectDocumentContext>>, { document: object }> {
  if (!input || typeof input !== 'object' || Array.isArray(input)) return false;
  const value = input as {
    document?: Record<string, unknown>;
    authenticationSeed?: Record<string, unknown>;
  };
  return Boolean(
    value.document
    && typeof value.document.url === 'string'
    && typeof value.document.title === 'string'
    && Array.isArray(value.document.interactive)
    && Array.isArray(value.document.forms)
    && value.authenticationSeed
    && typeof value.authenticationSeed.passwordFieldCount === 'number'
    && typeof value.authenticationSeed.hasLoginControl === 'boolean'
    && typeof value.authenticationSeed.hasLogoutControl === 'boolean'
    && typeof value.authenticationSeed.hasAccountControl === 'boolean',
  );
}

export async function capturePageContext(options: PageContextOptions = {}, input?: BrowserTarget | number): Promise<PageContext> {
  const tab = await getTab(typeof input === 'number' ? input : input?.tabId);
  if (!/^https?:/i.test(tab.url)) throw new Error('当前页面不允许采集上下文');
  const target = await resolveDocumentTarget(input || tab.id);
  const captureId = crypto.randomUUID();
  let injections: Array<Browser.scripting.InjectionResult & { error?: string }>;
  try {
    injections = await browser.scripting.executeScript({
      target: scriptingTarget(target),
      world: 'MAIN',
      func: collectDocumentContext,
      args: [{ options, captureId }],
    });
  } catch (error) {
    const message = error instanceof Error ? error.message : String(error);
    throw new ExtensionError('context_capture_failed', `页面上下文采集失败：${message}`);
  }
  if (injections.length !== 1) throw new ExtensionError('context_capture_failed', '页面上下文采集无法唯一定位目标文档');
  const [{ result, error }] = injections;
  if (error) throw new ExtensionError('context_capture_failed', `页面上下文采集失败：${error}`);
  if (result === undefined) throw new ExtensionError('context_capture_failed', '页面上下文采集脚本没有返回结果');
  if (!isCollectedDocumentContext(result)) {
    throw new ExtensionError('context_capture_failed', '页面上下文采集脚本没有返回结构化上下文');
  }
  const collected = result;
  const cookieStoreId = options.includeCookies ? await resolveTabCookieStoreId(target.tabId) : undefined;
  let cookies: Awaited<ReturnType<typeof listCookies>> | undefined;
  let frames: Awaited<ReturnType<typeof getFrameInventory>>;
  let lifecycle: Awaited<ReturnType<typeof getPageLifecycle>>;
  try {
    [cookies, frames, lifecycle] = await Promise.all([
      options.includeCookies ? listCookies(collected.document.url, cookieStoreId) : undefined,
      getFrameInventory(target.tabId),
      getPageLifecycle(target.tabId, target.frameId, target.documentId),
    ]);
  } catch (supplementError) {
    const message = supplementError instanceof Error ? supplementError.message : String(supplementError);
    throw new ExtensionError('context_capture_failed', `页面上下文补充数据读取失败：${message}`);
  }
  const authentication = authenticationSignals(collected.authenticationSeed, collected.document, cookies?.map((cookie) => cookie.name) || []);
  const contextWithoutDiff: Omit<PageContext, 'diff'> = {
    captureId,
    capturedAt: Date.now(),
    included: { dom: options.includeDom !== false, storage: options.includeStorage === true, cookies: options.includeCookies === true },
    tab,
    target,
    frames,
    lifecycle,
    authentication,
    document: collected.document,
    cookies,
  };
  return { ...contextWithoutDiff, diff: await contextDiff(contextWithoutDiff) };
}

async function operateRegisteredNode(input: {
  captureId: string; nodeId: string; operation: 'inspect' | PageNodeAction | 'scrollPage';
  draftOnly?: boolean; activeDraft?: boolean; emptyOnly?: boolean; editorSwitch?: boolean
  value?: string; deltaY?: number; feedback?: boolean; observing?: boolean; shared?: SharedDocument; actionId?: string;
  inputOptions?: { native?: boolean; fileBatch?: string; markdownHtml?: string; mode?: 'replace' | 'insert' | 'append' };
  inputPhase?: 'prepare' | 'commit' | 'readback';
  expectedValue?: string;
}) {
  const shared = input.shared;
  const isSharedDocument = () => !shared || (location.href === shared.url
    && Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.grant.v1')) === shared.id);
  if (!isSharedDocument()) {
    return { ok: false as const, code: 'stale_document', message: '页面已变化或停止共享，请重新授权当前页面' };
  }
  if (shared && Reflect.has(globalThis, Symbol.for('com.yaklang.browser.use.picker'))) {
    return { ok: false as const, code: 'selection_in_progress', message: '请等待用户完成元素框选' };
  }
  const rememberTarget = (element: Element) => {
    if (!shared || !input.actionId) return;
    const key = Symbol.for('com.yaklang.browser.use.markers');
    const markers = (Reflect.get(globalThis, key) as Map<string, Element> | undefined) ?? new Map();
    markers.set(input.actionId, element);
    if (markers.size > 16) markers.delete(markers.keys().next().value!);
    Reflect.set(globalThis, key, markers);
  };
  // executeScript serializes this function. Keep the feedback with the resolved
  // element so a selector lookup cannot draw a box around a different node.
  const feedbackKey = Symbol.for('com.yaklang.browser.context.action-feedback.v1');
  const feedbackBoxKey = Symbol.for('com.yaklang.browser.use.feedback-box.v1');
  let feedbackVisible = false;
  let backgroundUrl: string | undefined;
  let dispatchedAt: number | undefined;
  const showFeedback = (element: Element, label: string) => {
    if (!input.feedback || document.hidden) return;
    const previous = Reflect.get(globalThis, feedbackKey);
    if (typeof previous === 'function') previous();

    const floatingHost = document.querySelector('yakit-browser-agent');
    let shadow = floatingHost?.shadowRoot;
    let host: HTMLElement | undefined;
    if (!shadow || getComputedStyle(floatingHost!).display === 'none') {
      host = document.createElement('ytray-browser-feedback');
      host.setAttribute('aria-hidden', 'true');
      host.style.cssText = 'all:initial!important;position:fixed!important;inset:0!important;z-index:2147483647!important;pointer-events:none!important';
      shadow = host.attachShadow({ mode: 'open' });
      document.documentElement.append(host);
    }
    const box = document.createElement('div');
    box.dataset.ytrayActionFeedback = '';
    box.setAttribute('aria-hidden', 'true');
    box.style.cssText = 'position:fixed;z-index:2147483647;pointer-events:none;box-sizing:border-box;border:2px solid #f04452;border-radius:5px;box-shadow:0 0 0 1px #fff9,0 2px 12px #a8122838';
    const caption = document.createElement('span');
    caption.textContent = label;
    caption.style.cssText = 'position:absolute;left:-2px;padding:2px 7px;border-radius:4px;background:#c52335;color:#fff;white-space:nowrap;font:600 11px/16px system-ui,sans-serif;pointer-events:none';
    box.append(caption);
    shadow.append(box);

    const url = location.href;
    const deadline = performance.now() + 2_200;
    let frame = 0;
    let timer = 0;
    const clear = () => {
      cancelAnimationFrame(frame);
      clearTimeout(timer);
      document.removeEventListener('visibilitychange', clear);
      window.removeEventListener('pagehide', clear);
      if (shared && !input.observing) window.removeEventListener('blur', clear);
      box.remove();
      host?.remove();
      if (Reflect.get(globalThis, feedbackKey) === clear) Reflect.deleteProperty(globalThis, feedbackKey);
      if (Reflect.get(globalThis, feedbackBoxKey) === box) Reflect.deleteProperty(globalThis, feedbackBoxKey);
    };
    const draw = () => {
      if (!box.isConnected || !element.isConnected || document.hidden || location.href !== url || performance.now() >= deadline) {
        clear();
        return;
      }
      const rect = element.getBoundingClientRect();
      const left = Math.max(0, rect.left);
      const top = Math.max(0, rect.top);
      const right = Math.min(document.documentElement.clientWidth, rect.right);
      const bottom = Math.min(document.documentElement.clientHeight, rect.bottom);
      box.hidden = right <= left || bottom <= top;
      if (!box.hidden) {
        box.style.left = `${left}px`;
        box.style.top = `${top}px`;
        box.style.width = `${right - left}px`;
        box.style.height = `${bottom - top}px`;
        caption.style.top = top >= 22 ? '-22px' : '0';
      }
      frame = requestAnimationFrame(draw);
    };
    Reflect.set(globalThis, feedbackKey, clear);
    if (shared) Reflect.set(globalThis, feedbackBoxKey, box);
    document.addEventListener('visibilitychange', clear);
    window.addEventListener('pagehide', clear);
    if (shared && !input.observing) window.addEventListener('blur', clear);
    timer = window.setTimeout(clear, 2_200);
    draw();
    feedbackVisible = box.isConnected && !box.hidden;
  };
  const registryKey = Symbol.for('com.yaklang.browser.context.registry.v1');
  const registry = Reflect.get(globalThis, registryKey) as {
    captureId?: string;
    nodes?: Map<string, Element>;
    summaries?: Map<string, PageNodeSummary>;
    fields?: Map<string, (expected?: string) => Element | null | undefined>;
    targets: Map<string, (candidate: Element) => boolean>;
    rowMoved: (element: Element) => boolean;
    selectionKey: (options: HTMLOptionElement[]) => string;
    disabled: (element: Element) => boolean;
    readOnly: (element: Element) => boolean;
    editorText: (element: HTMLElement) => string;
    hasEditorSelection: (editor?: HTMLElement) => boolean
    editorUnchanged: (pending: { ref: WeakRef<HTMLElement>; expected?: string }) => boolean
    sourceLines: (element: HTMLElement) => string | undefined
    matchesValue: (element: Element, expected: string) => boolean;
    placeholderOnly: (element: HTMLElement) => boolean;
    defaultTitle: (field: Element) => boolean
    hasEditorMedia: (element: HTMLElement) => boolean
    recovered?: Map<string, Element>;
  } | undefined;
  if (input.operation === 'scrollPage') {
    window.scrollBy({ top: input.deltaY, behavior: 'instant' });
    rememberTarget(document.documentElement);
    if (input.observing) showFeedback(document.documentElement, '滚动');
    return { ok: true as const, scrollY: window.scrollY, feedbackVisible };
  }
  if (!registry || registry.captureId !== input.captureId) {
    return { ok: false as const, code: 'stale_node', message: '上下文快照已经失效，请重新采集页面上下文' };
  }
  // A confirmed replacement can serve another explicit replace request.
  // Clicks, appends and native input keep the original observation target.
  const replace = input.operation === 'setValue' && !input.inputOptions?.native
    && (!input.inputOptions?.mode || input.inputOptions.mode === 'replace');
  const prior = replace ? registry.recovered?.get(input.nodeId) : undefined;
  const original = prior ?? registry.nodes?.get(input.nodeId);
  const readback = input.inputPhase === 'readback' && input.expectedValue !== undefined;
  let replacement: Element | null | undefined;
  if (shared && original && !original.isConnected && input.operation === 'setValue'
    && (readback || (replace && !input.inputPhase && !prior))) {
    replacement = registry.fields?.get(input.nodeId)?.(input.expectedValue);
    if (replacement === null) {
      return { ok: false as const, code: 'stale_node', message: '输入框尚未重新出现，请核对网页', pendingRemount: true };
    }
  }
  const element = replacement ?? original;
  const summary = registry.summaries?.get(input.nodeId);
  if (!element || !summary || !element.isConnected) {
    return { ok: false as const, code: 'stale_node', message: '页面元素已被替换或移除，请重新采集页面上下文' };
  }
  const currentTarget = () => !shared || (isSharedDocument() && registry === Reflect.get(globalThis, registryKey)
    && registry.targets.get(input.nodeId)?.(element));
  if (!currentTarget()) return { ok: false as const, code: 'stale_node', message: '目标控件已变化，请重新观察' };
  // Inactive tabs may still report visible (e.g. headless Chromium).
  // Feedback eligibility already checks the active tab and window.
  if (shared && (document.hidden || !input.feedback) && !input.inputPhase
    && (input.operation === 'click' || input.operation === 'setValue')
    && registry.rowMoved(element)) {
    return { ok: false as const, code: 'stale_node', message: '列表位置已变化，请等待目标行稳定后重新观察' };
  }
  if (replacement instanceof HTMLInputElement || replacement instanceof HTMLTextAreaElement) {
    (registry.recovered ??= new Map()).set(input.nodeId, replacement);
  }
  const safeAttributes = new Set(['id', 'name', 'type', 'role', 'href', 'action', 'method', 'placeholder', 'autocomplete', 'disabled', 'required', 'checked', 'aria-label', 'aria-labelledby', 'aria-disabled', 'aria-required']);
  const attributes: Record<string, string> = {};
  for (const attribute of Array.from(element.attributes).slice(0, 80)) {
    if (safeAttributes.has(attribute.name)) attributes[attribute.name] = attribute.value.slice(0, 2_048);
  }
  const rect = element.getBoundingClientRect();
  const node = {
    ...summary,
    recovered: Boolean(replacement) || registry.recovered?.has(input.nodeId),
    connected: true,
    attributes,
    ...(rect.width || rect.height ? { bounds: { x: rect.x, y: rect.y, width: rect.width, height: rect.height } } : {}),
  };
  if (input.operation === 'inspect') return { ok: true as const, node };
  const control = element as HTMLInputElement;
  // CSS :focus also depends on the foreground OS window. Check which
  // editor actually owns the document focus, including open shadow roots.
  const ownsFocus = () => {
    let active = document.activeElement
    while (active?.shadowRoot?.activeElement) active = active.shadowRoot.activeElement
    return active === element
  }
  if (input.operation === 'click') {
    const focusEditor = shared && input.draftOnly && element instanceof HTMLElement && element.isContentEditable
      && element.matches('[contenteditable]:is(div,p,body):is(:not([role]),[role="textbox"])')
      && !element.closest('button,a,[role="button"],[role="link"]')
    // Native buttons may submit by default, including through form="...".
    // Recheck after pointer handlers, which can change the visible action
    // without changing its accessible name.
    const blockedDraftSubmit = () => {
      if (!shared || !input.draftOnly) return false;
      const control = element.closest('button,input') ?? element.closest('label')?.control;
      if (!(control instanceof HTMLButtonElement || control instanceof HTMLInputElement)) return false;
      if (control.type === 'reset') return true;
      if (control.type !== 'submit' && control.type !== 'image') return false;
      if (control instanceof HTMLButtonElement && !control.form && !control.hasAttribute('type')
        && !control.hasAttribute('form')) return false;
      const names = [node.accessibleName, control.getAttribute('aria-label'), control.title,
        control instanceof HTMLButtonElement ? control.textContent : control.type === 'image' ? control.alt : control.value]
        .map(name => (name || '').replace(/\s+/g, ' ').trim()).filter(Boolean);
      return !names.length || names.some(name =>
        !/^(?:save (?:as (?:a )?draft|draft|to drafts)|(?:保存|暂存|暫存|存)(?:为|為|入|至|到)?草稿(?:箱)?)$/i.test(name));
    };
    if (shared && input.draftOnly) {
      const candidate = element.closest('button,a,[role="button"],[role="link"],input[type="submit"]') ?? element;
      const labels = [focusEditor ? '' : node.accessibleName, focusEditor ? '' : candidate.textContent, candidate.getAttribute('title'),
        candidate.getAttribute('aria-label'), candidate instanceof HTMLInputElement ? candidate.value : ''];
      if (candidate.matches('a,button,[role="link"],[role="button"],input[type="button"],input[type="submit"]')
        && !labels.some(label => {
          const name = label?.trim().toLowerCase()
          return name && name !== 'link' && name !== 'button' && name !== candidate.localName
        })) {
        return { ok: false as const, code: 'draft_only', message: '控件没有明确名称，未点击。请用目标名称查询工具提示，不要试点无名控件。' }
      }
      if (labels.some(label => /^(撤[销消銷]|重做|undo|redo)(?:$|[\s(（])/i.test(label?.trim() || ''))) {
        return { ok: false as const, code: 'draft_only', message: '仅保存草稿，已阻止撤销或重做。请回读当前稿件。' }
      }
      // An edit link on an active document can target an older record,
      // even when there is only one such link. A dialog can instead offer
      // to dismiss a prompt and stay in the current editor.
      if (input.activeDraft && candidate.matches('a,[role="link"]') && !candidate.closest('dialog,[role="dialog"]')
        && labels.some(label => /^(?:(?:继续|恢复|重新)?编辑(?:草稿|文档|文章)?|(?:continue|resume) editing|(?:resume|edit) (?:draft|document))$/i.test(label?.trim() || ''))) {
        return { ok: false as const, code: 'draft_only', message: '当前编辑页已有新输入，编辑链接可能指向其他记录。未点击。请从独立列表按记录标识核对本次保存结果，不要按同名标题猜测。' }
      }
      // A query for the back link can omit the editor. Check the live
      // source before a navigation that could discard an unsaved document.
      if (labels.some(label => /^(返回|退出编辑器|离开编辑器|back|leave editor|exit editor)$/i.test(label?.trim() || ''))
        && !candidate.closest('dialog,[role="dialog"]')
        && Array.from(document.querySelectorAll<HTMLElement>('pre[contenteditable]')).some(editor =>
          editor.isContentEditable && editor.getClientRects().length && !editor.closest('[inert],[aria-hidden="true"]')
          && (registry.editorText(editor).trim() || registry.hasEditorMedia(editor)))) {
        return { ok: false as const, code: 'draft_only', message: '源码编辑器有内容，已保留当前页。请在同一实例另开已核实的入口。' }
      }
      if (blockedDraftSubmit()) {
        return { ok: false as const, code: 'draft_only', message: '仅保存草稿，未点击用途不明确的表单提交或重置控件。' };
      }
      if (labels.some((label) => /发布|发表|提交|删除|清空|丢弃|覆盖草稿|publish|submit|discard|delete/i.test((label || '').replace(/\s/g, '')))) {
        return { ok: false as const, code: 'draft_only', message: '仅保存草稿，已阻止发布或破坏性操作' };
      }
    }
    const isClickable = () => {
      const style = getComputedStyle(element);
      return element.getClientRects().length > 0 && style.display !== 'none' && style.visibility !== 'hidden'
        && style.opacity !== '0' && style.pointerEvents !== 'none' && !control.disabled
        && (shared ? !registry.disabled(element) : element.getAttribute('aria-disabled') !== 'true');
    };
    if (!isClickable()) {
      return { ok: false as const, code: 'node_not_actionable', message: '页面元素当前不可点击' };
    }
    const click = (element as HTMLElement).click;
    if (typeof click !== 'function') return { ok: false as const, code: 'node_not_actionable', message: '页面元素不支持原生 click 操作' };
    if (shared) element.scrollIntoView({ behavior: 'instant', block: 'nearest', inline: 'nearest' });
    showFeedback(element, '点击');
    if (shared) {
      // Feedback is optional. A tab switch must not cancel an authorized click.
      if (feedbackVisible && input.observing) await new Promise<void>((resolve) => setTimeout(resolve, 180));
      if (!currentTarget() || blockedDraftSubmit()) return { ok: false as const, code: 'stale_node', message: '目标已变化，请重新观察后操作' };
      if (!isClickable()) return { ok: false as const, code: 'node_not_actionable', message: '页面元素当前不可点击' };
      const bounds = element.getBoundingClientRect();
      const left = Math.max(0, bounds.left);
      const right = Math.min(innerWidth, bounds.right);
      const top = Math.max(0, bounds.top);
      const bottom = Math.min(innerHeight, bounds.bottom);
      const x = (left + right) / 2;
      const y = (top + bottom) / 2;
      const receivesPoint = (target: Element, x: number, y: number) => {
        let hit = target.ownerDocument.elementFromPoint(x, y);
        while (hit?.shadowRoot) {
          const child = hit.shadowRoot.elementFromPoint(x, y);
          if (!child || child === hit) break;
          hit = child;
        }
        while (hit) {
          if (hit === target) return true;
          const root = hit.getRootNode();
          hit = hit.assignedSlot ?? hit.parentElement ?? ('host' in root ? (root as ShadowRoot).host : null);
        }
        return false;
      };
      const targetReceivesClick = () => {
        if (right <= left || bottom <= top || !receivesPoint(element, x, y)) return false;
        let frameWindow: Window = window;
        let clientX = x;
        let clientY = y;
        while (frameWindow !== frameWindow.top) {
          const frame = frameWindow.frameElement as HTMLElement | null;
          if (!frame?.offsetWidth || !frame.offsetHeight) return false;
          const rect = frame.getBoundingClientRect();
          clientX = rect.left + (frame.clientLeft + clientX) * rect.width / frame.offsetWidth;
          clientY = rect.top + (frame.clientTop + clientY) * rect.height / frame.offsetHeight;
          if (!receivesPoint(frame, clientX, clientY)) return false;
          frameWindow = frameWindow.parent;
        }
        return true;
      };
      if (!targetReceivesClick()) {
        const outside = right <= left || bottom <= top
        const hit = outside ? null : document.elementFromPoint(x, y)
        // A nearest scroll can put a control underneath a fixed edge bar.
        // Move only the viewport. The next preflight must revalidate both
        // the original node and the hit point before any click is dispatched.
        if (hit && !hit.closest('dialog,[role="dialog"],[aria-modal="true"]')) {
          for (let cover: Element | null = hit; cover; cover = cover.parentElement) {
            if (cover.contains(element)) break
            const position = getComputedStyle(cover).position
            if (position !== 'fixed' && position !== 'sticky') continue
            const bar = cover.getBoundingClientRect()
            if (bar.height < innerHeight / 2 && (bar.top <= 0 || bar.bottom >= innerHeight)) {
              element.scrollIntoView({ behavior: 'instant', block: 'center', inline: 'nearest' })
            }
            break
          }
        }
        const reason = outside ? '目标超出可见区域' : '命中 ' + (hit?.localName || '未知元素') + '，目标可能被遮挡'
        const rect = [bounds.left, bounds.top, bounds.width, bounds.height].map(Math.round).join(',')
        return { ok: false as const, code: 'node_obscured', message: reason + '。目标位置和尺寸（像素）' + rect + '。请重新观察，勿穿透点击' }
      }
      rememberTarget(element);
      // Draft prose can mention publishing. Focusing the editor must not
      // dispatch a click to an embedded link, button or upload widget.
      if (focusEditor && element instanceof HTMLElement) {
        element.focus({ preventScroll: true })
        if (!ownsFocus()) return { ok: false as const, code: 'node_not_actionable', message: '正文未获得焦点' }
        return { ok: true as const, node, feedbackVisible, dispatchedAt: Date.now() }
      }
      // Editor switches and JS-only edit links may open a new window. A synthetic click does
      // not carry user activation. Return the hit-tested point before dispatch.
      const editLink = element.matches('a:not([href])')
        && /^(编辑(草稿|文章)?|edit( draft)?)$/i.test(element.textContent?.trim() || '')
      const draftList = input.draftOnly && element.matches('a:not([href])')
        && /^(更多草稿|草稿箱|more drafts|all drafts|drafts)$/i.test(element.textContent?.trim() || '')
      if (window === window.top && input.actionId && (editLink || draftList || input.editorSwitch)) {
        if (input.draftOnly && document.hidden) {
          return { ok: false as const, code: 'page_hidden', message: '目标标签在后台，未点击。先选中此页并重新观察目标控件' }
        }
        // Hit testing can succeed before Chromium delivers pointer events to
        // a new tab. Reuse the bounded preflight retry, never replay a press.
        if (!document.hidden && !performance.getEntriesByType('paint').length) {
          return { ok: false as const, code: 'node_not_actionable', message: '页面尚未完成首次绘制，未点击。请重新观察' }
        }
        return { ok: true as const, node, feedbackVisible, draftList, nativePoint: { x, y } };
      }
      if (input.inputPhase === 'prepare') return { ok: false as const, code: 'stale_node', message: '编辑链接已变化' };
      const pointer = {
        bubbles: true, cancelable: true, composed: true, button: 0,
        clientX: x, clientY: y,
        pointerType: 'mouse', pointerId: 1, isPrimary: true,
      };
      // A synchronous handler can recycle this very node. Once down has fired,
      // never enter the pre-dispatch retry path or activate the new target.
      const canContinue = () => currentTarget() && !blockedDraftSubmit() && isClickable() && targetReceivesClick();
      const interrupted = { ok: false as const, code: 'action_unconfirmed', message: '按下后目标已变化，请核对结果，不要重复点击' };
      dispatchedAt = Date.now();
      const mouseEvents = element.dispatchEvent(new PointerEvent('pointerdown', { ...pointer, buttons: 1 }));
      if (!canContinue()) return interrupted;
      if (mouseEvents) {
        element.dispatchEvent(new MouseEvent('mousedown', { ...pointer, buttons: 1 }));
        if (!canContinue()) return interrupted;
      }
      element.dispatchEvent(new PointerEvent('pointerup', pointer));
      if (!canContinue()) return interrupted;
      if (mouseEvents) {
        element.dispatchEvent(new MouseEvent('mouseup', pointer));
        if (!canContinue()) return interrupted;
      }
      const anchor = element.closest('a[href]');
      const target = anchor?.getAttribute('target') ?? document.querySelector('base[target]')?.getAttribute('target');
      if (anchor instanceof HTMLAnchorElement && target?.toLowerCase() === '_blank' && !anchor.hasAttribute('download')) {
        // An Event runs click handlers and honors preventDefault without activating the link's
        // built-in foreground navigation. The extension opens the destination in the background.
        if (element.dispatchEvent(new Event('click', { bubbles: true, cancelable: true, composed: true }))) {
          if (!currentTarget() || !isClickable() || element.closest('a[href]') !== anchor) return interrupted;
          backgroundUrl = anchor.href;
        }
      } else if (input.draftOnly && element.matches('button,[role="button"]')
        && /^(?:(?:选择|上传)(?:图片|文件)|(?:从)?本地上传|(?:choose|select|upload) (?:files?|images?)|local upload)$/i.test(summary.accessibleName?.trim() || '')) {
        // Only associate the input synchronously activated by this exact button.
        // A nearby hidden field, a detached chooser or multiple targets do not qualify.
        const key = Symbol.for('com.yaklang.browser.use.file-trigger')
        Reflect.deleteProperty(globalThis, key)
        const inputs = new Set<HTMLInputElement>()
        const record = (event: Event) => {
          const field = event.composedPath()[0]
          if (field instanceof HTMLInputElement && field.type === 'file' && field.isConnected) {
            inputs.add(field)
            event.preventDefault()
          }
        }
        // Some upload buttons place a transparent file input over the label.
        // Use the same hit-tested point as a pointer click, never a nearby input.
        const fileAtPoint = () => {
          const fields = element.querySelectorAll('input[type="file"]')
          const field = fields[0]
          return fields.length === 1 && field instanceof HTMLInputElement && receivesPoint(field, x, y) ? field : undefined
        }
        const overlay = fileAtPoint()
        window.addEventListener('click', record, true)
        try { click.call(overlay ?? element) } finally { window.removeEventListener('click', record, true) }
        if (inputs.size === 1 && currentTarget() && isClickable()) {
          const [field] = inputs
          const { parentElement, form, accept, multiple } = field
          const matchesTrigger = registry.targets.get(input.nodeId)
          const valid = () => isSharedDocument() && matchesTrigger?.(element) && field.isConnected
            && (!overlay || (field === overlay && targetReceivesClick() && fileAtPoint() === field))
            && field.ownerDocument === document && field.parentElement === parentElement && field.form === form
            && field.type === 'file' && field.accept === accept && field.multiple === multiple && !field.webkitdirectory
            && !field.matches(':disabled') && !field.closest('[inert]')
          if (valid()) Reflect.set(globalThis, key, { button: element, field, valid })
        }
      } else {
        click.call(element);
      }
    } else {
      globalThis.setTimeout(() => {
        if (element.isConnected && isSharedDocument()) click.call(element);
      }, 0);
    }
  } else if (input.operation === 'focus') {
    if (!(element instanceof HTMLElement)) return { ok: false as const, code: 'node_not_actionable', message: '页面元素不支持聚焦' };
    element.focus({ preventScroll: true });
    showFeedback(element, '聚焦');
  } else if (input.operation === 'scroll') {
    element.scrollIntoView({ behavior: shared ? 'instant' : 'smooth', block: 'center', inline: 'nearest' });
    showFeedback(element, '滚动到元素');
    rememberTarget(element);
  } else if (input.operation === 'setValue') {
    if (typeof input.value !== 'string') return { ok: false as const, code: 'invalid_node_action', message: 'setValue 缺少 value' };
    const writable = () => !registry.readOnly(element) && !registry.disabled(element)
      && element.getClientRects().length > 0 && getComputedStyle(element).visibility === 'visible';
    if (shared && !writable()) {
      return { ok: false as const, code: 'node_not_actionable', message: '页面元素当前不可编辑' };
    }
    const textControl = element instanceof HTMLInputElement || element instanceof HTMLTextAreaElement;
    const richText = element instanceof HTMLElement && element.isContentEditable;
    if (shared && richText && !summary.editable) {
      return { ok: false as const, code: 'node_not_actionable', message: '目标不是独立编辑区，请选择正文输入框' }
    }
    if (shared && input.emptyOnly && (!input.inputPhase || input.inputPhase === 'prepare')
      && ((textControl && element.value.trim() && !registry.defaultTitle(element)) || (richText && ((element.textContent?.trim() && !registry.placeholderOnly(element))
        || registry.hasEditorMedia(element))))) {
      return { ok: false as const, code: 'editor_not_empty', message: '新建稿件的字段已有内容，未覆盖。请确认独立空白页或继续其他平台。' };
    }
    if (shared && input.inputOptions?.mode === 'append' && (!input.inputPhase || input.inputPhase === 'prepare')) {
      const selected = richText ? registry.hasEditorSelection(element)
        : textControl && element.selectionStart !== element.selectionEnd
      if (selected) {
        return { ok: false as const, code: 'editor_selection', message: '正文仍有选区，未追加。请只读核对原文，不要输入字符来移动光标。' }
      }
      const pending = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.pending-editor'))
      if (pending?.grant === shared.id && pending.ref.deref() === element && !registry.editorUnchanged(pending)) {
        return { ok: false as const, code: 'editor_changed', message: '正文与上次输入结果不一致，未追加。请只读核对原文。' }
      }
    }
    // File grants may rotate. Keep a pending edit bound to its document.
    const trackInput = (expected?: string, placeholder?: HTMLParagraphElement) => {
      const batch = input.inputOptions?.fileBatch
      if ((!batch && !input.draftOnly) || !shared || !richText) return
      const key = Symbol.for('com.yaklang.browser.use.pending-editor')
      clearTimeout(Reflect.get(globalThis, key)?.timer)
      const timer = setTimeout(() => Reflect.deleteProperty(globalThis, key), 600_000)
      Reflect.set(globalThis, key, { grant: shared.id, ref: new WeakRef(element), expected, timer,
        placeholder: placeholder && new WeakRef(placeholder) })
    }
    // Let the editor parse a formatted paste. Never assign its innerHTML,
    // edit a nonempty selection, or retry as plain text after dispatch.
    if (input.inputOptions?.markdownHtml) {
      if (!shared || !richText || element.localName === 'pre' || element.contentEditable === 'plaintext-only') {
        return { ok: false as const, code: 'node_not_actionable', message: '仅限支持格式粘贴的富文本正文，源码编辑器请直接输入原文' }
      }
      element.focus({ preventScroll: true })
      const selection = window.getSelection()
      if (!selection || !ownsFocus() || !currentTarget() || !writable() || !isSharedDocument()) {
        return { ok: false as const, code: 'stale_node', message: '正文已变化，未粘贴' }
      }
      const append = input.inputOptions.mode === 'append'
      if (!append && ((element.textContent?.trim() && !registry.placeholderOnly(element)) || registry.hasEditorMedia(element))) {
        return { ok: false as const, code: 'editor_not_empty', message: '整段粘贴需要空白正文，已保留原内容' }
      }
      const range = document.createRange()
      range.selectNodeContents(element)
      // An empty paragraph (even <p><br></p>) is a non-collapsed range.
      // Editors may mirror that selection into the newly pasted content.
      const block = append ? element.lastElementChild : element.firstElementChild
      const emptyBlock = block instanceof HTMLElement && block.isContentEditable && block.matches('p,div')
        && (!append || (!block.textContent && !registry.hasEditorMedia(block)))
      if (emptyBlock) range.selectNodeContents(block)
      range.collapse(!append || emptyBlock)
      const before = element.textContent
      selection.removeAllRanges()
      selection.addRange(range)
      // Some rich editors mirror the native selection asynchronously.
      await new Promise<void>(resolve => setTimeout(resolve, 45))
      if (!currentTarget() || !writable() || !isSharedDocument() || !ownsFocus() || before !== element.textContent
        || !selection.rangeCount || !element.contains(selection.getRangeAt(0).commonAncestorContainer)
        || !selection.isCollapsed || (!append && registry.hasEditorMedia(element))) {
        return { ok: false as const, code: 'stale_node', message: '选区或正文已变化，未粘贴' }
      }
      const insertAfter = append ? (emptyBlock ? block.previousSibling : element.lastChild) : null
      // Markdown drops the separator after the final paragraph. An editable
      // document (e.g. a same-origin frame) needs a real block for the next image.
      const separate = input.draftOnly && element === document.body && input.value.endsWith('\n')
      const blankLine = separate && /(?:\r?\n){2}$/.test(input.value)
      const markdownHtml = input.inputOptions.markdownHtml
      const source = input.value
      const html = markdownHtml + '<p><br></p>'.repeat(blankLine ? 2 : separate ? 1 : 0)
      const data = new DataTransfer()
      // Real rich clipboards carry both representations in the same event.
      // Derive plain text from the safe rendering, without exposing Markdown
      // syntax or dispatching a second paste if the editor declines.
      const renderedText = new DOMParser().parseFromString(markdownHtml, 'text/html')
      for (const br of renderedText.querySelectorAll('br')) {
        // MarkdownIt already emits a newline after a hard break.
        br.replaceWith(br.nextSibling?.nodeValue?.startsWith('\n') ? '' : '\n')
      }
      // textContent skips list markers. Flatten innermost lists first so
      // continuation lines of nested items keep their indentation.
      for (const list of Array.from(renderedText.querySelectorAll('ol,ul')).reverse()) {
        const lines = Array.from(list.children, (item, index) => {
          const marker = list instanceof HTMLOListElement ? (list.start + index) + '. ' : '- '
          return marker + (item.textContent ?? '').replace(/^\n|\n$/g, '').replaceAll('\n', '\n  ')
        })
        list.textContent = lines.join('\n')
      }
      const plain = Array.from(renderedText.body.children, block => block.textContent).join('\n\n')
      data.setData('text/plain', plain + (source.match(/(?:\r?\n)+$/)?.[0] ?? ''))
      data.setData('text/html', html)
      trackInput()
      // Wait for the first content update, even when the paste handler
      // schedules more than one microtask. A later selection alone is not
      // evidence of a paste. Never touch it or a user's intervening input.
      const stop = new AbortController()
      const interrupt = () => stop.abort()
      for (const action of ['keydown', 'pointerdown', 'beforeinput', 'focusout', 'visibilitychange']) {
        element.ownerDocument.addEventListener(action, interrupt, { capture: true, signal: stop.signal })
      }
      let updated = false
      try {
        const consumed = !element.dispatchEvent(new ClipboardEvent('paste', { bubbles: true, cancelable: true, clipboardData: data }))
        if (!consumed) return { ok: false as const, code: 'action_unconfirmed', message: '编辑器未确认格式粘贴，请回读现状，不要重发或降为纯文字' }
        // An editor may remove its placeholder in a separate render. An
        // empty block is not the pasted text and cannot establish a caret.
        const contentUpdated = () => element.textContent !== before
          && (append || (!!element.textContent?.trim() && !registry.placeholderOnly(element)))
        if (!contentUpdated() && !stop.signal.aborted) {
          await new Promise<void>(resolve => {
            const changes = new MutationObserver(() => {
              if (contentUpdated()) finish()
            })
            const finish = () => {
              clearTimeout(timer)
              changes.disconnect()
              resolve()
            }
            const timer = setTimeout(finish, 100)
            stop.signal.addEventListener('abort', finish, { once: true })
            changes.observe(element, { childList: true, characterData: true, subtree: true })
          })
        } else {
          await Promise.resolve()
        }
        // A view may restore the selection after laying out the new blocks.
        // Observe that render while the user-input and focus guards still apply.
        // In a hidden tab the browser can batch the editor's timer just
        // after ours. If the caret is still collapsed, let that batch finish
        // before checking the range. User input aborts both waits.
        if (input.draftOnly && contentUpdated() && !stop.signal.aborted) {
          await new Promise<void>(resolve => {
            const afterLayout = () => {
              clearTimeout(timer)
              cancelAnimationFrame(frame)
              // An editor can select the pasted paragraph from a later timer
              // even in a visible tab. Wait only for the trailing empty block.
              const last = element.lastElementChild
              const trailing = element !== document.body && last instanceof HTMLElement && last.matches('p,div') && !last.textContent
                && !registry.hasEditorMedia(last)
              if (selection.isCollapsed && (document.hidden || trailing)) {
                timer = setTimeout(finish, document.hidden ? 90 : 500)
              } else finish()
            }
            let timer = setTimeout(afterLayout, 90)
            let frame = requestAnimationFrame(() => { frame = requestAnimationFrame(afterLayout) })
            function finish() {
              clearTimeout(timer)
              cancelAnimationFrame(frame)
              resolve()
            }
            stop.signal.addEventListener('abort', finish, { once: true })
          })
        }
        updated = !stop.signal.aborted
      } finally {
        stop.abort()
      }
      if (updated && currentTarget() && isSharedDocument() && element.textContent !== before && element.textContent?.trim()) {
        let placeholder: HTMLParagraphElement | undefined
        if (ownsFocus() && selection.rangeCount === 1 && !selection.isCollapsed) {
          const ownRange = selection.getRangeAt(0) === range && element.contains(range.commonAncestorContainer)
          // An editor can represent the final line breaks as empty paragraphs
          // with no text nodes. Never trim spaces, inner breaks or the selection.
          const end = selection.focusNode
          const text = element.textContent
          // The editor may select the complete rendered Markdown, including
          // multiple blocks. Match the exact initial or post-image boundary.
          const selectedPaste = () => {
            if (!(end instanceof Text) || !element.contains(end) || selection.focusOffset !== end.length) return false
            const start = selection.anchorNode
            if (append) {
              // A range may begin at the first new paragraph's offset zero
              // instead of the equivalent offset in the editor root.
              if (!insertAfter || insertAfter.parentNode !== element) return false
              if (start === element) {
                if (!selection.anchorOffset || element.childNodes[selection.anchorOffset - 1] !== insertAfter) return false
              } else {
                // A single plain paragraph may be selected from its text node
                // instead of its block. Require the exact same insertion boundary.
                const first = start === end && end.parentElement instanceof HTMLParagraphElement
                  && end.parentElement.childNodes.length === 1 ? end.parentElement : start
                if (!(first instanceof HTMLElement) || selection.anchorOffset !== 0 || first.previousSibling !== insertAfter) return false
              }
            } else if (start !== element || selection.anchorOffset !== 0 || registry.hasEditorMedia(element)) return false
            const selected = selection.getRangeAt(0)
            const suffix = selected.toString()
            if (!suffix.trim() || text !== (append ? before : '') + suffix
              || selected.cloneContents().querySelector('img,video,figure,iframe,[contenteditable="false"]')) return false
            if (!append) {
              if (source.startsWith(text) && /^[\r\n]*$/.test(source.slice(text.length))
                && selection.toString() === text) return true
              // Only extend matching to complete, protected multi-block pastes.
              // Markdown can silently discard trailing whitespace.
              if (!input.draftOnly || /[ \t](?:\r?\n|$)/.test(source)) return false
            }
            const rendered = new DOMParser().parseFromString(markdownHtml, 'text/html')
            if (!append && rendered.body.childElementCount < 2) return false
            // Block editors may preserve the renderer's newlines inside lists
            // and quotes or discard them. Never trim text inside a paragraph.
            if (rendered.body.textContent === suffix
              || Array.from(rendered.body.children, child => child.textContent).join('') === suffix) return true
            for (const container of rendered.querySelectorAll('body,ol,ul,blockquote')) {
              for (const child of Array.from(container.childNodes)) {
                if (child.nodeType === Node.TEXT_NODE && child.nodeValue === '\n') child.remove()
              }
            }
            return rendered.body.textContent === suffix
          }
          const matchesPaste = selectedPaste()
          if (ownRange || matchesPaste) selection.collapseToEnd()
          // Some block editors leave a final empty paragraph but select only
          // the pasted text. Inserting at the text end puts the gap after the
          // image. Follow only the exact paste into its adjacent empty block.
          const tail = element.lastChild
          // A block editor can supply its own separator even when the
          // clipboard text has no final newline. Never create another block.
          if (matchesPaste && input.draftOnly && element !== document.body
            && tail instanceof HTMLParagraphElement
            && tail.isContentEditable && !tail.hasAttributes() && tail.childNodes.length === 1
            && tail.firstChild instanceof HTMLBRElement && tail.previousSibling?.contains(end)
            && selection.focusNode === end && selection.isCollapsed) {
            selection.collapse(tail, 0)
            // Retain an explicitly requested blank line. Only a newly created
            // empty block after this exact paste can be a replaceable slot.
            if (tail !== block && !/(?:\r?\n){2}$/.test(source)) placeholder = tail
          }
        }
        if (separate && ownsFocus() && selection.isCollapsed && element.contains(selection.focusNode)) {
          const last = element.lastElementChild
          const spacer = (p?: Element | null): p is HTMLParagraphElement => p instanceof HTMLParagraphElement
            && p.isContentEditable && !p.hasAttributes() && p.childNodes.length === 1 && p.firstChild instanceof HTMLBRElement
          const previous = last?.previousElementSibling
          const textBlock = blankLine && spacer(previous) ? previous.previousElementSibling : previous
          if (spacer(last) && textBlock?.contains(selection.focusNode) && selection.focusNode instanceof Text
            && selection.focusOffset === selection.focusNode.length && !selection.focusNode.nextSibling) {
            selection.collapse(last, 0)
          }
        }
        trackInput(registry.editorText(element), placeholder)
      }
      showFeedback(element, '粘贴')
      return { ok: true as const, node, feedbackVisible, formattedPaste: true as const, dispatchedAt: Date.now() }
    }
    const inputError = () => ({ ok: false as const, code: 'input_rejected', message: '网页未保留所填内容，或字段校验未通过' });
    if (input.inputPhase === 'commit') {
      if (textControl) element.blur();
      return { ok: true as const, node, feedbackVisible };
    }
    if (input.inputPhase === 'readback') {
      if (input.expectedValue === undefined) return inputError()
      if (!registry.matchesValue(element, input.expectedValue)) {
        if (richText && element.localName === 'pre' && element.getAttribute('aria-invalid') !== 'true') {
          const expected = input.expectedValue.replace(/\r\n?/g, '\n')
          const actual = registry.editorText(element).replace(/\r\n?/g, '\n')
          if (actual && actual !== expected && actual.replace(/\n+$/, '') === expected.replace(/\n+$/, '')) {
            return { ok: false as const, code: 'action_unconfirmed', message: '源码已出现，但末尾换行与输入不符。请核对空行和光标位置，不要重发或接着传图' }
          }
        }
        return inputError()
      }
      if (richText && element.localName === 'pre') trackInput(input.expectedValue)
      // A rich editor can restore a stale caret after processing multiline
      // input. Keep the next insertion after the appended paragraph. Never
      // steal focus, override a selection, or move a caret in another editor.
      const blankSourceLine = richText && element.localName === 'pre' && input.inputOptions?.mode !== 'insert'
        && element.lastChild instanceof HTMLDivElement && !element.lastChild.hasAttributes()
        && element.lastChild.childNodes.length === 1 && element.lastChild.firstChild instanceof HTMLBRElement
        && input.expectedValue.endsWith('\n')
      const highlightedEnd = richText && element.localName === 'pre' && input.inputOptions?.mode !== 'insert'
        && element.lastChild instanceof HTMLBRElement && input.expectedValue.endsWith('\n')
        && registry.sourceLines(element) !== undefined
      if (richText && (input.inputOptions?.mode === 'append' || blankSourceLine || highlightedEnd)
        && (element.getRootNode() as Document | ShadowRoot).activeElement === element) {
        const selection = window.getSelection();
        const last = element.lastChild;
        if (highlightedEnd && selection?.isCollapsed && selection.anchorNode && element.contains(selection.anchorNode)) {
          let end = last?.previousSibling
          while (end?.lastChild) end = end.lastChild
          if (end instanceof Text && end.data.endsWith('\n')) selection.collapse(end, end.length)
        } else if (last instanceof HTMLElement && (blankSourceLine || last.localName === 'p' || (element.matches('.ProseMirror')
          && last.localName === 'div' && !last.querySelector('p,div,ul,ol,table,img,video,figure,iframe')))
          && last.isContentEditable && selection?.isCollapsed
          && selection.anchorNode && element.contains(selection.anchorNode)) {
          const offset = last.lastChild instanceof HTMLBRElement ? last.childNodes.length - 1 : last.childNodes.length;
          selection.collapse(last, offset);
        }
      }
      showFeedback(element, '输入');
      rememberTarget(element);
      const rangeValue = element instanceof HTMLInputElement && element.type === 'range' ? element.value : undefined;
      return { ok: true as const, node, feedbackVisible, rangeValue };
    }
    const composing = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.composing'));
    if (shared && composing instanceof Element && (element.contains(composing) || composing.contains(element))) {
      return { ok: false as const, code: 'input_composition_active', message: '该字段正在使用输入法组字，请等待用户完成输入' };
    }
    if (textControl && element instanceof HTMLInputElement && element.type === 'file') {
      return { ok: false as const, code: 'node_not_actionable', message: '不能通过 setValue 写入文件输入框' };
    }
    let value = element instanceof HTMLTextAreaElement ? input.value.replace(/\r\n?/g, '\n') : input.value;
    let applySelection: (() => boolean) | undefined;
    let expectedSelection: string | undefined;
    if (input.inputOptions && element instanceof HTMLSelectElement) {
      const labels = element.multiple ? value.split(/\r\n?|\n/).map((line) => line.trim()) : [value];
      const wanted = new Set(labels);
      const unavailable = { ok: false as const, code: 'option_unavailable', message: '请使用可用的选项名称，多选时每行一个' };
      const ambiguous = { ok: false as const, code: 'ambiguous_option', message: '存在重复的选项、名称或值，未修改选择' };
      if (element.multiple && wanted.has('')) return unavailable;
      if (wanted.size !== labels.length) return ambiguous;
      const resolve = () => {
        const options = Array.from(element.options);
        const selected = new Set<HTMLOptionElement>();
        const found = new Set<string>();
        const values = new Set<string>();
        const duplicates = new Set<string>();
        for (const option of options) {
          const label = option.label.trim().replace(/\s+/g, ' ');
          const match = wanted.has(label) || (!element.multiple && wanted.has(option.value));
          if (match || (element.multiple && option.selected)) {
            if (option.matches(':disabled') || option.closest('[hidden]')) return unavailable;
          }
          if (values.has(option.value)) duplicates.add(option.value);
          values.add(option.value);
          if (!match) continue;
          if (found.has(label) || (!element.multiple && selected.size)) return ambiguous;
          found.add(label);
          selected.add(option);
        }
        if (selected.size !== wanted.size) return unavailable;
        if ([...selected].some((option) => duplicates.has(option.value))) return ambiguous;
        return { ok: true as const, options, selected };
      };
      const initial = resolve();
      if (!initial.ok) return initial;
      expectedSelection = registry.selectionKey([...initial.selected]);
      if (!element.multiple) value = [...initial.selected][0].value;
      // beforeinput can replace, duplicate, relabel or disable choices.
      // Revalidate the complete request before changing any selection.
      applySelection = () => {
        const next = resolve();
        if (!next.ok || [...next.selected].some((option) => !initial.selected.has(option))
          || registry.selectionKey([...next.selected]) !== expectedSelection) return false;
        for (const option of next.options) option.selected = next.selected.has(option);
        return true;
      };
    }
    if (shared && element instanceof HTMLInputElement && element.type === 'range') {
      // Let Chromium check the step base and rounding without touching the live control.
      const probe = element.cloneNode() as HTMLInputElement;
      probe.value = value;
      if (!/^-?(?:\d+|\d*\.\d+)(?:[eE][+-]?\d+)?$/.test(value) || probe.valueAsNumber !== Number(value)) {
        return { ok: false as const, code: 'invalid_range_value', message: '请根据滑块的范围和步长选择有效数值' };
      }
      value = probe.value;
    }
    if (input.inputOptions && (richText || input.inputOptions.native || input.inputOptions.mode === 'insert' || input.inputOptions.mode === 'append')) {
      if (!richText && (!textControl || element.selectionStart === null)) {
        return { ok: false as const, code: 'native_input_unavailable', message: '该控件不支持原生文本编辑，请使用普通表单输入' };
      }
      if (input.inputPhase !== 'prepare') return { ok: true as const, node, nativeInput: true as const, feedbackVisible };
      if (!(element instanceof HTMLElement)) return inputError();
      element.focus({ preventScroll: true });
      let active = document.activeElement;
      while (active?.shadowRoot?.activeElement) active = active.shadowRoot.activeElement;
      if (active !== element || !currentTarget() || !writable()) {
        return { ok: false as const, code: 'stale_document', message: '目标输入框已变化，请重新观察' };
      }

      let expected = value;
      if (textControl) {
        if (input.inputOptions.mode === 'append') {
          element.setSelectionRange(element.value.length, element.value.length);
          expected = element.value + value;
        } else if (input.inputOptions.mode === 'insert') {
          expected = element.value.slice(0, element.selectionStart!) + value + element.value.slice(element.selectionEnd!);
        } else {
          element.select();
        }
        if (element.maxLength >= 0 && expected.length > element.maxLength) return inputError();
      } else {
        const selection = window.getSelection();
        if (!selection) return inputError();
        const caret = selection.rangeCount ? selection.getRangeAt(0) : undefined;
        // A range selected for a local correction must not cause a subsequent
        // whole-editor write to discard the rest of a mixed-media document.
        if (input.inputOptions.mode === 'replace' && caret && !caret.collapsed
          && element.contains(caret.commonAncestorContainer) && element.querySelector('img,video,figure')) {
          const all = document.createRange();
          all.selectNodeContents(element);
          if (caret.compareBoundaryPoints(Range.START_TO_START, all) !== 0
            || caret.compareBoundaryPoints(Range.END_TO_END, all) !== 0) {
            return { ok: false as const, code: 'partial_selection',
              message: '图文编辑器只选中了部分内容。replace 会覆盖整篇文章，已停止。局部替换请确认选区后使用 insert。' };
          }
        }
        if (input.inputOptions.mode === 'insert' && caret && element.contains(caret.commonAncestorContainer)) {
          const prefix = document.createRange();
          prefix.selectNodeContents(element);
          prefix.setEnd(caret.startContainer, caret.startOffset);
          const suffix = document.createRange();
          suffix.selectNodeContents(element);
          suffix.setStart(caret.endContainer, caret.endOffset);
          // Rendered selection text, unlike Range.toString(), retains line breaks.
          const readRange = (range: Range) => {
            selection.removeAllRanges();
            selection.addRange(range);
            return selection.toString();
          };
          expected = readRange(prefix) + value + readRange(suffix);
          selection.removeAllRanges();
          selection.addRange(caret);
        } else {
          selection.selectAllChildren(element);
          if (input.inputOptions.mode !== 'replace') {
            selection.collapseToEnd();
            expected = (element.textContent ? registry.editorText(element) : '') + value;
          }
        }
      }
      if (richText && element.localName === 'pre') trackInput()
      return { ok: true as const, node, expectedValue: expected, feedbackVisible };
    }
    if (input.inputOptions) {
      if (textControl && element.maxLength >= 0 && value.length > element.maxLength) return inputError();
      const accepted = element.dispatchEvent(new InputEvent('beforeinput', {
        bubbles: true, cancelable: true, composed: true, inputType: 'insertReplacementText', data: value,
      }));
      if (!accepted) return inputError();
      if (!currentTarget() || !writable()) {
        return { ok: false as const, code: 'action_unconfirmed', message: '输入过程中目标已变化，请先核对网页' };
      }
    }
    if (element instanceof HTMLInputElement) {
      const setter = Object.getOwnPropertyDescriptor(HTMLInputElement.prototype, 'value')?.set;
      setter?.call(element, value);
    } else if (element instanceof HTMLTextAreaElement) {
      const setter = Object.getOwnPropertyDescriptor(HTMLTextAreaElement.prototype, 'value')?.set;
      setter?.call(element, value);
    } else if (applySelection) {
      if (!applySelection()) return inputError();
    } else if (element instanceof HTMLSelectElement) {
      const setter = Object.getOwnPropertyDescriptor(HTMLSelectElement.prototype, 'value')?.set;
      setter?.call(element, value);
    } else if (richText) {
      element.textContent = value;
    } else {
      return { ok: false as const, code: 'node_not_actionable', message: '页面元素不支持 setValue' };
    }
    if (shared && input.feedback) element.scrollIntoView({ behavior: 'instant', block: 'nearest', inline: 'nearest' });
    element.dispatchEvent(new InputEvent('input', { bubbles: true, composed: true, inputType: 'insertText', data: value }));
    // An input handler may recycle the live row before the change event.
    if (shared && element.isConnected && !currentTarget()) {
      return { ok: false as const, code: 'action_unconfirmed', message: '输入后目标已变化，请核对结果，不要重复输入' };
    }
    element.dispatchEvent(new Event('change', { bubbles: true, composed: true }));
    if (input.inputOptions) return { ok: true as const, node, expectedValue: expectedSelection ?? value, feedbackVisible };
    showFeedback(element, '输入');
    rememberTarget(element);
  }
  return { ok: true as const, node, feedbackVisible, backgroundUrl, dispatchedAt };
}

type PageWorld = 'MAIN' | 'ISOLATED';
const feedbackTargets = new Map<number, { target: BrowserTarget; world: PageWorld; observing: boolean }>();

export async function clearActionFeedback(target: BrowserTarget, world: PageWorld): Promise<void> {
  await browser.scripting.executeScript({
    target: scriptingTarget(target),
    world,
    func: () => {
      const clear = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.action-feedback.v1'));
      if (typeof clear === 'function') clear();
    },
  }).catch(() => undefined);
}

export function initializePageActionFeedback(): void {
  browser.tabs.onActivated.addListener(({ windowId, tabId }) => {
    const previous = feedbackTargets.get(windowId);
    if (!previous || previous.target.tabId === tabId) return;
    feedbackTargets.delete(windowId);
    void clearActionFeedback(previous.target, previous.world);
  });
  browser.windows.onFocusChanged.addListener((windowId) => {
    for (const [id, previous] of feedbackTargets) {
      if (id === windowId || previous.world !== 'ISOLATED' || previous.observing) continue;
      feedbackTargets.delete(id);
      void clearActionFeedback(previous.target, previous.world);
    }
  });
  browser.windows.onRemoved.addListener((windowId) => { feedbackTargets.delete(windowId); });
  browser.tabs.onRemoved.addListener((tabId, { windowId }) => {
    if (feedbackTargets.get(windowId)?.target.tabId === tabId) feedbackTargets.delete(windowId);
  });
}

async function trackActionFeedback(target: BrowserTarget, world: PageWorld, observing = false): Promise<boolean> {
  const tab = await browser.tabs.get(target.tabId);
  if (!tab.active) return false;
  if (world === 'ISOLATED') {
    const window = await browser.windows.get(tab.windowId);
    if (window.state === 'minimized' || (!observing && !window.focused)) return false;
  }
  const previous = feedbackTargets.get(tab.windowId);
  feedbackTargets.set(tab.windowId, { target, world, observing });
  if (previous && (previous.world !== world || previous.target.documentId !== target.documentId
    || previous.target.tabId !== target.tabId || previous.target.frameId !== target.frameId)) {
    void clearActionFeedback(previous.target, previous.world);
  }
  return true;
}

async function operateNode(
  captureId: string,
  nodeId: string,
  operation: 'inspect' | PageNodeAction,
  input: BrowserTarget | number,
  value?: string,
): Promise<PageNodeDetails> {
  const target = await resolveDocumentTarget(input);
  const feedback = operation !== 'inspect' && await trackActionFeedback(target, 'MAIN').catch(() => false);
  const [{ result }] = await browser.scripting.executeScript({
    target: scriptingTarget(target),
    world: 'MAIN',
    func: operateRegisteredNode,
    args: [{ captureId, nodeId, operation, value, feedback }],
  });
  if (!result?.ok || !result.node) {
    throw new ExtensionError(result?.code || 'node_operation_failed', result?.message || '页面元素操作失败');
  }
  return {
    ...(result.node as unknown as PageNodeSummary),
    connected: true,
    attributes: (result.node.attributes || {}) as Record<string, string>,
    bounds: result.node.bounds,
    reference: { captureId, nodeId, ...target },
  };
}

export function inspectPageNode(captureId: string, nodeId: string, input: BrowserTarget | number): Promise<PageNodeDetails> {
  return operateNode(captureId, nodeId, 'inspect', input);
}

export async function actOnPageNode(
  captureId: string,
  nodeId: string,
  action: PageNodeAction,
  input: BrowserTarget | number,
  value?: string,
): Promise<PageNodeActionResult> {
  const target = await resolveDocumentTarget(input);
  const dialogCaptureOwned = action === 'click' ? await beginPageDialogCapture(target) : false;
  let node: PageNodeDetails;
  let dialogs: PageDialog[] = [];
  try {
    node = await operateNode(captureId, nodeId, action, target, value);
    if (dialogCaptureOwned) await new Promise((resolve) => globalThis.setTimeout(resolve, 50));
  } finally {
    dialogs = await endPageDialogCapture(target, dialogCaptureOwned);
  }
  return { action, status: 'dispatched', dispatchedAt: Date.now(), node, dialogs };
}

export async function setSharedPageGrant(target: BrowserTarget, shared: SharedDocument, enabled: boolean): Promise<boolean> {
  const [injection] = await browser.scripting.executeScript({
    target: scriptingTarget(target),
    world: 'ISOLATED',
    func: (shared: SharedDocument, enabled: boolean) => {
      const key = Symbol.for('com.yaklang.browser.use.grant.v1');
      if (enabled) {
        if (location.href !== shared.url) return false;
        if (window !== window.top && globalThis.origin !== (shared.editorOrigin ?? new URL(shared.url).origin)) return false;
        if (shared.editorOrigin && (!document.body?.isContentEditable || !window.frameElement
          || window.frameElement.hasAttribute('sandbox') || window.parent !== window.top)) return false;
        if (Reflect.get(globalThis, key) === shared.id) return true;
        Reflect.set(globalThis, key, shared.id);
      } else if (Reflect.get(globalThis, key) === shared.id) {
        Reflect.deleteProperty(globalThis, key);
        const clear = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.action-feedback.v1'));
        if (typeof clear === 'function') clear();
      } else {
        return false;
      }
      Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1'))?.wake?.stop();
      Reflect.deleteProperty(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1'));
      Reflect.deleteProperty(globalThis, Symbol.for('com.yaklang.browser.use.markers'));
      Reflect.deleteProperty(globalThis, Symbol.for('com.yaklang.browser.use.file-trigger'))
      const checkpoint = Symbol.for('com.yaklang.browser.use.pending-editor')
      clearTimeout(Reflect.get(globalThis, checkpoint)?.timer)
      Reflect.deleteProperty(globalThis, checkpoint)
      Reflect.deleteProperty(globalThis, Symbol.for('com.yaklang.browser.use.selections'));
      const compositionKey = Symbol.for('com.yaklang.browser.use.composing');
      const cleanupKey = Symbol.for('com.yaklang.browser.use.composing.cleanup');
      const cleanupComposition = Reflect.get(globalThis, cleanupKey);
      if (typeof cleanupComposition === 'function') cleanupComposition();
      if (enabled) {
        const onStart = (event: CompositionEvent) => {
          if (event.isTrusted) Reflect.set(globalThis, compositionKey, event.composedPath()[0]);
        };
        const onEnd = (event: CompositionEvent) => {
          if (event.isTrusted) Reflect.deleteProperty(globalThis, compositionKey);
        };
        const onFocusOut = (event: FocusEvent) => {
          if (event.isTrusted && event.composedPath()[0] === Reflect.get(globalThis, compositionKey))
            Reflect.deleteProperty(globalThis, compositionKey);
        };
        const onInput = (event: InputEvent) => {
          if (event.isTrusted && !event.isComposing && event.composedPath()[0] === Reflect.get(globalThis, compositionKey))
            Reflect.deleteProperty(globalThis, compositionKey);
        };
        window.addEventListener('compositionstart', onStart, true);
        window.addEventListener('compositionend', onEnd, true);
        window.addEventListener('focusout', onFocusOut, true);
        window.addEventListener('input', onInput, true);
        Reflect.set(globalThis, cleanupKey, () => {
          window.removeEventListener('compositionstart', onStart, true);
          window.removeEventListener('compositionend', onEnd, true);
          window.removeEventListener('focusout', onFocusOut, true);
          window.removeEventListener('input', onInput, true);
          Reflect.deleteProperty(globalThis, compositionKey);
          Reflect.deleteProperty(globalThis, cleanupKey);
        });
      }
      const cancelPicker = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.picker'));
      if (typeof cancelPicker === 'function') cancelPicker();
      return true;
    },
    args: [shared, enabled],
  });
  return injection?.result === true;
}

// Use the extension clock for the fallback. Hidden tabs can clamp page timers
// to a second or longer. A new scan or revocation always releases the old wait.
export async function waitForSharedChange(target: BrowserTarget, captureId: string, delay: number, signalAbort?: AbortSignal) {
  const signal = browser.scripting.executeScript({
    target: scriptingTarget(target), world: 'ISOLATED',
    args: [captureId, delay === 0],
    func: (id: string, close: boolean) => {
      const registry = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1'));
      if (registry?.captureId !== id || !registry.wake) return;
      if (!close) return registry.wake.changed;
      registry.wake.stop();
      delete registry.wake;
    },
  });
  if (!delay) { await signal; return; }
  let timer: ReturnType<typeof setTimeout> | undefined;
  let wake!: () => void;
  const fallback = new Promise<void>((resolve) => { wake = resolve; timer = setTimeout(resolve, delay); });
  if (signalAbort?.aborted) wake();
  else signalAbort?.addEventListener('abort', wake, { once: true });
  try {
    await Promise.race([signal, fallback]);
  } finally {
    signalAbort?.removeEventListener('abort', wake);
    clearTimeout(timer);
  }
}

// Chromium serializes the entire function on each executeScript. Reuse only
// its code in this document's isolated world. The collector validates the live
// grant and rebuilds the snapshot and node registry on every call.
async function collectAgain(input: Parameters<typeof collectDocumentContext>[0]) {
  const registry = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1'));
  const collect: typeof collectDocumentContext | undefined = registry?.collect;
  return collect ? collect(input) : null;
}

export async function observeSharedPage(target: BrowserTarget, shared: SharedDocument, captureId: string,
  { selectionId, focus, filter, summary, reuse, probeToolbar, editor }: {
    selectionId?: string; focus?: string; filter?: boolean; summary?: boolean; reuse?: boolean; probeToolbar?: boolean; editor?: boolean;
  }) {
  const read = async (func: typeof collectAgain) => {
    const [injection] = await browser.scripting.executeScript({
      target: scriptingTarget(target),
      world: 'ISOLATED',
      func,
      args: [{ options: { includeDom: true }, captureId, shared, selectionId, focus, filter, summary, probeToolbar, editor, watch: Boolean(focus && !filter) }],
    });
    return injection?.result;
  };
  let view = await read(reuse ? collectAgain : collectDocumentContext);
  if (reuse && view === null) view = await read(collectDocumentContext);
  if (!view || !('capture_id' in view) || view.capture_id !== captureId) throw new ExtensionError('stale_document', '页面已变化或停止共享，请重新授权当前页面');
  if (selectionId && !view.selected_node) throw new ExtensionError('stale_selection', '所选元素已变化或不可见，请重新框选');
  return view;
}

const remountDelays = [80, 160];

// Always recheck the entire batch together. Only absent, previously unique
// fields may still be mounting. A wrong value or ambiguous target is final.
export async function checkSharedFields(target: BrowserTarget, shared: SharedDocument, captureId: string,
  fields: Array<{ nodeId: string; expected: string }>) {
  const read = () => browser.scripting.executeScript({
    target: scriptingTarget(target),
    world: 'ISOLATED',
    args: [shared, captureId, fields],
    func: (doc: SharedDocument, capture: string, checks: typeof fields) => {
      const registry = Reflect.get(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1'));
      if (location.href !== doc.url || Reflect.get(globalThis, Symbol.for('com.yaklang.browser.use.grant.v1')) !== doc.id
        || registry?.captureId !== capture) return;
      const confirmed: string[] = [];
      let missing = 0;
      for (const { nodeId, expected } of checks) {
        const original = registry.recovered?.get(nodeId) ?? registry.nodes.get(nodeId);
        const element = original?.isConnected ? original : registry.fields.get(nodeId)?.(expected);
        if (element === null) missing++;
        else if (element && registry.targets.get(nodeId)?.(element) && registry.matchesValue(element, expected)) {
          confirmed.push(nodeId);
        }
      }
      return { confirmed, pendingRemount: missing > 0 && confirmed.length + missing === checks.length };
    },
  });
  let [check] = await read();
  for (const delay of remountDelays) {
    if (!check?.result?.pendingRemount) break;
    await new Promise<void>((resolve) => setTimeout(resolve, delay));
    [check] = await read();
  }
  return check?.result?.confirmed ?? [];
}

export async function actOnSharedPage(
  target: BrowserTarget,
  shared: SharedDocument,
  action: { captureId: string; nodeId: string; operation: PageNodeAction; value?: string; draftOnly?: boolean; activeDraft?: boolean; emptyOnly?: boolean; editorSwitch?: boolean
    inputOptions?: { native?: boolean; fileBatch?: string; markdownHtml?: string; mode?: 'replace' | 'insert' | 'append' } }
    | { operation: 'scrollPage'; deltaY: number },
  observing = false,
  actionId?: string,
  hooks?: { switchTarget?: (tabId: number, url: string, exact: boolean) => Promise<unknown>; draftEditors?: string[]; beforeClick?: () => Promise<void>; recheck?: () => Promise<void>; onChecked?: (expected: string) => void },
) {
  const input = 'captureId' in action ? action : { ...action, captureId: '', nodeId: '' };
  const feedback = ('captureId' in action || observing) && await trackActionFeedback(target, 'ISOLATED', observing).catch(() => false);
  const operate = async (inputPhase?: 'prepare' | 'commit' | 'readback', expectedValue?: string) => {
    const inject = () => browser.scripting.executeScript({
      target: scriptingTarget(target),
      world: 'ISOLATED',
      func: operateRegisteredNode,
      args: [{ ...input, shared, feedback, observing, actionId, inputPhase, expectedValue }],
    }).catch(() => {
      throw new ExtensionError('action_unconfirmed', '页面操作结果未确认，请重新观察再决定是否继续');
    });
    let [injection] = await inject();
    // An empty slot is reported before dispatch or during read-only checks.
    // A dependent field must pass the batch guards again before its first edit.
    if (inputPhase === 'readback' || (!inputPhase && action.operation === 'setValue' && hooks?.recheck)) {
      for (const delay of remountDelays) {
        if (!injection?.result?.pendingRemount) break;
        await new Promise<void>((resolve) => setTimeout(resolve, delay));
        if (!inputPhase) await hooks?.recheck?.();
        [injection] = await inject();
      }
    }
    const result = injection?.result;
    if (!result?.ok && inputPhase === 'readback' && result?.code === 'stale_node') {
      throw new ExtensionError('action_unconfirmed', '输入后目标已重建，无法核对内容。请重新观察，不要重复输入');
    }
    if (!result?.ok) throw new ExtensionError(result?.code || 'target_unavailable', result?.message || '页面操作状态未知，请先重新观察');
    return result;
  };
  let result;
  const deadline = performance.now() + 1_500;
  let delay = 40;
  while (true) {
    try {
      await hooks?.beforeClick?.();
      result = await operate();
      break;
    } catch (error) {
      // Only retry pre-dispatch checks. Never replay an input or uncertain click.
      if ((action.operation !== 'click' && action.operation !== 'setValue') || !(error instanceof ExtensionError)
        || !['node_obscured', 'node_not_actionable'].includes(error.code) || performance.now() >= deadline) throw error;
      await new Promise<void>((resolve) => setTimeout(resolve, Math.min(delay, deadline - performance.now())));
      delay = Math.min(delay * 2, 240);
      await hooks?.recheck?.();
    }
  }
  let inputMethod: 'script' | 'native' | undefined;
  if (result.nativePoint) {
    const debuggee = { tabId: target.tabId };
    try {
      await browser.debugger.attach(debuggee, '1.3');
    } catch {
      throw new ExtensionError('native_input_unavailable', '无法确认编辑链接可用，未点击。请检查当前标签页。');
    }
    let opened = false;
    let switched: { tabId: number; url: string } | undefined
    let awaitingTab: number | undefined
    const onCreated = (event: { sourceTabId: number; sourceFrameId: number; tabId: number; url: string }) => {
      if (event.sourceTabId !== target.tabId || event.sourceFrameId !== target.frameId) return
      switched = !opened && action.operation === 'click' && action.draftOnly
        ? { tabId: event.tabId, url: event.url } : undefined
      awaitingTab = switched && (!event.url || event.url === 'about:blank') ? event.tabId : undefined
      opened = true
    }
    const onCommitted = (event: { tabId: number; frameId: number; url: string }) => {
      if (event.tabId !== awaitingTab || event.frameId !== 0 || event.url === 'about:blank') return
      if (switched) switched.url = event.url
      awaitingTab = undefined
    }
    try {
      await hooks?.recheck?.();
      const prepared = await operate('prepare');
      const frame = await browser.webNavigation.getFrame({ tabId: target.tabId, frameId: target.frameId });
      if (!frame || frame.documentId !== target.documentId || frame.url !== shared.url || !prepared.nativePoint
        || prepared.draftList !== result.draftList) {
        throw new ExtensionError('stale_document', '原编辑控件已变化，请重新观察');
      }
      browser.webNavigation.onCreatedNavigationTarget.addListener(onCreated);
      browser.webNavigation.onCommitted.addListener(onCommitted)
      const params = { ...prepared.nativePoint, button: 'left', clickCount: 1 };
      const dispatchedAt = Date.now();
      try {
        await browser.debugger.sendCommand(debuggee, 'Input.dispatchMouseEvent', { ...params, type: 'mousePressed' });
        await browser.debugger.sendCommand(debuggee, 'Input.dispatchMouseEvent', { ...params, type: 'mouseReleased' });
      } catch {
        throw new ExtensionError('action_unconfirmed', '编辑链接点击结果未确认，请检查页面，不能重复点击');
      }
      for (let i = 0; i < 25 && !opened; i++) await new Promise<void>((resolve) => setTimeout(resolve, 60));
      for (let i = 0; i < 20 && awaitingTab !== undefined; i++) await new Promise<void>((resolve) => setTimeout(resolve, 60))
      const destination = switched
      const switching = action.operation === 'click' && action.editorSwitch
      // A script-only drafts list has no observed editor route or record ID.
      // Only follow the same HTTPS origin. Never expose the popup query in the receipt.
      const list = prepared.draftList && destination && URL.canParse(destination.url)
        && destination.url.startsWith('https://') && new URL(destination.url).origin === new URL(shared.url).origin
      const draftLink = destination && !switching && !prepared.draftList
        ? draftEditorLink(shared.url, destination.url, hooks?.draftEditors ?? []) : undefined
      const next = destination && (switching || draftLink || list)
        ? await hooks?.switchTarget?.(destination.tabId, destination.url, !!draftLink) : undefined
      return {
        status: 'dispatched', node_id: input.nodeId, label: prepared.node.accessibleName || prepared.node.text, dispatchedAt, backgroundUrl: undefined,
        feedback_visible: prepared.feedbackVisible, preview_ready: Boolean(actionId),
        new_tab: opened ? 'observed' : 'unconfirmed', automatic_replay_allowed: false, requires_observation: true,
        ...(draftLink && destination === switched ? { draft_editor_url: draftLink } : {}),
        ...(next && destination === switched ? { switch_target: next, next_tool: 'browser_open' } : {}),
      };
    } finally {
      browser.webNavigation.onCreatedNavigationTarget.removeListener(onCreated);
      browser.webNavigation.onCommitted.removeListener(onCommitted)
      await browser.debugger.detach(debuggee).catch(() => undefined);
    }
  }
  if ('nativeInput' in result && result.nativeInput) {
    const debuggee = { tabId: target.tabId };
    try {
      await browser.debugger.attach(debuggee, '1.3');
    } catch {
      throw new ExtensionError('native_input_unavailable', '当前标签页无法建立原生输入会话');
    }
    try {
      await hooks?.recheck?.();
      const prepared = await operate('prepare');
      const frame = await browser.webNavigation.getFrame({ tabId: target.tabId, frameId: target.frameId });
      // An editor populated with document.open() has its parent's live
      // location, but the original blank navigation and document ID.
      const navigationUrl = shared.editorOrigin ? 'about:blank' : shared.url;
      if (frame?.documentId !== target.documentId || frame?.url !== navigationUrl || prepared.expectedValue === undefined) {
        throw new ExtensionError('stale_document', '目标输入框已变化，请重新观察');
      }
      try {
        await browser.debugger.sendCommand(debuggee, 'Input.insertText', { text: 'value' in action ? action.value : '' });
      } catch {
        throw new ExtensionError('action_unconfirmed', '原生输入结果未确认，请重新观察');
      }
      // Commit blurs plain inputs. Editors may already have remounted on input.
      if (!prepared.node?.editable) await operate('commit');
      await new Promise<void>((resolve) => setTimeout(resolve, 120));
      result = await operate('readback', prepared.expectedValue);
      hooks?.onChecked?.(prepared.expectedValue);
      inputMethod = 'native';
    } finally {
      await browser.debugger.detach(debuggee).catch(() => undefined);
    }
  } else if (result.expectedValue !== undefined) {
    await new Promise<void>((resolve) => setTimeout(resolve, 120));
    const expected = result.expectedValue;
    result = await operate('readback', expected);
    hooks?.onChecked?.(expected);
    inputMethod = 'script';
  }
  if (action.operation === 'scrollPage') {
    return {
      status: 'applied', scroll_y: result.scrollY, feedback_visible: result.feedbackVisible === true,
      backgroundUrl: undefined, dispatchedAt: undefined, preview_ready: Boolean(actionId),
    };
  }
  return {
    status: action.operation === 'click' || action.operation === 'scroll' || result.formattedPaste ? 'dispatched' : 'applied',
    ...(result.formattedPaste ? { requires_observation: true, value_checked: false, automatic_replay_allowed: false } : {}),
    node_id: action.nodeId,
    ...(result.node?.recovered ? { recovered: true } : {}),
    label: result.node?.accessibleName || result.node?.text || result.node?.selectorHint || '',
    feedback_visible: result.feedbackVisible === true,
    backgroundUrl: result.backgroundUrl,
    dispatchedAt: result.dispatchedAt,
    preview_ready: Boolean(actionId),
    ...(result.rangeValue !== undefined ? { range_value: result.rangeValue } : {}),
    ...(inputMethod ? { input_method: inputMethod, value_checked: true } : {}),
  };
}

export async function invokePageFunction(path: string, args: unknown[], input?: BrowserTarget | number, timeoutMs = 10_000): Promise<PageEvalResult> {
  const tab = await getTab(typeof input === 'number' ? input : input?.tabId);
  const target = await resolveDocumentTarget(input || tab.id);
  return executePageOperation(target, { operation: 'invoke', path, args }, timeoutMs);
}

export async function evalInPage(code: string, mode: 'expression' | 'program', input?: BrowserTarget | number, timeoutMs = 10_000): Promise<PageEvalResult> {
  if (!code.trim()) throw new Error('执行代码不能为空');
  const tab = await getTab(typeof input === 'number' ? input : input?.tabId);
  const target = await resolveDocumentTarget(input || tab.id);
  return executePageOperation(target, { operation: 'eval', mode, code }, timeoutMs);
}
