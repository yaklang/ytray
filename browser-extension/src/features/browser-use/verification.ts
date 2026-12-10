import { browser } from 'wxt/browser';
import { scriptingTarget } from '@/platform/browser/targets';
import { ExtensionError } from '@/shared/errors';
import type { SharedDocument } from './frame-capture';

// This probe only recognizes a visible instruction to complete verification.
// It runs in the shared document, including when the tab is in the background.
export function probeSliderVerification(url: string, waitMs: number): boolean | Promise<boolean> {
  const instruction = /^(?:滑块验证|滑塊驗證|滑动验证|(?:请|請)?(?:向右)?(?:拖动|拖動|滑动|滑動)滑[块塊].{0,14}(?:验证|驗證|拼图|拼圖)|(?:please )?(?:drag|slide) (?:the )?slider.{0,30}(?:verify|verification|puzzle))[.!。！]?$/i;
  const visible = (element: Element) => {
    // A modal can be laid out outside the current viewport while its background
    // tab waits to paint an entrance animation. Use the same layout visibility
    // as Browser Use observations so that it still blocks actions on that page.
    return !element.closest('pre,code,[hidden],[aria-hidden="true"]')
      && element.getClientRects().length > 0
      && getComputedStyle(element).visibility === 'visible'
      && element.checkVisibility?.({ visibilityProperty: true }) !== false;
  };
  const found = () => {
    if (location.href !== url || !document.body) return false;
    const text = document.createTreeWalker(document.body, NodeFilter.SHOW_TEXT);
    for (let checks = 0, node = text.nextNode(); node && checks < 5_000; node = text.nextNode(), checks++) {
      if (node.parentElement && instruction.test((node.nodeValue || '').trim().replace(/\s+/g, ' ')) && visible(node.parentElement)) return true;
    }
    return Array.from(document.querySelectorAll('iframe[title],iframe[aria-label],[role="dialog"][aria-label]')).some((element) => {
      const label = element.getAttribute('aria-label') || element.getAttribute('title') || '';
      return instruction.test(label.trim()) && visible(element);
    });
  };
  if (found()) return true;
  if (!waitMs) return false;
  return new Promise<boolean>((resolve) => {
    const complete = (present: boolean) => {
      clearTimeout(timeout);
      observer.disconnect();
      resolve(present);
    };
    const observer = new MutationObserver(() => {
      if (found()) complete(true);
    });
    const timeout = window.setTimeout(() => complete(found()), waitMs);
    observer.observe(document.documentElement, { childList: true, subtree: true, characterData: true, attributes: true,
      attributeFilter: ['style', 'class', 'hidden', 'aria-hidden', 'aria-label', 'title'] });
  });
}

export async function hasSliderVerification(document: SharedDocument, waitMs = 0): Promise<boolean> {
  const [injection] = await browser.scripting.executeScript({
    target: scriptingTarget(document.target),
    world: 'ISOLATED',
    func: probeSliderVerification,
    args: [document.url, waitMs],
  });
  if (typeof injection?.result !== 'boolean') {
    throw new ExtensionError('stale_document', '网页已更新，请重新观察');
  }
  return injection.result;
}
