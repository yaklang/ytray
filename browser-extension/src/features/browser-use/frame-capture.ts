import { browser } from 'wxt/browser';
import { ExtensionError } from '@/shared/errors';

export interface SharedDocument {
  id: string;
  url: string;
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
  return [...indexed.values()].filter((frame) => {
    if (frame.frameId === 0 || !frame.documentId || frame.frameType === 'fenced_frame') return false;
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
  });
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
  if (previous?.target.frameId === frameId && previous.target.documentId === frame.documentId && previous.url === frame.url
    && previous.ancestors?.length === ancestors.length && previous.ancestors.every((entry, i) =>
      entry.frameId === ancestors[i].frameId && entry.documentId === ancestors[i].documentId && entry.url === ancestors[i].url)) {
    return previous;
  }
  return {
    id: crypto.randomUUID(),
    url: frame.url, ancestors,
    target: { tabId: top.target.tabId, frameId, documentId: frame.documentId },
  };
}
