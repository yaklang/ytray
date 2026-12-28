import assert from 'node:assert/strict';
import { randomBytes, randomUUID } from 'node:crypto';
import { mkdtemp, rm } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join, resolve } from 'node:path';
import { chromium } from 'playwright-core';
import { verifyBrowserFiles, verifyDraftPaste } from './verify-browser-files.mjs';
import { verifyLiveTargets } from './verify-live-targets.mjs';
import { startBrowserUseFixture } from './browser-use-fixture.mjs';
import { resolveChromiumPath } from './resolve-chromium.mjs';

const profile = await mkdtemp(join(tmpdir(), 'browser-use-tabs-'));
const extension = resolve(import.meta.dirname, '..', '.output/chrome-mv3-enterprise');
const { origin, close } = await startBrowserUseFixture();
const rounds = Number(process.env.YTRAY_BROWSER_USE_ROUNDS ?? 20);
assert(Number.isInteger(rounds) && rounds > 0, 'YTRAY_BROWSER_USE_ROUNDS must be positive');
let context;
try {
  context = await chromium.launchPersistentContext(profile, {
    executablePath: await resolveChromiumPath(),
    headless: false,
    ignoreDefaultArgs: ['--disable-backgrounding-occluded-windows', '--disable-renderer-backgrounding'],
    args: [`--disable-extensions-except=${extension}`, `--load-extension=${extension}`,
      '--no-proxy-server', '--host-resolver-rules=MAP *.sample.co.uk 127.0.0.1,MAP *.independent.test 127.0.0.1',
      '--headless=new', '--window-size=1040,780'],
  });
  context.setDefaultTimeout(8_000);
  const worker = context.serviceWorkers()[0] ?? await context.waitForEvent('serviceworker');
  // Stand in for the native peer and exercise the production extension request handlers.
  const multiplex = process.env.YTRAY_BROWSER_USE_LEGACY !== '1';
  await worker.evaluate((multiplex) => {
    const ports = new Map();
    const hellos = new Map();
    const replies = new Map();
    const selections = new Map();
    let nextPage = 0;
    const fixture = { ports, hellos, replies, selections, connections: 0 };
    chrome.runtime.connectNative = () => {
      fixture.connections++;
      const listeners = new Set();
      const disconnectListeners = new Set();
      const routes = new Map();
      const send = (message) => listeners.forEach((callback) => callback(message));
      const disconnect = () => {
        for (const id of routes.values()) ports.delete(id);
        routes.clear();
        disconnectListeners.forEach((callback) => callback());
      };
      return {
        onMessage: { addListener: (callback) => listeners.add(callback) },
        onDisconnect: { addListener: (callback) => disconnectListeners.add(callback) },
        disconnect,
        postMessage: (message) => {
          const channel = message.channel;
          if (message.type === 'instance' || message.type === 'share') {
            const instance = message.type === 'instance';
            if (instance) fixture.interrupt = disconnect;
            const key = instance ? 'instance' : `page-${++nextPage}`;
            routes.set(channel, key);
            const deliver = (input) => send(channel ? { ...input, channel } : input);
            ports.set(key, deliver);
            hellos.set(key, message);
            queueMicrotask(() => deliver({
              type: 'ready', version: 1, page_id: key, workflow: true, action_evidence: message.action_evidence === true,
              page_channels: instance && multiplex && message.page_channels === true,
              frame_capture: message.frame_capture === true,
              verification_handoff: message.verification_handoff === true,
            }));
          }
          if (message.type === 'response') replies.get(message.id)?.(message);
          if (message.type === 'element_selected') selections.set(routes.get(channel), message);
          if (message.type === 'close') {
            ports.delete(routes.get(channel));
            routes.delete(channel);
          }
        },
      };
    };
    globalThis.browserUseFixture = fixture;
  }, multiplex);
  const [foreground] = context.pages();
  const popup = await context.newPage();
  await popup.goto(new URL('/popup.html', worker.url()).href);
  const bootstrap = new URL('/ytray-bootstrap.html', worker.url());
  bootstrap.search = new URLSearchParams({
    manager: 'ytray', instanceId: randomUUID(), badge: 'A',
    target: origin + '/foreground', engineTarget: JSON.stringify({ mode: 'none' }),
    browserUseTicket: randomBytes(32).toString('base64'),
  }).toString();
  await foreground.goto(bootstrap.href);
  await foreground.waitForURL(origin + '/foreground');
  await foreground.bringToFront();
  const tabs = () => worker.evaluate(() => chrome.tabs.query({}));
  const foregroundId = (await tabs()).find((tab) => tab.url === origin + '/foreground').id;
  const active = async () => (await tabs()).find((tab) => tab.active && tab.windowId === foregroundWindow)?.id;
  const foregroundWindow = (await tabs()).find((tab) => tab.id === foregroundId).windowId;
  let calls = 0;
  const call = async (port, method, params, expectedError) => {
    calls++;
    const response = await worker.evaluate(async ({ port, method, params, id }) => {
      const { ports, replies } = globalThis.browserUseFixture;
      const end = performance.now() + 5_000;
      while (!ports.has(port) && performance.now() < end) await new Promise((resolve) => setTimeout(resolve, 50));
      if (!ports.has(port)) throw new Error(`No ${port} connection`);
      return new Promise((resolve, reject) => {
        const deadline = setTimeout(() => {
          replies.delete(id);
          reject(new Error(`Timed out waiting for ${method}`));
        }, 8_000);
        replies.set(id, (message) => {
          clearTimeout(deadline);
          replies.delete(id);
          resolve(message);
        });
        ports.get(port)({ type: 'request', id, method, params });
      });
    }, { port, method, params, id: randomUUID().replaceAll('-', '') });
    if (expectedError) {
      assert.equal(response.error?.code, expectedError, JSON.stringify(response));
      return;
    }
    assert(!response.error, JSON.stringify({ method, params, error: response.error }));
    return response.result;
  };
  const hello = (port) => worker.evaluate((port) => globalThis.browserUseFixture.hellos.get(port), port);

  const [target, first] = await Promise.all([
    context.waitForEvent('page'),
    call('instance', 'open', { url: origin + '/first', group_name: 'Test task' }),
  ]);
  assert.equal((await hello('instance')).open_options, true);
  const { group_id } = await hello(first.page_id);
  assert.equal((await hello(first.page_id)).extension_version, await worker.evaluate(() => chrome.runtime.getManifest().version));
  assert.match(group_id, /^[0-9a-f-]{36}$/);
  const [secondTab, second] = await Promise.all([
    context.waitForEvent('page'),
    call('instance', 'open', { url: origin + '/second', background: true, group_id }),
  ]);
  assert.equal((await hello(second.page_id)).group_id, group_id);
  if (multiplex) {
    assert.equal(await worker.evaluate(() => globalThis.browserUseFixture.connections), 1);
    assert.notEqual((await hello(first.page_id)).channel, (await hello(second.page_id)).channel);
  } else {
    assert.equal((await hello(first.page_id)).channel, undefined);
  }
  assert.notEqual(first.page_id, second.page_id);
  await target.waitForURL(origin + '/first');
  await secondTab.waitForURL(origin + '/second');
  const all = await tabs();
  const firstTabInfo = all.find((tab) => tab.url === origin + '/first');
  assert.equal(all.find((tab) => tab.url === origin + '/second').groupId, firstTabInfo.groupId);
  const group = await worker.evaluate((id) => chrome.tabGroups.get(id), firstTabInfo.groupId);
  assert.equal(group.title, 'Test task');
  assert.equal(await active(), foregroundId);

  // Resolve these fixture hostnames to our local HTTP server, including the
  // initial navigation of tabs created by the service worker.
  const site = (host) => origin.replace('127.0.0.1', host);
  const openFixture = (url) => worker.evaluate((url) => chrome.tabs.create({ url, active: false }), url);
  const homeTab = await openFixture(site('www.sample.co.uk') + '/');
  const userTab = await openFixture(site('www.sample.co.uk') + '/?user');
  const other = await openFixture(site('blog.independent.test') + '/');
  const mine = await worker.evaluate((tabId) => chrome.tabs.group({ tabIds: [tabId] }), userTab.id);
  const editorUrl = site('editor.sample.co.uk') + '/md';
  const openedSite = await call('instance', 'open', { url: editorUrl, group_name: 'fallback', automatic_groups: [] })
  const siteGroup = await hello(openedSite.page_id)
  assert.equal(siteGroup.group_name, 'sample.co.uk')
  const same = await call('instance', 'open', {
    url: site('console.sample.co.uk') + '/new', group_name: 'fallback', automatic_groups: [siteGroup.group_id]
  })
  assert.equal((await hello(same.page_id)).group_id, siteGroup.group_id)
  const separate = await call('instance', 'open', {
    url: site('console.sample.co.uk') + '/other', group_name: 'sample.co.uk', automatic_groups: []
  })
  assert.notEqual((await hello(separate.page_id)).group_id, siteGroup.group_id)
  // The page hello and open response may precede the cosmetic tab update.
  for (let i = 0; i < 40 && (await tabs()).find((tab) => tab.id === homeTab.id).groupId === -1; i++) {
    await new Promise((resolve) => setTimeout(resolve, 50));
  }
  const byId = new Map((await tabs()).map((tab) => [tab.id, tab]));
  const editorTab = [...byId.values()].find((tab) => tab.url === editorUrl);
  assert.notEqual(editorTab.groupId, -1);
  assert.equal(byId.get(homeTab.id).groupId, editorTab.groupId);
  assert.equal(byId.get(userTab.id).groupId, mine);
  assert.equal(byId.get(other.id).groupId, -1);
  await worker.evaluate((ids) => chrome.tabs.remove(ids), [homeTab.id, userTab.id, other.id, editorTab.id, ...[...byId.values()].filter((t) => t.url?.startsWith(site('console.sample.co.uk'))).map((t) => t.id)]);

  const capture = await call(first.page_id, 'observe', { capture_id: randomUUID() });
  assert.equal(await active(), foregroundId);
  const click = () => call(first.page_id, 'click', {
    capture_id: capture.capture_id,
    node_id: capture.nodes.find((node) => node.label === 'Apply').node_id,
  });
  assert.equal((await click()).feedback_visible, false);
  assert.equal(await target.locator('#apply').getAttribute('data-clicks'), '1');
  assert.equal(await secondTab.locator('#apply').getAttribute('data-clicks'), null);
  assert.equal(await active(), foregroundId);

  // A remounted field is recoverable only within the original document, form and identity.
  await secondTab.evaluate(() => {
    const field = document.createElement('input');
    field.id = 'delayed';
    field.setAttribute('aria-label', 'Async field');
    field.disabled = true;
    document.body.append(field);
    setTimeout(() => { field.disabled = false; }, 350);
  });
  const ready = await call(second.page_id, 'observe', { capture_id: randomUUID(), wait_for: 'Async field' });
  assert.equal(ready.wait_status, 'ready');
  const field = ready.nodes.find((node) => node.label === 'Async field');
  assert(field && !field.disabled);
  const typeField = (error) => call(second.page_id, 'type', {
    capture_id: ready.capture_id, node_id: field.node_id, text: 'typed just once',
  }, error);
  await secondTab.locator('#delayed').evaluate((old) => {
    const next = old.cloneNode();
    next.disabled = true;
    next.addEventListener('input', () => { next.dataset.count = Number(next.dataset.count || 0) + 1; });
    old.replaceWith(next);
    setTimeout(() => { next.disabled = false; }, 220);
  });
  assert.equal((await typeField()).recovered, true);
  assert.equal(await secondTab.locator('#delayed').getAttribute('data-count'), '1');
  await secondTab.locator('#delayed').evaluate((old) => {
    const changed = old.cloneNode();
    changed.setAttribute('aria-label', 'Different field');
    old.replaceWith(changed);
  });
  await typeField('stale_node');
  await secondTab.locator('#delayed').evaluate((el) => el.remove());
  // A matching control and its readback must survive both the extension and MCP preview limits.
  await secondTab.evaluate(() => {
    const section = document.createElement('section');
    section.id = 'long-form';
    section.innerHTML = '<p>' + 'intro '.repeat(950) + '</p>' +
      '<fieldset disabled>' + '<button>Target field</button>'.repeat(30) + '</fieldset>' +
      '<button>Other</button>'.repeat(400) +
      '<input aria-label="Target field"><output>Late confirmation</output>';
    document.body.append(section);
  });
  const longRead = (args) => call(second.page_id, 'observe', { capture_id: randomUUID(), ...args });
  // Count only the isolated collector result, before the service worker
  // adds frame metadata. A small MCP reply must not hide a full DOM transfer.
  await worker.evaluate(() => {
    const execute = chrome.scripting.executeScript;
    const sizes = new Map();
    globalThis.browserUseFixture.collector = { execute, sizes };
    chrome.scripting.executeScript = async (injection, ...args) => {
      const results = await execute.call(chrome.scripting, injection, ...args);
      const input = injection.args?.[0];
      if (input?.shared && input.captureId && input.options?.includeDom) {
        sizes.set(input.captureId, new TextEncoder().encode(JSON.stringify(results[0].result)).length);
      }
      return results;
    };
  });
  const full = await longRead({});
  assert(full.truncated && !full.nodes.some((node) => node.label === 'Target field' && !node.disabled));
  const late = await longRead({ wait_for: 'target FIELD' });
  assert.equal(late.wait_status, 'ready');
  assert(late.nodes.slice(0, 24).some((node) => node.label === 'Target field' && !node.disabled));
  const confirmation = await longRead({ wait_for: 'Late confirmation' });
  assert.equal(confirmation.wait_status, 'ready');
  assert(confirmation.text.slice(0, 1200).includes('Late confirmation'));
  const focused = await longRead({ query: 'Target field' });
  const bytes = (result) => Buffer.byteLength(JSON.stringify(result));
  const observationBytes = { full: bytes(full), query: bytes(focused) };
  const collectorBytes = await worker.evaluate(([fullId, queryId]) => {
    const { execute, sizes } = globalThis.browserUseFixture.collector;
    chrome.scripting.executeScript = execute;
    delete globalThis.browserUseFixture.collector;
    return { full: sizes.get(fullId), query: sizes.get(queryId) };
  }, [full.capture_id, focused.capture_id]);
  assert(collectorBytes.full > 0 && collectorBytes.full <= observationBytes.full);
  assert(collectorBytes.query > 0 && collectorBytes.query <= observationBytes.query);
  assert(observationBytes.query < observationBytes.full);
  assert.equal(focused.matched_controls, 31);
  assert.equal(focused.nodes.length, 24);
  assert(focused.truncated && focused.nodes.every((node) => node.label === 'Target field'));
  assert.equal(focused.nodes[0].tag, 'input');
  await call(second.page_id, 'type', { capture_id: focused.capture_id, node_id: focused.nodes[0].node_id, text: 'late value' });
  assert.equal(await secondTab.locator('#long-form input').inputValue(), 'late value');
  const readText = await longRead({ query: 'Late confirmation' });
  assert.equal(readText.matched_controls, 0);
  assert(readText.text.includes('Late confirmation') && readText.text.length <= 600);
  const missing = await longRead({ query: 'not on this page' });
  assert.equal(missing.text, '');
  assert.deepEqual(missing.nodes, []);
  // Late, hidden and nested matches share a query. Re-read after a DOM edit.
  await secondTab.evaluate(() => {
    const section = document.createElement('section');
    section.id = 'sparse';
    section.innerHTML = '<ul>' + '<li>Line<button>Inspect</button></li>'.repeat(1200) +
      '<li><label>Lookup   終点 <input></label></li></ul>' +
      '<div hidden><button>Lookup hidden</button></div><button disabled>Lookup disabled</button>' +
      '<span id="label">Lookup label</span><button role="button" aria-labelledby="label"></button>';
    const host = document.createElement('div');
    host.attachShadow({ mode: 'open' }).innerHTML = '<button>Lookup shadow</button>';
    section.prepend(host);
    document.body.append(section);
  });
  const sparse = await longRead({ query: 'lookup' });
  assert.equal(sparse.matched_controls, 4);
  assert.deepEqual(sparse.nodes.map(n => n.label), ['Lookup shadow', 'Lookup 終点', 'Lookup label', 'Lookup disabled']);
  await secondTab.evaluate(() => {
    document.querySelector('#sparse').remove();
  });
  assert.equal((await longRead({ query: 'lookup' })).matched_controls, 0);
  // Pack short multibyte labels up to the UTF-8 budget. Leave only three
  // bytes for a four-byte emoji, then check that a full emoji fits too.
  for (const room of [3, 4]) {
    await secondTab.evaluate((room) => {
      const content = document.createElement('div');
      content.id = 'byte-boundary';
      const label = '条目😀';
      const lineBytes = new TextEncoder().encode(label).length + 1;
      content.innerHTML = ('<p>' + label + '</p>').repeat(1000);
      const pad = 20480 - lineBytes * 1000 - room - 1;
      content.append('x'.repeat(pad - 8) + 'end-here');
      const tail = document.createElement('p');
      tail.textContent = '😀尾部';
      content.append(tail);
      document.body.prepend(content);
    }, room);
    const boundary = await longRead({ query: 'end-here' });
    assert(boundary.truncated && boundary.text.includes('end-here'));
    assert(!boundary.text.includes('\uFFFD') && !boundary.text.includes('尾部'));
    assert.equal(boundary.text.includes('😀'), room === 4);
    await secondTab.locator('#byte-boundary').evaluate(el => el.remove());
  }
  // Drop the collector while the document grant is still live. The next
  // observation must recover its code, see the new DOM and renew handles.
  await worker.evaluate(async (tabId) => {
    await chrome.scripting.executeScript({
      target: { tabId }, world: 'ISOLATED',
      func: () => Reflect.deleteProperty(globalThis, Symbol.for('com.yaklang.browser.context.registry.v1')),
    });
  }, all.find((tab) => tab.url === origin + '/second').id);
  await secondTab.locator('#long-form').evaluate(el => el.prepend('Current text'));
  const summaryRead = await longRead({ detail: 'summary' });
  assert(summaryRead.truncated && summaryRead.text.includes('Current text'));
  assert.deepEqual(summaryRead.nodes, []);
  const lookup = await longRead({ detail: 'summary', query: 'Target field' });
  assert.equal(lookup.matched_controls, 31);
  assert.deepEqual(lookup.nodes, []);
  // Simulate a lost isolated grant between two reads of the same document.
  const revoked = await worker.evaluate(async (tabId) => {
    const [injection] = await chrome.scripting.executeScript({
      target: { tabId }, world: 'ISOLATED',
      func: () => {
        const key = Symbol.for('com.yaklang.browser.use.grant.v1');
        return Reflect.has(globalThis, key) && Reflect.deleteProperty(globalThis, key);
      },
    });
    return injection.result;
  }, all.find((tab) => tab.url === origin + '/second').id);
  assert.equal(revoked, true);
  await call(second.page_id, 'observe', { capture_id: randomUUID() }, 'stale_document');
  await secondTab.locator('#long-form').evaluate((el) => el.remove());
  await secondTab.evaluate(() => {
    const form = document.createElement('form');
    form.id = 'dynamic';
    form.innerHTML = '<input id="replace-me" aria-label="Remount"><select aria-label="Category"><option>Choose</option>' +
      '<optgroup disabled><option>Unavailable</option></optgroup><option value="t">Technology</option>' +
      '<option value="b">Duplicate</option><option value="c">Duplicate</option></select>' +
      '<div contenteditable aria-label="Body"><p>Old <strong>text</strong></p></div>';
    form.querySelector('input').oninput = (e) => {
      const next = e.target.cloneNode();
      next.value = e.target.value;
      form.dataset.edits = String(Number(form.dataset.edits || 0) + 1);
      e.target.replaceWith(next);
    };
    document.body.append(form);
  });
  let fields = await longRead({});
  const set = (label, text, error) => call(second.page_id, 'type', {
    capture_id: fields.capture_id, node_id: fields.nodes.find((node) => node.label === label).node_id, text,
  }, error);
  const menu = fields.nodes.find((node) => node.label === 'Category');
  assert(menu.options.some((option) => option.label === 'Technology'));
  assert(menu.options.find((option) => option.label === 'Unavailable').disabled);
  await set('Category', 'Duplicate', 'ambiguous_option');
  await set('Category', 'Unavailable', 'option_unavailable');
  assert.equal(await secondTab.locator('#dynamic select').inputValue(), 'Choose');
  assert.equal((await set('Category', 'Technology')).value_checked, true);
  assert.equal(await secondTab.locator('#dynamic select').inputValue(), 't');
  assert.equal((await set('Remount', 'once')).recovered, true);
  assert.equal(await secondTab.locator('#dynamic').getAttribute('data-edits'), '1');
  assert.equal((await set('Body', '第一段\n第二段')).value_checked, true);
  assert.deepEqual(await secondTab.locator('#dynamic div p').allInnerTexts(), ['第一段', '第二段']);
  const fill = (...entries) => call(second.page_id, 'fill', {
    capture_id: fields.capture_id, action_id: randomUUID().replaceAll('-', ''),
    fields: entries.map(([label, text]) => ({ node_id: fields.nodes.find((n) => n.label === label).node_id, text })),
  });
  const filled = await fill(['Remount', 'new'], ['Category', 'Technology'], ['Body', '第一行\n第二行']);
  assert.equal(filled.value_checked, true);
  assert.equal(filled.checked_nodes.length, 3);
  assert.deepEqual(await secondTab.locator('#dynamic div p').allInnerTexts(), ['第一行', '第二行']);
  const partial = await fill(['Remount', 'again'], ['Category', 'Unavailable'], ['Body', 'never']);
  assert.equal(partial.status, 'partial');
  assert.equal(partial.reason, 'option_unavailable');
  assert.equal(partial.automatic_replay_allowed, false);
  assert.equal(partial.checked_nodes.length, 1);
  assert.deepEqual(await secondTab.locator('#dynamic div p').allInnerTexts(), ['第一行', '第二行']);
  const richBody = secondTab.locator('#dynamic > div');
  await richBody.evaluate((el) => {
    el.innerHTML = '<p>第一段</p><div contenteditable="false"><img alt="封面"><span>上传中</span></div><p><br></p>';
    el.oninput = () => {
      el.querySelector('span').textContent = '编辑';
      // A rich editor may restore an obsolete cursor when it rebuilds the last paragraph.
      document.getSelection().collapse(el.lastElementChild.firstChild, 1);
    };
  });
  const appended = await call(second.page_id, 'type', {
    capture_id: fields.capture_id, node_id: fields.nodes.find((node) => node.label === 'Body').node_id,
    text: '第二段\n\n第三段', mode: 'append',
  });
  assert.equal(appended.value_checked, true);
  assert.equal(await richBody.locator('img').count(), 1);
  assert.deepEqual(await richBody.locator('p').allTextContents(), ['第一段', '第二段', '', '第三段']);
  assert.equal(await richBody.evaluate((el) => {
    const cursor = document.getSelection().getRangeAt(0).cloneRange();
    cursor.setEndAfter(el.lastElementChild);
    return cursor.toString();
  }), '');
  const beforePartial = await richBody.evaluate((el) => {
    const text = el.lastElementChild.firstChild;
    document.getSelection().setBaseAndExtent(text, 0, text, 1);
    return el.innerHTML;
  });
  await set('Body', '局部更正', 'partial_selection');
  assert.equal(await richBody.innerHTML(), beforePartial);
  const readEditor = (pageId, frameId = 0) => call(pageId, 'observe', {
    capture_id: randomUUID(), detail: 'editor', frame_id: frameId,
  });
  const articleView = await readEditor(second.page_id);
  const article = articleView.editors.find((item) => item.kind === 'body');
  assert.equal(article.empty, false);
  assert.equal(article.images, 1);
  assert.equal(article.truncated, false);
  assert.equal(article.text.trim(), '第一段\n[图片1]\n第二段\n\n第三段');
  fields = articleView;
  await richBody.evaluate((el) => { el.innerHTML = '<p>第一行</p><p>第二行</p>'; });
  await secondTab.locator('#dynamic div').evaluate((el) => {
    el.oninput = () => { el.textContent = el.textContent.replace(/[\r\n]/g, ''); };
  });
  await set('Body', 'Line one\nLine two', 'input_rejected');
  await secondTab.locator('#dynamic').evaluate((el) => el.remove());

  // Make the slot empty for exactly one readback without relying on the
  // background tab's timer resolution. The next read must not edit it again.
  await secondTab.evaluate(() => {
    const container = document.createElement('div');
    const input = document.createElement('input');
    input.id = 'pending-remount';
    input.setAttribute('aria-label', 'Pending remount');
    container.oninput = () => {
      container.dataset.edits = String(Number(container.dataset.edits || 0) + 1);
      const slot = document.createElement('template');
      slot.id = 'pending-slot';
      slot.content.append(input.cloneNode());
      input.replaceWith(slot);
    };
    container.append(input);
    document.body.append(container);
  });
  const pending = await longRead({ query: 'Pending remount' });
  await worker.evaluate(() => {
    const execute = chrome.scripting.executeScript;
    globalThis.browserUseFixture.execute = execute;
    chrome.scripting.executeScript = async (injection, ...args) => {
      const results = await execute.call(chrome.scripting, injection, ...args);
      if (results[0]?.result?.code === 'node_not_actionable') {
        await execute.call(chrome.scripting, {
          target: injection.target, world: 'ISOLATED',
          func: () => {
            const field = document.querySelector('#pending-retry');
            if (!field) return;
            field.disabled = false;
            field.after(document.createTextNode('请拖动滑块完成拼图'));
          },
        });
      }
      if (results[0]?.result?.pendingRemount) {
        await execute.call(chrome.scripting, {
          target: injection.target, world: 'ISOLATED',
          func: () => {
            const slot = document.querySelector('#pending-slot');
            slot.replaceWith(slot.content);
          },
        });
      }
      return results;
    };
  });
  try {
    const receipt = await call(second.page_id, 'type', {
      capture_id: pending.capture_id, node_id: pending.nodes[0].node_id, text: 'kept',
    });
    assert(receipt.value_checked && receipt.recovered);
    assert.equal(await secondTab.locator('#pending-remount').inputValue(), 'kept');
    assert.equal(await secondTab.locator('#pending-remount').evaluate((el) => el.parentElement.dataset.edits), '1');

    // The first edit unmounts the next input. The second unmounts the first
    // during final verification. A changed or duplicate successor must stop.
    for (const variant of ['same', 'renamed', 'duplicate', 'cleared', 'handoff']) {
      await secondTab.evaluate((variant) => {
        const form = document.createElement('form');
        form.id = 'dependent';
        form.innerHTML = '<input id="dep1" aria-label="Dependent one"><input id="dep2" aria-label="Dependent two">';
        form.dataset.events = '';
        form.oninput = ({ target }) => {
          form.dataset.events += target.id;
          const other = form.querySelector(target.id === 'dep1' ? '#dep2' : '#dep1');
          const slot = document.createElement('template');
          slot.id = 'pending-slot';
          const next = other.cloneNode();
          slot.content.append(next);
          if (variant === 'handoff') slot.content.append(document.createTextNode('请拖动滑块完成拼图'));
          if (variant === 'renamed') next.name = 'unrelated';
          if (variant === 'duplicate') slot.content.append(next.cloneNode());
          if (variant === 'cleared' && target.id === 'dep2') next.value = '';
          other.replaceWith(slot);
        };
        document.body.append(form);
      }, variant);
      const view = await longRead({ query: 'Dependent' });
      const fields = view.nodes.map((node) => ({ node_id: node.node_id, text: node.label }));
      const batch = await call(second.page_id, 'fill', {
        action_id: randomUUID().replaceAll('-', ''), capture_id: view.capture_id, fields,
      });
      assert.equal(batch.status, variant === 'same' ? 'applied' : 'partial', variant);
      if (variant === 'same') assert.deepEqual(batch.checked_nodes, fields.map((f) => f.node_id));
      else assert.equal(batch.automatic_replay_allowed, false);
      if (variant === 'handoff') assert.equal(batch.verification_required, 'slider');
      if (variant === 'cleared') assert.deepEqual(batch.unconfirmed_nodes, [fields[0].node_id]);
      const form = secondTab.locator('#dependent');
      assert.equal(await form.getAttribute('data-events'), ['same', 'cleared'].includes(variant) ? 'dep1dep2' : 'dep1');
      await form.evaluate((el) => el.remove());
    }

    // A challenge arriving between attempts must hand off without writing.
    await secondTab.evaluate(() => {
      const slot = document.createElement('div');
      slot.innerHTML = '<input disabled id="pending-retry" aria-label="Blocked edit">';
      document.body.append(slot);
    });
    const blocked = await longRead({ query: 'Blocked edit' });
    const paused = await call(second.page_id, 'type', {
      capture_id: blocked.capture_id, node_id: blocked.nodes[0].node_id, text: 'never',
    });
    assert.equal(paused.verification_required, 'slider');
    const field = secondTab.locator('#pending-retry');
    assert.equal(await field.inputValue(), '');
    await field.evaluate(el => el.parentElement.remove());
  } finally {
    await worker.evaluate(() => {
      chrome.scripting.executeScript = globalThis.browserUseFixture.execute;
      delete globalThis.browserUseFixture.execute;
    });
  }
  await secondTab.locator('#pending-remount').evaluate((el) => el.parentElement.remove());
  const secondTabId = (await tabs()).find(tab => tab.url === secondTab.url()).id
  await verifyLiveTargets(secondTab, second.page_id, call, worker, secondTabId)
  // Switching editors may require trusted activation and change only a child tab.
  await secondTab.bringToFront()
  await secondTab.evaluate(() => {
    const panel = document.createElement('section')
    panel.id = 'switch-editor'
    panel.innerHTML = '<a role="button" style="cursor:pointer">使用 MD 编辑器</a><div contenteditable="true"><p><br></p></div>'
    panel.firstChild.onclick = event => {
      if (!event.isTrusted || !navigator.userActivation.isActive) return
      const modeTab = window.open('about:blank', '_blank')
      setTimeout(() => { modeTab.location.href = '/source-editor?private=never-forward' }, 100)
    }
    document.body.prepend(panel)
  })
  // A cold tab can pass DOM hit testing before its first paint. Hold only
  // the extension's paint timing signal so this also runs on fast machines.
  const holdPaint = hold => worker.evaluate(({ tabId, hold }) => chrome.scripting.executeScript({
    target: { tabId }, world: 'ISOLATED', args: [hold],
    func: hold => {
      if (!hold) return delete performance.getEntriesByType
      const read = performance.getEntriesByType.bind(performance)
      performance.getEntriesByType = type => {
        if (type !== 'paint') return read(type)
        const link = document.querySelector('#switch-editor a')
        if (link.dataset.change) queueMicrotask(() => { link.textContent = 'Other operation' })
        return []
      }
    },
  }), { tabId: secondTabId, hold })
  const switchLink = secondTab.locator('#switch-editor a')
  await switchLink.evaluate(link => {
    link.addEventListener('pointerdown', () => { link.dataset.presses = (link.dataset.presses || '') + '1' })
  })
  await holdPaint(true)
  try {
    for (const error of ['node_not_actionable', 'stale_node']) {
      const cold = await call(second.page_id, 'observe', { capture_id: randomUUID(), detail: 'editor' })
      if (error === 'stale_node') await switchLink.evaluate(link => { link.dataset.change = '1' })
      await call(second.page_id, 'click', { capture_id: cold.capture_id, draft_only: true,
        node_id: cold.nodes.find(n => n.label === '使用 MD 编辑器').node_id,
        action_id: randomUUID().replaceAll('-', '') }, error)
      assert.equal(await switchLink.getAttribute('data-presses'), null)
    }
    await switchLink.evaluate(link => { link.textContent = '使用 MD 编辑器' })
  } finally {
    await holdPaint(false)
  }
  const editView = await call(second.page_id, 'observe', { capture_id: randomUUID(), detail: 'editor' })
  const modeNode = editView.nodes.find(n => n.label === '使用 MD 编辑器')
  assert(modeNode)
  const switchAction = randomUUID().replaceAll('-', '')
  const switched = await call(second.page_id, 'click', { capture_id: editView.capture_id, node_id: modeNode.node_id,
    action_id: switchAction, draft_only: true })
  assert.equal(switched.new_tab, 'observed')
  assert.equal(editView.editor_mode, 'rich_text')
  assert.equal(switched.switch_to, 'markdown')
  assert.equal(switched.switch_target.switch_action_id, switchAction)
  assert.equal(switched.switch_target.url, origin + '/')
  assert(!JSON.stringify(switched).includes('never-forward'))
  assert.equal(await switchLink.textContent(), '使用 MD 编辑器')
  assert.equal(await switchLink.getAttribute('data-presses'), '1')
  const modeTab = context.pages().find(p => p.url().includes('/source-editor?'))
  assert(modeTab)
  const count = context.pages().length
  assert.equal(switched.next_tool, 'browser_open')
  await call('instance', 'open', { ...switched.switch_target, url: origin + '/other' }, 'target_unavailable')
  assert.equal(context.pages().length, count)
  const followed = await call('instance', 'open', switched.switch_target)
  assert.equal(context.pages().length, count)
  assert.equal((await hello(followed.page_id)).group_id, group_id)
  assert.notEqual(followed.page_id, second.page_id)
  const sourceEditor = await call(followed.page_id, 'observe', { capture_id: randomUUID(), detail: 'editor' })
  assert.equal(sourceEditor.editor_mode, 'markdown')
  assert.equal(sourceEditor.editors[0].kind, 'source')
  // A source editor can mirror its single visible break into a hidden
  // line feed and leave an empty block to carry the caret.
  for (const [html, blank] of [
    ['<br>', true],
    ['<div><span><br><span hidden>\n</span></span></div><div></div>', true],
    ['<div><span><br><span style="display:none">\n</span></span></div><div></div>', true],
    ['<div><br><span hidden>existing text</span></div><div></div>', false],
    ['<div><br></div><div>second line</div>', false],
    ['<div><span><br><span hidden>\n</span></span></div><div><img></div>', false],
  ]) {
    await modeTab.locator('pre[contenteditable]').evaluate((el, value) => { el.innerHTML = value }, html)
    const snapshot = await call(followed.page_id, 'observe', { capture_id: randomUUID(), detail: 'editor' })
    const field = snapshot.editors[0]
    assert.equal(field.empty && field.value_matches_view && field.images === 0, blank, html)
  }
  await call('instance', 'open', switched.switch_target, 'target_unavailable')
  assert.equal(context.pages().length, count)
  await modeTab.close()
  await secondTab.bringToFront()
  const prior = await call(second.page_id, 'observe', { capture_id: randomUUID(), detail: 'editor' })
  const staleSwitch = await call(second.page_id, 'click', { capture_id: prior.capture_id, draft_only: true,
    node_id: prior.nodes.find(n => n.label === '使用 MD 编辑器').node_id, action_id: randomUUID().replaceAll('-', '') })
  const changedTab = context.pages().find(p => p.url().includes('/source-editor?'))
  await changedTab.reload()
  await call('instance', 'open', staleSwitch.switch_target, 'target_unavailable')
  assert.equal(context.pages().length, count)
  await changedTab.close()
  await secondTab.locator('#switch-editor').evaluate(el => el.remove())
  // A draft list opens an editor in a new tab. Resolve only the exact
  // same-origin editor route previously observed in this group.
  const author = 'https://author.example.test'
  await context.route(author + '/**', route => route.fulfill({
    contentType: 'text/html; charset=utf-8',
    body: route.request().url() === author + '/library'
      ? '<a style="cursor:pointer" onclick="window.open(\'/compose?id=123\')">编辑草稿</a>'
      : '<div contenteditable="true" aria-label="Article body"><p>Draft body</p></div>'
  }))
  const compose = await call('instance', 'open', { url: author + '/compose', group_id })
  const known = await call(compose.page_id, 'observe', { capture_id: randomUUID(), detail: 'editor' })
  assert(known.editors.some(e => e.kind === 'body'))
  const library = await call('instance', 'open', { url: author + '/library', group_id })
  const listTab = context.pages().find(tab => tab.url() === author + '/library')
  await listTab.bringToFront()
  const list = await call(library.page_id, 'observe', { capture_id: randomUUID(), query: '编辑草稿' })
  const editAction = randomUUID().replaceAll('-', '')
  const editResult = await call(library.page_id, 'click', {
    capture_id: list.capture_id, node_id: list.nodes.find(n => n.label === '编辑草稿').node_id,
    draft_only: true, action_id: editAction
  })
  assert.equal(editResult.draft_editor_url, author + '/compose?id=123')
  assert.equal(editResult.switch_target?.switch_action_id, editAction)
  assert.equal(editResult.switch_target.url, editResult.draft_editor_url)
  const openCount = context.pages().length
  await call('instance', 'open', { ...editResult.switch_target, url: author + '/compose?id=124' }, 'target_unavailable')
  const reopened = await call('instance', 'open', editResult.switch_target)
  assert.equal((await hello(reopened.page_id)).group_id, group_id)
  await call('instance', 'open', editResult.switch_target, 'target_unavailable')
  assert.equal(context.pages().length, openCount)
  // A script-only drafts link needs a trusted click. The return ticket
  // identifies the exact new tab without disclosing its query string.
  await listTab.bringToFront()
  await listTab.evaluate(() => {
    document.body.innerHTML = '<a style="cursor:pointer">More drafts</a>'
    document.querySelector('a').onclick = event => {
      if (event.isTrusted) window.open('/records?view=all')
    }
  })
  const clickLibrary = async error => {
    const view = await call(library.page_id, 'observe', { capture_id: randomUUID(), query: 'More drafts' })
    return call(library.page_id, 'click', {
      capture_id: view.capture_id, node_id: view.nodes[0].node_id, draft_only: true,
      editor_scope: editAction, action_id: randomUUID().replaceAll('-', '')
    }, error)
  }
  const libraryResult = await clickLibrary()
  assert.equal(libraryResult.switch_target?.url, author + '/')
  assert.equal(libraryResult.draft_editor_url, undefined)
  const newList = await call('instance', 'open', libraryResult.switch_target)
  assert.equal((await hello(newList.page_id)).group_id, group_id)
  await listTab.bringToFront()
  await listTab.evaluate(() => { document.querySelector('a').onclick = () => {} })
  assert.equal((await clickLibrary()).new_tab, 'unconfirmed')
  await clickLibrary('draft_check_required')
  for (const tab of context.pages().filter(tab => tab.url().startsWith(author + '/'))) await tab.close()
  // A restored editor has no group. Only the client that actually observed
  // that editor can use it as evidence for a draft-list popup.
  const restored = await call('instance', 'open', { url: author + '/compose' })
  const scope = randomUUID().replaceAll('-', '')
  await call(restored.page_id, 'observe', { detail: 'editor', capture_id: randomUUID(), editor_scope: scope })
  const grouped = await call('instance', 'open', { url: author + '/library', group_id })
  const restoredList = context.pages().find(tab => tab.url() === author + '/library')
  for (const editor_scope of [undefined, randomUUID().replaceAll('-', ''), scope]) {
    await restoredList.bringToFront()
    const view = await call(grouped.page_id, 'observe', { capture_id: randomUUID(), query: '编辑草稿' })
    const openedDraft = context.waitForEvent('page')
    const receipt = await call(grouped.page_id, 'click', {
      capture_id: view.capture_id, node_id: view.nodes.find(n => n.label === '编辑草稿').node_id,
      draft_only: true, action_id: randomUUID().replaceAll('-', ''), editor_scope
    })
    assert.equal(receipt.new_tab, 'observed')
    if (editor_scope === scope) {
      assert.equal(receipt.switch_target?.url, author + '/compose?id=123')
      const attached = await call('instance', 'open', receipt.switch_target)
      assert.equal((await hello(attached.page_id)).group_id, group_id)
      await call('instance', 'open', receipt.switch_target, 'target_unavailable')
    } else {
      assert.equal(receipt.switch_target, undefined)
      assert.equal(receipt.draft_editor_url, undefined)
    }
    const draftTab = await openedDraft
    await draftTab.waitForURL(author + '/compose?id=123')
    await draftTab.close()
  }
  for (const tab of context.pages().filter(tab => tab.url().startsWith(author + '/'))) await tab.close()
  await context.unroute(author + '/**')
  await foreground.bringToFront()
  const timeout = await call(second.page_id, 'observe', { capture_id: randomUUID(), wait_for: 'Never created' });
  assert.equal(timeout.wait_status, 'timeout');
  assert(timeout.nodes.some((node) => node.label === 'Apply'));
  assert.equal(await active(), foregroundId);

  await secondTab.evaluate(() => {
    const form = document.createElement('section');
    form.id = 'verification-fixture';
    const button = document.createElement('button');
    button.textContent = '登录';
    const challenge = document.createElement('p');
    challenge.textContent = '请拖动滑块完成拼图';
    challenge.hidden = true;
    button.addEventListener('click', () => setTimeout(() => { challenge.hidden = false; }, 100));
    form.append(button, challenge);
    document.querySelector('main').append(form);
  });
  const login = await call(second.page_id, 'observe', { capture_id: randomUUID() });
  assert.equal(login.verification_required, undefined);
  const guarded = await call(second.page_id, 'click', {
    capture_id: login.capture_id, node_id: login.nodes.find((node) => node.label === '登录').node_id,
  });
  assert.equal(guarded.verification_required, 'slider');
  assert.equal((await call(second.page_id, 'scroll', { delta_y: 100 })).verification_required, 'slider');
  assert.equal(await active(), foregroundId);
  await secondTab.locator('#verification-fixture').evaluate((form) => form.remove());
  assert.equal((await call(second.page_id, 'check_verification', {})).verification_required, undefined);

  const blank = await context.newPage();
  await blank.bringToFront();
  const blankId = await active();
  const observer = popup.getByRole('switch', { name: '观察模式' });
  assert.equal(await observer.getAttribute('aria-checked'), 'false');
  await observer.evaluate((button) => button.click());
  await observer.and(popup.locator('[aria-checked="true"]')).waitFor();
  assert.equal((await click()).feedback_visible, false);
  assert.equal(await active(), blankId);
  await target.bringToFront();
  assert.equal((await click()).feedback_visible, true);
  assert.equal(await active(), firstTabInfo.id);
  assert.equal(await target.locator('#apply').getAttribute('data-clicks'), '3');
  const outline = target.locator('[data-ytray-action-feedback]');
  await outline.waitFor({ state: 'visible' });
  assert.equal(await outline.evaluate((box) => getComputedStyle(box).borderTopColor), 'rgb(240, 68, 82)');
  if (process.env.YTRAY_OBSERVER_SCREENSHOT) {
    await target.screenshot({ path: process.env.YTRAY_OBSERVER_SCREENSHOT, clip: { x: 0, y: 0, width: 526, height: 135 } });
  }
  assert.equal((await call(first.page_id, 'type', {
    capture_id: capture.capture_id,
    node_id: capture.nodes.find((node) => node.tag === 'input').node_id,
    text: 'Observed input',
  })).feedback_visible, true);
  assert.equal(await target.locator('#marker').inputValue(), 'Observed input');
  const scrolled = await call(first.page_id, 'scroll', { delta_y: 240 });
  assert.equal(scrolled.scroll_y, 240);
  assert.equal(scrolled.feedback_visible, true);
  await call(first.page_id, 'scroll', { delta_y: -240 });
  await call(first.page_id, 'clear_feedback', {});
  const pendingClick = click();
  await outline.waitFor({ state: 'visible' });
  await foreground.bringToFront();
  await pendingClick;
  assert.equal(await target.locator('#apply').getAttribute('data-clicks'), '4');
  assert.equal(await active(), foregroundId);

  await foreground.bringToFront();
  await foreground.locator('#marker').focus();
  await outline.waitFor({ state: 'detached' });
  await worker.evaluate(() => {
    globalThis.browserUseFixture.focusChanges = [];
    chrome.tabs.onActivated.addListener((event) => globalThis.browserUseFixture.focusChanges.push(['tab', event.tabId]));
    chrome.windows.onFocusChanged.addListener((windowId) => globalThis.browserUseFixture.focusChanges.push(['window', windowId]));
  });
  const observe = (pageId) => call(pageId, 'observe', { capture_id: randomUUID() });
  const nodeAction = (pageId, method, observation, label, extra, error) => {
    const node = observation.nodes.find((node) => node.label === label);
    assert(node, `Missing ${label} in ${observation.title}`);
    return call(pageId, method, { capture_id: observation.capture_id, node_id: node.node_id, ...extra }, error);
  };
  const frameworks = [];
  for (const framework of ['plain', 'react', 'vue']) {
    const url = origin + '/' + framework;
    const response = await call('instance', 'open', { url, group_id });
    const page = context.pages().find((entry) => entry.url() === url);
    await page.getByRole('button', { name: 'Save', exact: true }).waitFor();
    frameworks.push({ framework, page, pageId: response.page_id });
  }
  // The three pages run independently, with requests serialized inside each page.
  await Promise.all(frameworks.map(async ({ framework, page, pageId }) => {
    for (let round = 0; round < rounds; round++) {
      const capture = await observe(pageId);
      const message = `${framework} 中文 ✓ ${round}`;
      const notes = `first line\nsecond line ${round}`;
      const priority = round % 2 === 0 ? 'high' : 'low';
      await nodeAction(pageId, 'type', capture, 'Message', { text: message });
      await nodeAction(pageId, 'type', capture, 'Notes', { text: notes });
      await nodeAction(pageId, 'type', capture, 'Priority', { text: priority });
      assert.equal((await nodeAction(pageId, 'click', capture, 'Flag')).feedback_visible, false);
      await nodeAction(pageId, 'click', capture, 'Save');
      assert.deepEqual(JSON.parse(await page.locator('output').textContent()), [message, notes, priority, round % 2 === 0]);
      await nodeAction(pageId, 'scroll', capture, 'Scroll target');
      assert(await page.evaluate(() => scrollY > 300), 'Background node scroll did not move');
      await call(pageId, 'scroll', { delta_y: -5000 });
    }
    const capture = await observe(pageId);
    await nodeAction(pageId, 'click', capture, 'Pointer action');
    assert.equal(await page.locator('#pointer').getAttribute('data-received'), 'pointer');
    const before = context.pages().length;
    await nodeAction(pageId, 'click', capture, 'Cancel link');
    assert.equal(await page.locator('#cancelled').getAttribute('data-received'), 'click');
    assert.equal(context.pages().length, before);
    await nodeAction(pageId, 'type', capture, 'Read only', { text: 'blocked' }, 'node_not_actionable');
    await nodeAction(pageId, 'click', capture, 'Disabled', undefined, 'node_not_actionable');
    await nodeAction(pageId, 'click', capture, 'Replace control');
    await nodeAction(pageId, 'click', capture, 'Replace control', undefined, 'stale_node');
  }));
  const pageId = frameworks[0].pageId;
  const linkCapture = await observe(pageId);
  const linkAction = randomUUID().replaceAll('-', '');
  const [opened, linkResult] = await Promise.all([
    context.waitForEvent('page'),
    nodeAction(pageId, 'click', linkCapture, 'Open another tab', { action_id: linkAction }),
  ]);
  await opened.waitForURL(origin + '/destination');
  assert(linkResult.opened_page_id);
  assert.equal((await hello(linkResult.opened_page_id)).opener_action_id, linkAction);
  assert.equal((await hello(linkResult.opened_page_id)).group_id, group_id);
  assert.equal((await observe(linkResult.opened_page_id)).url, origin + '/destination');
  assert.equal(await active(), foregroundId);
  assert.equal(await foreground.evaluate(() => document.activeElement?.id), 'marker');
  assert.deepEqual(await worker.evaluate(() => globalThis.browserUseFixture.focusChanges), []);

  const auxiliaryUrl = origin + '/auxiliary';
  const auxiliary = await worker.evaluate((url) => chrome.windows.create({ url, focused: false }), auxiliaryUrl);
  assert(auxiliary?.id);
  await foreground.bringToFront();
  const auxiliaryPage = await worker.evaluate(async (url) => {
    const { hellos } = globalThis.browserUseFixture;
    for (let attempt = 0; attempt < 60; attempt++) {
      const page = [...hellos].find(([key, hello]) => key !== 'instance' && hello.url === url);
      if (page) return page[0];
      await new Promise((resolve) => setTimeout(resolve, 50));
    }
  }, auxiliaryUrl);
  assert(auxiliaryPage, 'The active tab in the second window was not shared');
  await worker.evaluate((windowId) => chrome.windows.update(windowId, { state: 'minimized' }), auxiliary.id);
  await worker.evaluate(() => { globalThis.browserUseFixture.focusChanges = []; });
  const minimized = await observe(auxiliaryPage);
  assert.equal((await nodeAction(auxiliaryPage, 'click', minimized, 'Apply')).feedback_visible, false);
  const secondWindow = await worker.evaluate((windowId) => chrome.windows.get(windowId), auxiliary.id);
  assert.equal(secondWindow.state, 'minimized');
  assert.equal(secondWindow.focused, false);
  assert.equal(await active(), foregroundId);
  assert.deepEqual(await worker.evaluate(() => globalThis.browserUseFixture.focusChanges), []);

  await observer.evaluate((button) => button.click());
  const checkPage = frameworks[0];
  const observed = await observe(checkPage.pageId);
  const receiptText = 'Receipt fixture 中文';
  await nodeAction(checkPage.pageId, 'type', observed, 'Message', { text: receiptText });
  const actionId = randomUUID().replaceAll('-', '');
  await nodeAction(checkPage.pageId, 'click', observed, 'Save', { action_id: actionId });
  const verify = async (id, expected_text, expected_request) => {
    const deadline = Date.now() + 3_000;
    while (true) {
      const result = await call(checkPage.pageId, 'verify', { action_id: id, expected_text, expected_request });
      if (result.status !== 'pending' || Date.now() >= deadline) return result;
      await new Promise((resolve) => setTimeout(resolve, 120));
    }
  };
  assert.equal((await verify(actionId, receiptText)).status, 'verified');
  const unchanged = randomUUID().replaceAll('-', '');
  await nodeAction(checkPage.pageId, 'click', observed, 'Save', { action_id: unchanged });
  assert.equal((await verify(unchanged, receiptText)).reason, 'condition_preexisting');
  const preview = await call(checkPage.pageId, 'preview_state', { action_id: actionId });
  assert(preview.target_id);
  assert(preview.bounds.width > 0 && preview.bounds.width < 1);

  await checkPage.page.evaluate(() => {
    const scenario = document.createElement('section');
    scenario.innerHTML = `
      <button>Unavailable API</button><button>Optimistic API</button><button>Interrupted API</button>
      <output id="network-result"></output>
      <label>Trust input <input id="trust-input"></label>
      <label>Reset input <input id="reset-input"></label>
      <label>Volume <input id="volume" type="range" min="0" max="10" step="0.5" value="4"></label>
      <label>Locked <input type="range" disabled></label>
      <div contenteditable="true" aria-label="Rich editor" id="rich"><strong>ab</strong><em>cd</em></div>`;
    document.body.prepend(scenario);
    const paths = ['/workflow-unavailable', '/workflow-optimistic', '/workflow-interrupted'];
    Array.from(scenario.querySelectorAll('button')).forEach((button, index) => {
      button.addEventListener('click', () => {
        scenario.querySelector('output').textContent = button.textContent + ' page success';
        void fetch(paths[index], { method: 'POST' }).catch(() => undefined);
      });
    });
    const trusted = document.querySelector('#trust-input');
    trusted.addEventListener('input', event => {
      if (event.isTrusted) trusted.dataset.accepted = trusted.value;
    });
    trusted.addEventListener('beforeinput', event => {
      if (event.data === 'reject-by-page') event.preventDefault();
    });
    const reset = document.querySelector('#reset-input');
    reset.addEventListener('input', () => setTimeout(() => { reset.value = ''; }, 30));
  });
  const probe = await observe(checkPage.pageId);
  for (const [label, path, status, reason, http] of [
    ['Unavailable API', '/workflow-unavailable', 'failed', 'http_error', 503],
    ['Optimistic API', '/workflow-optimistic', 'observed', 'readback_required', 200],
    ['Interrupted API', '/workflow-interrupted', 'unverified', 'request_interrupted', undefined],
  ]) {
    const id = randomUUID().replaceAll('-', '');
    await nodeAction(checkPage.pageId, 'click', probe, label, { action_id: id });
    const result = await verify(id, label + ' page success', { method: 'POST', path });
    assert.equal(result.status, status);
    assert.equal(result.reason, reason);
    assert.equal(result.http_status, http);
    assert.equal(result.dom_changed, true);
  }
  await nodeAction(checkPage.pageId, 'type', probe, 'Reset input', { text: 'transient' }, 'input_rejected');
  const native = await nodeAction(checkPage.pageId, 'type', probe, 'Trust input', { text: '中文 ✓', input_method: 'native' });
  assert.equal(native.input_method, 'native');
  assert.equal(native.value_checked, true);
  assert.equal(await checkPage.page.locator('#trust-input').getAttribute('data-accepted'), '中文 ✓');
  await nodeAction(checkPage.pageId, 'type', probe, 'Trust input',
    { text: 'reject-by-page', input_method: 'native' }, 'input_rejected');

  const volume = checkPage.page.locator('#volume');
  assert.deepEqual(probe.nodes.find((n) => n.label === 'Volume').range, { min: '0', max: '10', step: '0.5', value: '4' });
  await volume.evaluate((element) => {
    element.addEventListener('change', () => { element.dataset.changes = String(Number(element.dataset.changes || 0) + 1) });
  });
  for (const text of ['11', '3.1', '5.', '', 'bad']) {
    await nodeAction(checkPage.pageId, 'type', probe, 'Volume', { text }, 'invalid_range_value');
  }
  assert.equal(await volume.inputValue(), '4');
  assert.equal(await volume.getAttribute('data-changes'), null);
  await nodeAction(checkPage.pageId, 'type', probe, 'Locked', { text: '5' }, 'node_not_actionable');
  const adjusted = await nodeAction(checkPage.pageId, 'type', probe, 'Volume', { text: '6.50' });
  assert.equal(adjusted.value_checked, true);
  assert.equal(adjusted.range_value, '6.5');
  assert.equal(await volume.inputValue(), '6.5');
  assert.equal(await volume.getAttribute('data-changes'), '1');
  assert.equal(await active(), foregroundId);

  const editor = checkPage.page.locator('#rich');
  await editor.evaluate((element) => {
    element.focus({ preventScroll: true });
    const range = document.createRange();
    range.setStart(element.querySelector('strong').firstChild, 1);
    range.collapse(true);
    const selection = document.getSelection();
    selection.removeAllRanges();
    selection.addRange(range);
  });
  await nodeAction(checkPage.pageId, 'type', probe, 'Rich editor', { text: '中', mode: 'insert' });
  assert.equal(await editor.locator('strong').textContent(), 'a中b');
  assert.equal(await editor.locator('em').textContent(), 'cd');
  await nodeAction(checkPage.pageId, 'type', probe, 'Rich editor', { text: '追加', mode: 'append' });
  assert.equal(await editor.textContent(), 'a中bcd追加');
  assert.equal(await editor.locator('strong').textContent(), 'a中b');

  const cdp = await context.newCDPSession(checkPage.page);
  await checkPage.page.locator('#trust-input').evaluate((element) => element.focus({ preventScroll: true }));
  await cdp.send('Input.imeSetComposition', { text: 'shi', selectionStart: 3, selectionEnd: 3 });
  await nodeAction(checkPage.pageId, 'type', probe, 'Trust input', { text: 'other' }, 'input_composition_active');
  await cdp.send('Input.insertText', { text: '是' });
  await checkPage.page.waitForFunction(() => document.querySelector('#trust-input').value.endsWith('是'));
  await checkPage.page.locator('#trust-input').evaluate((element) => element.blur());
  await cdp.detach();
  await nodeAction(checkPage.pageId, 'type', probe, 'Trust input', { text: '', input_method: 'native' });
  assert.equal(await checkPage.page.locator('#trust-input').inputValue(), '');

  for (const { framework, page, pageId } of frameworks.slice(1)) {
    const capture = await observe(pageId);
    const text = `${framework} 原生输入\n下一行`;
    await nodeAction(pageId, 'type', capture, 'Notes', { text, input_method: 'native' });
    await nodeAction(pageId, 'click', capture, 'Save');
    assert.equal(JSON.parse(await page.locator('output').textContent())[1], text);
  }

  await checkPage.page.evaluate(() => {
    const button = document.createElement('button');
    button.textContent = 'Update URL';
    button.onclick = () => history.pushState({}, '', '?changed=1');
    document.body.prepend(button);
  });
  const navigation = randomUUID().replaceAll('-', '');
  await nodeAction(checkPage.pageId, 'click', await observe(checkPage.pageId), 'Update URL', { action_id: navigation });
  await checkPage.page.waitForURL(origin + '/plain?changed=1');
  await new Promise((resolve) => setTimeout(resolve, 700));
  const newUrl = await call(checkPage.pageId, 'verify', { action_id: navigation, expected_url: origin + '/plain?changed=1' });
  assert.equal(newUrl.status, 'verified');
  assert.equal(newUrl.url_changed, true);

  const draftPage = await verifyBrowserFiles({ origin, context, call, hello, observe, nodeAction, group_id });
  const embeddedUrl = origin + '/embedded';
  const embedded = await call('instance', 'open', { url: embeddedUrl, group_id });
  const embeddedPage = context.pages().find((entry) => entry.url() === embeddedUrl);
  const form = embeddedPage.frameLocator('iframe[title="Application"]');
  await form.getByRole('button', { name: 'Prepare application' }).waitFor();
  const outer = await observe(embedded.page_id);
  assert.deepEqual(outer.frames.map((frame) => frame.url), [origin + '/embedded-form']);
  assert(!outer.nodes.some((node) => node.label === 'Applicant'));
  const tab = (await tabs()).find((tab) => tab.url === embeddedUrl);
  const otherFrame = await worker.evaluate(async (tabId) =>
    (await chrome.webNavigation.getAllFrames({ tabId })).find((frame) => frame.url.startsWith('http://localhost:'))?.frameId, tab.id);
  assert(otherFrame);
  await embeddedPage.evaluate(() => {
    const blank = document.createElement('iframe');
    blank.id = 'inline-editor';
    document.body.appendChild(blank);
    blank.contentDocument.body.contentEditable = 'true';
    blank.contentDocument.body.setAttribute('aria-label', '正文');
    blank.contentDocument.body.style.minHeight = '60px';
    const hidden = document.createElement('iframe');
    hidden.id = 'hidden-editor';
    hidden.hidden = true;
    document.body.appendChild(hidden);
    hidden.contentDocument.body.contentEditable = 'true';
    const sandbox = document.createElement('iframe');
    sandbox.sandbox = 'allow-same-origin';
    sandbox.id = 'sandbox-editor';
    document.body.appendChild(sandbox);
    sandbox.contentDocument.body.contentEditable = 'true';
  });
  const inline = (await readEditor(embedded.page_id)).frames.filter((frame) => frame.editable_body);
  assert.equal(inline.length, 1);
  const blankState = await readEditor(embedded.page_id, inline[0].frame_id);
  assert.equal(blankState.editors[0].empty, true);
  await nodeAction(embedded.page_id, 'type', blankState, '正文', { text: '新段落' });
  const reread = await readEditor(embedded.page_id, inline[0].frame_id);
  assert.equal(reread.editors[0].text.trim(), '新段落');
  // Rich text editors can build a fresh document inside the same empty iframe.
  await embeddedPage.evaluate(() => {
    const doc = document.getElementById('inline-editor').contentDocument;
    doc.open();
    doc.write('<!doctype html><body aria-label="富文本正文" contenteditable="true" style="min-height:60px"><p><br></p></body>');
    doc.close();
  });
  const built = await readEditor(embedded.page_id);
  assert.ok(built.editor_frames.includes('inherited_editor'))
  assert.ok(built.editor_frames.includes('hidden'))
  assert.ok(built.editor_frames.includes('sandboxed'))
  assert.ok(built.editor_frames.includes('unavailable'))
  const builtEditors = built.frames.filter((frame) => frame.editable_body);
  assert.equal(builtEditors.length, 1, JSON.stringify(built.frames));
  const written = await readEditor(embedded.page_id, builtEditors[0].frame_id);
  assert.equal(written.editors[0].empty, true);
  await nodeAction(embedded.page_id, 'type', written, '富文本正文', { text: '完整正文' });
  const savedEditorBody = await readEditor(embedded.page_id, builtEditors[0].frame_id);
  assert.equal(savedEditorBody.editors[0].text.trim(), '完整正文');
  await embeddedPage.evaluate(() => ['inline-editor', 'hidden-editor', 'sandbox-editor'].forEach((id) => document.getElementById(id).remove()));
  await call(embedded.page_id, 'observe', { frame_id: inline[0].frame_id, capture_id: randomUUID() }, 'frame_unavailable');
  await call(embedded.page_id, 'observe', { frame_id: otherFrame, capture_id: randomUUID() }, 'frame_unavailable');
  const observeForm = () => call(embedded.page_id, 'observe', { frame_id: outer.frames[0].frame_id, capture_id: randomUUID() });
  const formState = await observeForm();
  assert.equal(formState.frame_id, outer.frames[0].frame_id);
  assert(!outer.nodes.some((node) => node.webmcp));
  assert.deepEqual(formState.nodes.filter((node) => node.webmcp).map((node) => [node.webmcp.name, node.label]),
    [['embedded_field', 'Applicant']]);
  await nodeAction(embedded.page_id, 'type', formState, 'Applicant', { text: '中文测试' });
  await nodeAction(embedded.page_id, 'click', formState, 'Prepare application');
  await nodeAction(embedded.page_id, 'click', formState, 'Prepare application', undefined, 'stale_node');
  const modal = await observeForm();
  await nodeAction(embedded.page_id, 'click', modal, 'Prepare application', undefined, 'node_obscured');
  await embeddedPage.evaluate(() => {
    const cover = document.createElement('div');
    cover.id = 'cover';
    cover.style.cssText = 'position:fixed;inset:0;background:#0003;z-index:10';
    document.body.append(cover);
  });
  await nodeAction(embedded.page_id, 'click', modal, 'Confirm application', undefined, 'node_obscured');
  assert.equal(await form.locator('output').textContent(), '');
  const submittedId = randomUUID().replaceAll('-', '');
  const submission = nodeAction(embedded.page_id, 'click', modal, 'Confirm application', { action_id: submittedId });
  await new Promise((resolve) => setTimeout(resolve, 200));
  await embeddedPage.locator('#cover').evaluate((cover) => cover.remove());
  await submission;
  assert.equal(await form.locator('output').textContent(), 'Application 中文测试 #1');
  const checked = await call(embedded.page_id, 'verify', {
    action_id: submittedId,
    expected_text: 'Application 中文测试 #1',
    expected_request: { method: 'POST', path: '/workflow-unavailable' },
  });
  assert.equal(checked.status, 'failed');
  assert.equal(checked.http_status, 503);
  const outerScroll = await embeddedPage.evaluate(() => scrollY);
  assert((await call(embedded.page_id, 'scroll', { delta_y: 45 })).scroll_y > 0);
  assert.equal(await embeddedPage.evaluate(() => scrollY), outerScroll);
  const embeddedDocument = embeddedPage.frames().find((frame) => frame.url() === origin + '/embedded-form');
  await embeddedPage.locator('iframe[title="Application"]').evaluate((element) => { element.src = '/embedded-form?second=1'; });
  await embeddedDocument.waitForURL(origin + '/embedded-form?second=1');
  await nodeAction(embedded.page_id, 'click', modal, 'Confirm application', undefined, 'stale_node');

  // The inner document can survive a parent history transition. Disallow
  // actions from the old frame chain, then re-observe in the new context.
  const parent = embeddedPage.frames().find((frame) => frame.url() === origin + '/embedded-form?second=1');
  await parent.evaluate(() => {
    const frame = document.createElement('iframe');
    frame.src = '/embedded-form?depth=2';
    document.body.prepend(frame);
  });
  const child = embeddedPage.frameLocator('iframe[title="Application"]').frameLocator('iframe[src$="depth=2"]');
  await child.getByRole('button', { name: 'Prepare application' }).waitFor();
  const nested = (await observe(embedded.page_id)).frames.find((frame) => frame.url.endsWith('?depth=2'));
  assert.equal(nested.parent_frame_id, outer.frames[0].frame_id);
  const read = () => call(embedded.page_id, 'observe', { frame_id: nested.frame_id, capture_id: randomUUID() });
  const old = await read();
  await parent.evaluate(() => history.replaceState({}, '', '?new-parent'));
  await nodeAction(embedded.page_id, 'type', old, 'Applicant', { text: 'wrong' }, 'stale_node');
  assert.equal(await child.getByLabel('Applicant').inputValue(), '');
  const leaf = embeddedPage.frames().find((frame) => frame.url().endsWith('?depth=2'));
  await leaf.evaluate(() => {
    const panel = document.createElement('section');
    document.body.prepend(panel);
    const tree = panel.attachShadow({ mode: 'open' });
    tree.innerHTML = '<div></div><div></div>';
    [...tree.children].forEach((host, index) => {
      const root = host.attachShadow({ mode: 'open' });
      root.innerHTML = '<div id="stable"><div id="wrapper"><div id="editor" contenteditable aria-label="Editor ' + index + '">initial</div></div></div>';
      const wrapper = root.getElementById('wrapper');
      root.getElementById('editor').oninput = () => {
        const next = wrapper.cloneNode(true);
        wrapper.remove();
        setTimeout(() => root.getElementById('stable').append(next), 30);
      };
    });
  });
  const doc = await read();
  const outcome = await nodeAction(embedded.page_id, 'type', doc, 'Editor 0', { text: 'nested' });
  assert.equal(outcome.recovered, true);
  assert.equal(await child.locator('[aria-label="Editor 1"]').textContent(), 'initial');
  await nodeAction(embedded.page_id, 'type', doc, 'Editor 0', { text: 'again' }, 'stale_node');

  assert.equal(await active(), foregroundId);
  assert.equal(await foreground.evaluate(() => document.activeElement?.id), 'marker');
  assert.deepEqual(await worker.evaluate(() => globalThis.browserUseFixture.focusChanges), []);
  await verifyDraftPaste(call, draftPage);
  await target.bringToFront();
  await target.locator('#apply').evaluate((button) => {
    const filled = document.createElement('div');
    filled.style.cssText = 'position:absolute;top:100px;left:-10000px';
    for (let i = 0; i < 420; i++) filled.append(document.createElement('button'));
    button.before(filled);
  });
  assert(!(await observe(first.page_id)).nodes.some((node) => node.label === 'Apply'));
  const start = await popup.evaluate((tabId) => chrome.runtime.sendMessage({ action: 'browser-use.selection.start', payload: { tabId } }), firstTabInfo.id);
  assert.equal(start.ok, true, start.error);
  await target.locator('ytray-element-picker').waitFor({ state: 'attached' });
  await target.locator('#apply').click();
  assert.equal(await target.locator('#apply').getAttribute('data-clicks'), '4', 'Selecting should not dispatch a click to the site');
  const selection = await worker.evaluate(async (pageId) => {
    const { selections } = globalThis.browserUseFixture;
    for (let attempt = 0; attempt < 40 && !selections.has(pageId); attempt++)
      await new Promise((resolve) => setTimeout(resolve, 50));
    return selections.get(pageId);
  }, first.page_id);
  assert.equal(selection?.label, 'Apply');
  const picked = await call(first.page_id, 'observe_selection', { selection_id: selection.id, capture_id: randomUUID() });
  assert.equal(picked.selected_node.label, 'Apply');
  assert.equal(picked.nodes[0].node_id, picked.selected_node.node_id);
  await target.locator('#apply').evaluate((button) => button.replaceWith(button.cloneNode(true)));
  await call(first.page_id, 'observe_selection', { selection_id: selection.id, capture_id: randomUUID() }, 'stale_selection');
  if (multiplex) {
    // Revoking one channel must leave the instance and siblings connected.
    const stopped = await popup.evaluate((tabId) => chrome.runtime.sendMessage({
      action: 'browser-use.share.stop', payload: { tabId },
    }), firstTabInfo.id);
    assert.equal(stopped.ok, true);
    assert.equal(await worker.evaluate((id) => globalThis.browserUseFixture.ports.has(id), first.page_id), false);
    await observe(embedded.page_id);
    const previous = await hello(embedded.page_id);
    await worker.evaluate((tabId) => {
      const fixture = globalThis.browserUseFixture;
      const original = chrome.webNavigation.getFrame.bind(chrome.webNavigation);
      // Fire unrelated tab events while the old document is being checked.
      // A second restore would collide with the first and revoke its grant.
      fixture.resumeChecks = 0;
      chrome.webNavigation.getFrame = async (target) => {
        const frame = await original(target);
        if (target.tabId === tabId && target.frameId === 0 && ++fixture.resumeChecks === 1) {
          await chrome.tabs.create({ active: false, url: 'about:blank' });
          await new Promise((resolve) => setTimeout(resolve, 200));
        }
        return frame;
      };
      fixture.interrupt();
    }, tab.id);
    await secondTab.evaluate(() => history.pushState({}, '', '?changed-during-disconnect'));
    const restored = await worker.evaluate(async (channel) => {
      const { ports, hellos } = globalThis.browserUseFixture;
      for (let i = 0; i < 140; i++) {
        const entry = [...hellos].find(([key, input]) => ports.has(key) && input.resume_channel === channel);
        if (entry) return entry;
        await new Promise((resolve) => setTimeout(resolve, 50));
      }
    }, previous.channel);
    assert.equal(await worker.evaluate(() => globalThis.browserUseFixture.resumeChecks), 1);
    assert(restored);
    assert.notEqual(restored[0], embedded.page_id);
    assert.notEqual(restored[1].channel, previous.channel);
    assert.equal(restored[1].group_id, previous.group_id);
    await observe(restored[0]);
    const live = await worker.evaluate(() => {
      const { ports, hellos } = globalThis.browserUseFixture;
      return [...ports.keys()].map((key) => hellos.get(key).url);
    });
    assert(!live.includes(target.url()));
    assert(!live.includes(secondTab.url()));
  }
  console.log(JSON.stringify({ frameworks: frameworks.map(({ framework }) => framework), rounds, requests: calls, observationBytes, collectorBytes, unexpectedFocusEvents: 0 }));
} finally {
  await context?.close();
  await close();
  await rm(profile, { recursive: true, force: true });
}
