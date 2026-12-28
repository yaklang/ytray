import { getDomain } from 'tldts'
import { browser } from 'wxt/browser';
import { ExtensionError } from '@/shared/errors';

const KEY_PREFIX = 'session.ytray-browser-use-group.';
const GROUP_ID = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;

export interface BrowserUseGroup {
  id: string;
  title: string;
  windowId: number;
  chromeId: number;
  site?: string
}

interface StoredGroup {
  instanceId: string;
  chromeId: number;
  site?: string
}

export function siteKey(url?: string): string | undefined {
  if (!url || !URL.canParse(url)) return
  const parsed = new URL(url)
  if (!/^https?:$/.test(parsed.protocol) || parsed.username || parsed.password) return
  const host = parsed.hostname.replace(/\.$/, '')
  return getDomain(host, { allowPrivateDomains: true }) || host
}

export function matchesSiteGroup(group: BrowserUseGroup, url?: string) {
  return Boolean(group.site && group.site === siteKey(url))
}

// The controller selects candidates from one task. Display names never
// identify groups, even if the user names a group after the same domain.
export async function findSiteGroup(ids: unknown[], instanceId: string, site: string) {
  const candidates = ids.filter((id): id is string => typeof id === 'string' && GROUP_ID.test(id)).slice(0, 64)
  if (!candidates.length) return
  const records = await browser.storage.session.get(candidates.map((id) => KEY_PREFIX + id))
  for (const id of candidates) {
    const saved = records[KEY_PREFIX + id] as StoredGroup | undefined
    if (saved?.instanceId !== instanceId || saved.site !== site) continue
    try {
      return await resolveBrowserUseGroup(id, instanceId)
    } catch (error) {
      if (!(error instanceof ExtensionError) || error.code !== 'group_unavailable') throw error
    }
  }
}

// This only changes tab presentation. It must not attach an existing page to
// a different MCP task, grant file access, or resume a paused page.
export async function includeSiteHome(group: BrowserUseGroup, excluded: (id: number) => boolean) {
  const tabs = await browser.tabs.query({ windowId: group.windowId, pinned: false, groupId: -1 });
  for (const tab of tabs) {
    if (!tab.id || tab.incognito || !tab.url || tab.pendingUrl || !matchesSiteGroup(group, tab.url)) continue;
    const { pathname, search, hash } = new URL(tab.url)
    // Leave private documents, search results, hash routes and deep links alone.
    if (search || hash || !(pathname === '/' || /\/(home|index|dashboard|drafts?|center)\/?$/i.test(pathname))) continue
    const current = await browser.tabs.get(tab.id).catch(() => undefined);
    if (!current || current.windowId !== group.windowId || current.groupId !== -1 || current.pinned
      || current.pendingUrl || current.url !== tab.url || excluded(tab.id)) continue;
    await browser.tabs.group({ tabIds: [tab.id], groupId: group.chromeId });
  }
}

export async function resolveBrowserUseGroup(id: string, instanceId: string): Promise<BrowserUseGroup> {
  if (!GROUP_ID.test(id)) throw new ExtensionError('invalid_arguments', '请使用 Browser Use 返回的标签组 ID');
  id = id.toLowerCase();
  const key = KEY_PREFIX + id;
  const stored = (await browser.storage.session.get(key))[key] as StoredGroup | undefined;
  if (stored?.instanceId !== instanceId) throw new ExtensionError('group_unavailable', '此标签组不属于当前浏览器实例');
  const group = await browser.tabGroups.get(stored.chromeId).catch(() => undefined);
  if (!group) {
    await browser.storage.session.remove(key);
    throw new ExtensionError('group_unavailable', '标签组已关闭，请新建标签组');
  }
  return { id, title: (group.title ?? '').slice(0, 80), windowId: group.windowId, chromeId: group.id, site: stored.site };
}

export async function groupBrowserUseTab(
  tabId: number,
  windowId: number,
  instanceId: string,
  title: string,
  existing?: BrowserUseGroup,
  site?: string,
): Promise<BrowserUseGroup> {
  if (existing) {
    await browser.tabs.group({ tabIds: [tabId], groupId: existing.chromeId });
    return existing;
  }
  const chromeId = await browser.tabs.group({ tabIds: [tabId], createProperties: { windowId } });
  await browser.tabGroups.update(chromeId, { title });
  const id = crypto.randomUUID();
  await browser.storage.session.set({ [KEY_PREFIX + id]: { instanceId, chromeId, site } satisfies StoredGroup });
  return { id, title, windowId, chromeId, site };
}
