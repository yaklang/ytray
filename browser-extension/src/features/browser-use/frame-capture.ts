import { browser } from 'wxt/browser';
import { ExtensionError } from '@/shared/errors';

export interface SharedDocument {
  id: string;
  url: string;
  editorOrigin?: string;
  ancestors?: { frameId: number; documentId: string; url: string }[];
  target: { tabId: number; frameId: number; documentId: string };
}

export async function listSharedFrames(top: SharedDocument) {
  const frames = await browser.webNavigation.getAllFrames({ tabId: top.target.tabId });
  const indexed = new Map(frames?.map((frame) => [frame.frameId, frame]));
  const main = indexed.get(0);
  if (main?.documentId !== top.target.documentId || main.url !== top.url || (main.documentLifecycle && main.documentLifecycle !== 'active')) {
    throw new ExtensionError('stale_document', '主页面已更新，请重新观察');
  }
  const origin = new URL(top.url).origin;
  const inheritedEditors = new Map<number, string>();
  // A blank iframe has no HTTP URL. Accept only an actual visible editor
  // whose live origin and parent document match the shared top-level page.
  const blanks = [...indexed.values()].filter((frame) => frame.parentFrameId === 0 && frame.documentId
    && frame.url === 'about:blank' && frame.frameType !== 'fenced_frame'
    && (!frame.parentDocumentId || frame.parentDocumentId === main.documentId)
    && (!frame.documentLifecycle || frame.documentLifecycle === 'active')).slice(0, 12);
  if (blanks.length) {
    // A disappearing or inaccessible sibling must not invalidate every
    // editor in one multi-document script injection.
    const checks = await Promise.all(blanks.map(async (frame) => browser.scripting.executeScript({
      target: { tabId: top.target.tabId, documentIds: [frame.documentId!] },
      world: 'ISOLATED',
      func: (origin: string, parentUrl: string) => {
        const host = window.frameElement;
        // document.open() can give an initially blank editor the exact
        // parent URL, while webNavigation continues to report about:blank.
        return (location.href === 'about:blank' || location.href === parentUrl)
          && globalThis.origin === origin && window.parent === window.top
          && host?.localName === 'iframe' && !host.hasAttribute('sandbox') && host.getClientRects().length > 0
          && getComputedStyle(host).visibility === 'visible' && window.parent.location.href === parentUrl
          && document.body?.isContentEditable === true ? location.href : null;
      },
      args: [origin, top.url],
    }).catch(() => [])))
    for (const check of checks.flat()) {
      if (check.result && blanks.some((entry) => entry.frameId === check.frameId
        && entry.documentId === check.documentId)) inheritedEditors.set(check.frameId, check.result);
    }
  }
  return [...indexed.values()].filter((frame) => {
    if (frame.frameId === 0 || !frame.documentId || frame.frameType === 'fenced_frame') return false;
    if (inheritedEditors.has(frame.frameId)) return true;
    let ancestor: typeof frame | undefined = frame;
    let depth = 0;
    while (ancestor && ancestor.frameId !== 0) {
      try {
        if (++depth > indexed.size || !ancestor.documentId || ancestor.frameType === 'fenced_frame'
          || ancestor.documentLifecycle && ancestor.documentLifecycle !== 'active') return false;
        const url = new URL(ancestor.url);
        if (url.origin !== origin || !['http:', 'https:'].includes(url.protocol) || url.username || url.password) return false;
      } catch {
        return false;
      }
      const parent = indexed.get(ancestor.parentFrameId);
      if (ancestor.parentDocumentId && ancestor.parentDocumentId !== parent?.documentId) return false;
      ancestor = parent;
    }
    return ancestor === main;
  }).map((frame) => ({ ...frame, editorUrl: inheritedEditors.get(frame.frameId) }));
}

export async function resolveSharedFrame(top: SharedDocument, frameId: number, previous?: SharedDocument): Promise<SharedDocument> {
  if (frameId === 0) return top;
  const frames = await listSharedFrames(top);
  const frame = frames.find((entry) => entry.frameId === frameId);
  if (!frame?.documentId) throw new ExtensionError('frame_unavailable', '嵌入页面已变化或不在当前网页的授权范围');
  const ancestors: NonNullable<SharedDocument['ancestors']> = [];
  for (let id = frame.parentFrameId; id !== 0;) {
    const parent = frames.find((entry) => entry.frameId === id);
    if (!parent?.documentId) throw new ExtensionError('frame_unavailable', '父级页面已更新，请重新观察');
    ancestors.push({ frameId: id, documentId: parent.documentId, url: parent.url });
    id = parent.parentFrameId;
  }
  const url = frame.editorUrl ?? frame.url;
  if (previous?.target.frameId === frameId && previous.target.documentId === frame.documentId && previous.url === url
    && Boolean(previous.editorOrigin) === Boolean(frame.editorUrl)
    && previous.ancestors?.length === ancestors.length && previous.ancestors.every((entry, i) =>
      entry.frameId === ancestors[i].frameId && entry.documentId === ancestors[i].documentId && entry.url === ancestors[i].url)) {
    return previous;
  }
  return {
    id: crypto.randomUUID(),
    url, ancestors,
    ...(frame.editorUrl ? { editorOrigin: new URL(top.url).origin } : {}),
    target: { tabId: top.target.tabId, frameId, documentId: frame.documentId },
  };
}
