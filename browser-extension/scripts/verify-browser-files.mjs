import assert from 'node:assert/strict';
import { readFile } from 'node:fs/promises';
import { createHash, randomUUID } from 'node:crypto';

const reference = () => randomUUID().replaceAll('-', '');

export async function verifyBrowserFiles({ origin, context, call, hello, observe, nodeAction, group_id }) {
  const url = origin + '/draft';
  const { page_id: pageId } = await call('instance', 'open', { url, group_id });
  const page = context.pages().find((entry) => entry.url() === url);
  assert.equal((await hello(pageId)).file_transfer, true);
  assert.equal((await hello(pageId)).append_input, true);
  let first = await observe(pageId);
  const cover = first.nodes.find((node) => node.label === 'Cover');
  assert(cover.file_input.via_label);
  assert.equal(cover.file_input.accept, 'image/*');
  assert.equal(cover.file_input.multiple, false);
  assert(!first.nodes.some((node) => node.label === 'Hidden'));
  const send = async (name, mime, bytes, reset, captureId = first.capture_id) => {
    const id = reference();
    for (let offset = 0; offset < bytes.length; offset += 147456) {
      const chunk = bytes.subarray(offset, offset + 147456);
      const params = { capture_id: captureId, file_id: id, name, mime, offset, size: bytes.length,
        data: chunk.toString('base64'), reset: reset && offset === 0 };
      if (offset) await call(pageId, 'file_chunk', { ...params, offset: offset - 1 }, 'invalid_arguments');
      assert.equal((await call(pageId, 'file_chunk', params)).received, offset + chunk.length);
    }
    return id;
  };
  // Optional wall-clock regression on a regular file input. No draft state,
  // patched clock, altered grant duration or site integration.
  if (process.env.YTRAY_BROWSER_USE_REAL_EXPIRY === '1') {
    const changes = await page.evaluateHandle(() => {
      const files = []
      const input = document.querySelector('input[multiple]')
      input.addEventListener('change', () => files.push(input.files[0].name))
      return files
    })
    const grant = async (name, reset) => send(name, 'text/plain', Buffer.from(name), reset, (await observe(pageId)).capture_id)
    const deliver = async (id, error) => nodeAction(pageId, 'set_files', await observe(pageId), 'Attachments',
      { action_id: reference(), file_ids: [id], mode: 'input' }, error)
    const a = await grant('a.txt', true)
    const b = await grant('b.txt', false)
    const start = Date.now()
    await deliver(a)
    while (Date.now() - start < 602000) {
      await new Promise(resolve => setTimeout(resolve, 15000))
      // Keep the mock native peer alive while the real file grant expires.
      await context.serviceWorkers()[0].evaluate(() => chrome.runtime.getManifest().version)
    }
    await deliver(b, 'files_expired')
    const renewed = await grant('b.txt', true)
    assert.notEqual(renewed, b)
    await deliver(b, 'files_expired')
    await deliver(renewed)
    assert.deepEqual(await changes.jsonValue(), ['a.txt', 'b.txt'])
    await changes.dispose()
    await page.reload()
    first = await observe(pageId)
  }
  const png = await readFile(new URL('../../assets/app-icon/YTray.png', import.meta.url));
  let image = await send('插图 01.png', 'image/png', png, true)
  const note = await send('notes.txt', 'text/plain', Buffer.from('说明'), false);
  const setFiles = (capture, label, ids, mode = 'input', error) => nodeAction(pageId, 'set_files', capture, label,
    { action_id: reference(), file_ids: ids, mode }, error);
  await setFiles(first, 'Cover', [note], 'input', 'file_type_mismatch');
  await setFiles(first, 'Cover', [image, note], 'input', 'file_target_mismatch');
  await setFiles(first, 'Blocked', [image], 'input', 'node_not_actionable');
  await setFiles(first, 'Cover', [reference()], 'input', 'files_expired');
  const second = await observe(pageId);
  await setFiles(first, 'Cover', [image], 'input', 'stale_node');
  const { page_id: other } = await call('instance', 'open', { url: url + '?other', group_id });
  await nodeAction(other, 'set_files', await observe(other), 'Cover', { file_ids: [image], action_id: reference() }, 'files_expired');
  assert.equal(await page.locator('#cover').evaluate((el) => el.files.length), 0);
  const result = await setFiles(second, 'Cover', [image]);
  assert.equal(result.status, 'dispatched');
  assert(result.selected && result.requires_verification);
  assert(!JSON.stringify(result).includes('插图'));
  assert.equal((await setFiles(second, 'Attachments', [image, note])).file_count, 2);
  assert.equal((await setFiles(second, 'Editor', [image], 'paste')).handled, true);
  assert.equal((await setFiles(second, 'Drop here', [note], 'drop')).handled, true);
  assert.equal(await page.locator('#feedback').textContent(), '插图 01.png + notes.txt');
  const updated = await observe(pageId);
  assert.equal(updated.nodes.find((node) => node.label === 'Attachments').file_input.selected_count, 2);
  const picker = await page.evaluateHandle(() => {
    const box = document.createElement('section')
    box.innerHTML = '<button type="button">选择图片</button><input hidden type="file" accept="image/*"><input hidden type="file">'
    document.body.prepend(box)
    const [image] = box.querySelectorAll('input')
    const button = box.querySelector('button')
    button.onclick = () => {
      image.click()
    }
    image.onchange = () => { box.dataset.received = String(image.files.length) }
    return box
  })
  const trigger = () => observe(pageId).then(view => nodeAction(pageId, 'click', view, '选择图片', { action_id: reference(), draft_only: true }))
  await setFiles(await observe(pageId), '选择图片', [image], 'input', 'file_target_mismatch')
  await trigger()
  const associated = await observe(pageId)
  assert.equal(associated.nodes.find(n => n.label === '选择图片').file_input?.via_button, true)
  await setFiles(associated, '选择图片', [note], 'input', 'file_type_mismatch')
  assert.equal((await setFiles(associated, '选择图片', [image])).selected, true)
  assert.equal(await picker.evaluate(box => box.dataset.received), '1')
  await setFiles(associated, '选择图片', [image], 'input', 'file_target_mismatch')
  await trigger()
  const replaced = await observe(pageId)
  await picker.evaluate(box => {
    const field = box.querySelector('input')
    field.replaceWith(field.cloneNode())
  })
  await setFiles(replaced, '选择图片', [image], 'input', 'file_target_mismatch')
  await picker.evaluate(box => {
    box.querySelector('button').onclick = () => box.querySelectorAll('input').forEach(input => input.click())
  })
  await trigger()
  await setFiles(await observe(pageId), '选择图片', [image], 'input', 'file_target_mismatch')
  // A file picker can cover the button itself instead of being opened by JS.
  await picker.evaluate(box => {
    box.innerHTML = '<button type="button" style="position:relative">选择图片' +
      '<input type="file" accept="image/*" style="position:absolute;inset:0;width:100%;height:100%;opacity:0"></button>'
    const input = box.querySelector('input')
    box.dataset.received = '0'
    input.onchange = () => { box.dataset.received = String(input.files.length) }
  })
  await trigger()
  const overlayView = await observe(pageId)
  assert.equal(overlayView.nodes.find(n => n.label === '选择图片').file_input?.via_button, true, 'overlaid file input')
  await picker.evaluate(box => { box.querySelector('input').style.pointerEvents = 'none' })
  await setFiles(overlayView, '选择图片', [image], 'input', 'file_target_mismatch')
  assert.equal(await picker.evaluate(box => box.dataset.received), '0')
  await trigger()
  await setFiles(await observe(pageId), '选择图片', [image], 'input', 'file_target_mismatch')
  await picker.evaluate(box => { box.querySelector('input').style.pointerEvents = 'auto' })
  await trigger()
  assert.equal((await setFiles(await observe(pageId), '选择图片', [image])).selected, true)
  assert.equal(await picker.evaluate(box => box.dataset.received), '1')
  await picker.evaluate(box => { box.innerHTML = '<input type="file">' })
  await picker.evaluate(box => {
    box.setAttribute('role', 'dialog')
    box.insertAdjacentHTML('afterbegin', '<i class="icon-close" style="display:inline-block;cursor:pointer;width:20px;height:20px"></i>' +
      '<span class="close" style="cursor:pointer">删除</span><button type="submit" class="close">发布</button>')
    box.querySelector('i').onclick = () => { box.hidden = true }
  })
  const closeView = await call(pageId, 'observe', { capture_id: reference(), query: '关闭' })
  assert.equal(closeView.nodes.length, 1)
  assert.equal(closeView.nodes[0].label, '关闭上传窗口')
  await nodeAction(pageId, 'click', closeView, '关闭上传窗口', { action_id: reference(), draft_only: true })
  assert.equal(await picker.evaluate(box => box.hidden), true)
  await picker.evaluate(box => {
    box.hidden = false
    box.removeAttribute('role')
    box.className = 'example-modal'
    box.innerHTML = '<input type="file"><button class="modal-close" style="cursor:pointer">×</button>' +
      '<form><button class="modal-close" style="cursor:pointer">×</button></form>' +
      '<button type="submit" class="modal-close" style="cursor:pointer">×</button>' +
      '<button style="cursor:pointer">×</button><button class="close" aria-label="删除">×</button>'
    box.querySelector('button').onclick = () => { box.hidden = true }
  })
  const iconView = await call(pageId, 'observe', { capture_id: reference(), query: '关闭' })
  assert.equal(iconView.nodes.length, 1)
  await nodeAction(pageId, 'click', iconView, '关闭上传窗口', { action_id: reference(), draft_only: true })
  assert.equal(await picker.evaluate(box => box.hidden), true)
  // An icon-only header button in a file drawer, beside unrelated drawers.
  await picker.evaluate(box => {
    box.hidden = false
    box.className = 'drawers'
    box.innerHTML = '<aside class="info-drawer"><header><button class="drawer-close" style="cursor:pointer"></button></header></aside>' +
      '<section class="asset-drawer"><header><button class="drawer-close-icon" style="cursor:pointer"><svg></svg></button></header>' +
      '<button class="close" style="cursor:pointer"></button>' +
      '<input type="file"><button class="drawer-close" type="submit" style="cursor:pointer"></button></section>'
    box.querySelector('.asset-drawer header button').onclick = () => { box.hidden = true }
  })
  const drawer = await call(pageId, 'observe', { capture_id: reference(), query: '关闭' })
  assert.equal(drawer.nodes.length, 1, 'only the file drawer close button is actionable')
  await nodeAction(pageId, 'click', drawer, '关闭上传窗口', { action_id: reference(), draft_only: true })
  assert.equal(await picker.evaluate(box => box.hidden), true)
  await picker.evaluate(box => box.remove())
  const draft = await page.evaluateHandle(() => {
    const container = document.createElement('section')
    container.innerHTML = '<div contenteditable="true" aria-label="Article body"><p><br></p></div>' +
      '<input type="file" aria-label="Inline asset"><input type="file" aria-label="Replaced asset">'
    const [editor, cleared, detached] = container.children
    editor.onpaste = event => {
      event.preventDefault()
      editor.insertAdjacentHTML('beforeend', event.clipboardData.getData('text/html'))
    }
    container.dataset.events = '0'
    cleared.onchange = () => {
      container.dataset.events = String(+container.dataset.events + 1)
      cleared.value = ''
    }
    detached.onchange = () => detached.remove()
    document.body.prepend(container)
    return container
  })
  const paste = async (text, mode = 'replace') => nodeAction(pageId, 'type', await observe(pageId),
    'Article body', { text, mode, format: 'markdown', empty_only: mode === 'replace', action_id: reference() })
  await paste('**第一段**')
  await draft.evaluate(box => { box.firstChild.textContent = '变' })
  const changed = await call(pageId, 'observe', { capture_id: reference(), detail: 'editor' })
  // Re-observing a changed editor must not silently approve a new baseline.
  await setFiles(changed, 'Inline asset', [image], 'input', 'editor_changed')
  assert.equal(await draft.evaluate(box => box.dataset.events), '0')
  assert.equal(changed.editors.find(e => e.text.includes('变')).changed_since_input, true)
  // A fresh grant changes file IDs, never the user's edit.
  image = await send('document.png', 'image/png', png, true, changed.capture_id)
  await setFiles(changed, 'Inline asset', [image], 'input', 'editor_changed')
  assert.equal(await draft.evaluate(box => box.dataset.events), '0')
  await draft.evaluate(box => { box.firstChild.innerHTML = '<p><br></p>' })
  await paste('**第一段**')
  // A later user selection belongs to the user. Do not move it or
  // deliver files that might replace it, even if the text is unchanged.
  await draft.evaluate(box => getSelection().selectAllChildren(box.firstChild))
  const selectedBody = await call(pageId, 'observe', { capture_id: reference(), detail: 'editor' })
  assert.equal(selectedBody.editors.find(e => e.text.includes('第一段')).selection_active, true)
  await setFiles(selectedBody, 'Inline asset', [image], 'input', 'editor_selection')
  // An append must never move the selection to work around a blocked delivery.
  for (const extra of [{ text: '\u200b' }, { text: '<!-- -->', format: 'markdown' }]) {
    await nodeAction(pageId, 'type', await observe(pageId), 'Article body',
      { ...extra, mode: 'append', action_id: reference() }, 'editor_selection')
    assert.equal(await draft.evaluate(() => getSelection().toString().trim()), '第一段')
    assert.equal(await draft.evaluate(box => box.firstChild.textContent), '第一段')
  }
  const renewed = await call(pageId, 'observe', { capture_id: reference(), detail: 'editor' })
  // Renewing file access must not turn a selected paragraph into an upload target.
  const previous = image
  image = await send('插图 01.png', 'image/png', png, true, renewed.capture_id)
  await setFiles(renewed, 'Inline asset', [previous], 'input', 'files_expired')
  await setFiles(renewed, 'Inline asset', [image], 'input', 'editor_selection')
  assert.equal(await draft.evaluate(box => box.dataset.events), '0')
  assert.equal(await draft.evaluate(() => getSelection().toString().trim()), '第一段')
  await draft.evaluate(() => getSelection().collapseToEnd())
  const cleared = await setFiles(await observe(pageId), 'Inline asset', [image])
  assert.equal(cleared.selected, false)
  assert.equal(cleared.input_state, 'cleared')
  assert.equal(cleared.automatic_replay_allowed, false)
  assert.equal(await draft.evaluate(box => box.dataset.events), '1')
  await draft.evaluate(box => box.firstChild.append(document.createElement('img')))
  const insertedBody = await call(pageId, 'observe', { capture_id: reference(), detail: 'editor' })
  const afterUpload = insertedBody.editors.find(e => e.text.includes('第一段'))
  assert.equal(afterUpload.images, 1)
  assert.equal(afterUpload.changed_since_input, undefined)
  await paste('## 第二段', 'append')
  const detached = await setFiles(await observe(pageId), 'Replaced asset', [image])
  assert.equal(detached.input_state, 'detached')
  assert.equal(detached.requires_verification, true)
  await draft.evaluate(box => {
    box.firstElementChild.innerHTML = '<p>[图片1]</p><p><img><span hidden>hidden</span></p>'
      + '<p><img><em>caption</em><span contenteditable="false"><img>handle</span></p>'
      + '<p><span contenteditable="false"><img>handle</span></p>'
  })
  const layout = async () => (await call(pageId, 'observe', { capture_id: reference(), detail: 'editor' }))
    .editors.find(e => e.images === 4)
  assert.deepEqual((await layout()).images_sharing_text_block, [2, 3])
  await draft.evaluate(box => box.firstElementChild.append('x'.repeat(50000)))
  const partial = await layout()
  assert.equal(partial.truncated, true)
  assert.equal(partial.images_sharing_text_block, undefined)
  await draft.evaluate(box => box.remove())
  const source = await page.evaluateHandle(() => {
    const pre = document.createElement('pre')
    pre.contentEditable = 'true'
    pre.setAttribute('aria-label', 'Source')
    pre.innerHTML = '<div><br></div>'
    pre.oninput = () => {
      // Editors may reset their caret after rebuilding a multiline block.
      if (pre.contains(getSelection().anchorNode)) getSelection().collapse(pre, 0)
    }
    pre.onpaste = event => {
      event.preventDefault()
      const cursor = getSelection().getRangeAt(0)
      if (cursor.collapsed && cursor.startContainer === pre.lastChild && cursor.startOffset === 0) {
        pre.lastChild.textContent = '![demo](https://files.example/image.png)'
      }
    }
    document.body.prepend(pre)
    return pre
  })
  const sourceRead = async () => (await call(pageId, 'observe', { capture_id: reference(), detail: 'editor' }))
    .editors.find(field => field.kind === 'source').text
  const lead = '第一段。\n\n'
  const heading = '\n\n## 后续段落'
  const written = await nodeAction(pageId, 'type', await observe(pageId), 'Source', { text: lead, empty_only: true })
  assert.equal(written.value_checked, true)
  assert.equal(await sourceRead(), lead)
  assert.equal((await setFiles(await observe(pageId), 'Source', [image], 'paste')).handled, true)
  const inserted = lead + '![demo](https://files.example/image.png)'
  assert.equal(await sourceRead(), inserted)
  await nodeAction(pageId, 'type', await observe(pageId), 'Source', { text: heading, mode: 'append' })
  assert.equal(await sourceRead(), inserted + heading)
  await source.evaluate(pre => {
    pre.oninput = () => { pre.innerHTML = '<div>第一段。</div><div><br></div>' }
  })
  await nodeAction(pageId, 'type', await observe(pageId), 'Source', { text: lead }, 'action_unconfirmed')
  // The source snapshot includes a trailing BR. A syntax highlighter
  // can show the expected text while retaining only one literal newline.
  await source.evaluate(pre => {
    pre.oninput = () => { pre.innerHTML = '<div class="line"><span>第一段。\n</span></div><br>' }
  })
  await nodeAction(pageId, 'type', await observe(pageId), 'Source', { text: lead }, 'action_unconfirmed')
  const highlighted = (await call(pageId, 'observe', { capture_id: reference(), detail: 'editor' }))
    .editors.find(field => field.kind === 'source')
  assert.equal(highlighted.text, '第一段。\n')
  assert.equal(highlighted.changed_since_input, true)
  await setFiles(await observe(pageId), 'Source', [image], 'paste', 'editor_changed')
  await source.evaluate(pre => {
    pre.oninput = () => {
      pre.innerHTML = '<div class="line"><span>第一段。</span><span>\n\n</span></div><br>'
    }
  })
  const annotated = await nodeAction(pageId, 'type', await observe(pageId), 'Source', { text: lead })
  assert.equal(annotated.value_checked, true)
  assert.equal(await sourceRead(), lead)
  assert.equal(await source.evaluate(pre => {
    const cursor = getSelection()
    return cursor.isCollapsed && cursor.anchorNode === pre.querySelector('span:last-child').firstChild && cursor.anchorOffset === 2
  }), true)
  await source.evaluate(pre => pre.remove())
  const intro = '# Draft\n' + '图文'.repeat(3500);
  const more = '\n' + '资料'.repeat(800);
  const bodyView = await observe(pageId)
  await nodeAction(pageId, 'type', bodyView, 'Body', { text: intro })
  await nodeAction(pageId, 'type', bodyView, 'Body', { text: more, mode: 'append' })
  const action_id = reference();
  await nodeAction(pageId, 'click', bodyView, 'Save draft', { action_id })
  await page.locator('output').getByText('Stored').waitFor();
  let evidence;
  for (let attempt = 0; attempt < 25; attempt++) {
    evidence = await call(pageId, 'verify', { action_id, expected_text: 'Stored',
      expected_request: { method: 'POST', path: '/stored' }, require_readback: true });
    if (evidence.status !== 'pending') break;
    await new Promise((resolve) => setTimeout(resolve, 200));
  }
  assert.equal(evidence.status, 'observed', JSON.stringify(evidence));
  const readback = await call('instance', 'open', { url: origin + '/stored', group_id });
  const digest = createHash('sha256').update(png).digest('hex');
  const textDigest = createHash('sha256').update(intro + more).digest('hex');
  const expected = '1 / 插图 01.png / ' + digest + ' / ' + textDigest;
  assert.equal((await observe(readback.page_id)).text, expected);
  const readbackId = (await hello(readback.page_id)).open_id;
  assert.equal((await call(readback.page_id, 'verify', {
    action_id: readbackId, opened_page: true, expected_text: expected,
  })).status, 'verified');
  await page.reload();
  await page.locator('#body').waitFor();
  await setFiles(await observe(pageId), 'Cover', [image], 'input', 'files_expired');

  return { page, pageId, send }
}

export async function verifyDraftPaste(call, { page, pageId, send }) {
  await page.bringToFront()
  await page.evaluate(() => {
    document.body.innerHTML = '<input placeholder="Title"><input placeholder="Region"><iframe></iframe>'
    const body = document.querySelector('iframe').contentDocument.body
    body.style.minHeight = '60px'
    body.contentEditable = 'true'
  })
  const scope = reference()
  const read = frame_id => call(pageId, 'observe', { draft_scope: scope, detail: 'editor', frame_id, capture_id: reference() })
  const main = await read(0)
  assert.equal(main.draft_state, 'check_body')
  assert.match(main.draft_hint, /editable_body/)
  assert.match(main.draft_hint, /辅助/)
  const child = await read(main.frames.find(frame => frame.editable_body).frame_id)
  assert.equal(child.draft_state, 'blank_body')
  assert.match(child.draft_hint, /主文档已有独立的空标题.*frame_id=0/)
  const again = await read(0)
  assert.match(again.draft_hint, /辅助/)
  assert.doesNotMatch(again.draft_hint, /editable_body/)
  await page.reload()
  await page.locator('#body').waitFor()
  for (const mode of ['render', 'user', 'switched', 'delayed', 'delayed-user', 'delayed-block', 'delayed-block-normalized', 'delayed-block-boundary', 'delayed-block-boundary-mark', 'delayed-block-boundary-nested', 'delayed-block-moved', 'delayed-block-spacer', 'delayed-block-declined', 'delayed-block-user', 'delayed-prose', 'delayed-prose-user', 'delayed-prose-blocks', 'delayed-prose-altered', 'document', 'document-line', 'document-auto', 'document-inline', 'document-inline-rebuilt', 'document-inline-formatted', 'document-inline-bold-formatted', 'document-inline-formatted-end', 'document-inline-formatted-mark', 'document-inline-formatted-mid', 'document-inline-reformatted', 'document-inline-changed', 'document-sticky', 'document-user', 'document-other']) {
    // Replacing the same editable body would be an external edit to the
    // preceding case. Give each independent draft its own document.
    await page.reload()
    await page.locator('#body').waitFor()
    const draft_scope = reference()
    const inline = mode.startsWith('document-inline')
    const text = 'First paragraph'
    await page.evaluate(mode => {
      document.body.innerHTML = mode.startsWith('document') ? '<p><br></p>'
        : '<div contenteditable="true" aria-label="Article body"><p><br></p></div>'
      const editor = mode.startsWith('document') ? document.body : document.body.firstChild
      editor.contentEditable = 'true'
      if (mode.startsWith('delayed-prose')) editor.className = 'ProseMirror'
      editor.onpaste = event => {
        event.preventDefault()
        editor.innerHTML = event.clipboardData.getData('text/html')
        if (mode === 'delayed-prose-blocks' || mode === 'delayed-prose-altered') {
          editor.innerHTML = '<h1>First</h1><p><strong>Second</strong> ' + (mode.endsWith('altered') ? 'edited' : 'paragraph') + '</p>'
        }
        const end = mode === 'delayed-prose-blocks' || mode === 'delayed-prose-altered'
          ? editor.lastChild.lastChild : mode === 'delayed-block-boundary-nested' ? editor.lastChild.querySelector('strong').firstChild
          : mode === 'delayed-block-boundary-mark' ? editor.lastChild.firstChild.firstChild : editor.firstChild.firstChild
        if (mode.startsWith('document-inline-formatted-')) {
          const inner = mode.endsWith('-mark') ? end : end.firstChild
          getSelection().collapse(inner, mode.endsWith('-end') ? inner.length : 1)
        } else if (mode.includes('formatted')) getSelection().collapse(editor.lastElementChild, 1)
        else if (mode === 'document-inline-rebuilt') getSelection().collapse(end.parentNode, 1)
        else getSelection().collapse(end, end.length)
        if (mode.startsWith('document')) return
        editor.insertAdjacentHTML('beforeend', '<p><br></p>')
        const select = () => {
          if (mode === 'switched') document.dispatchEvent(new Event('visibilitychange'))
          if (mode.endsWith('user')) editor.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }))
          getSelection().setBaseAndExtent(editor, 0, end, end.length)
          editor.dataset.selected = 'true'
        }
        if (mode.startsWith('delayed')) setTimeout(select, 310)
        else requestAnimationFrame(() => requestAnimationFrame(select))
      }
    }, mode)
    const view = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
    assert.equal(view.draft_state, 'blank_body', JSON.stringify({ mode, editors: view.editors }))
    await call(pageId, 'type', { draft_scope, action_id: reference(), capture_id: view.capture_id,
      node_id: view.editors.find(e => e.kind === 'body').node_id, format: 'markdown',
      text: mode === 'delayed-prose-blocks' || mode === 'delayed-prose-altered' ? '## First\n\n**Second** paragraph\n\n'
        : mode === 'delayed-block-boundary-nested' ? '## Lead\n\n***' + text + '***'
        : mode === 'delayed-block-boundary-mark' ? '## Lead\n\n**' + text + '**'
        : mode === 'document-inline-bold-formatted' || mode === 'document-inline-formatted-mark' ? '**' + text + '**'
        : mode.includes('formatted') ? '*' + text + '*' : inline ? text : mode === 'delayed-block-spacer' ? text + '\n\n' : mode === 'document-line' ? text + '\n' : mode.startsWith('document') || mode.startsWith('delayed-prose') ? text + '\n\n' : text })
    await page.evaluate(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve()))))
    if (mode.startsWith('delayed')) await page.locator('[data-selected=true]').waitFor()
    const selected = await page.evaluate(() => getSelection().toString())
    if (mode === 'delayed-prose-altered') {
      assert.equal(selected, 'First\nSecond edited', mode)
      continue
    }
    assert.equal(selected, ['user', 'delayed-user', 'delayed-prose-user', 'delayed-block-user', 'switched'].includes(mode) ? text : '', mode)
    if (mode === 'delayed-prose' || mode === 'delayed-prose-blocks' || mode === 'delayed-block') {
      assert(await page.evaluate(() => {
        const editor = document.querySelector('[aria-label="Article body"]')
        return getSelection().focusNode === editor.lastChild && getSelection().focusOffset === 0
      }), 'Keep the separator before the next image')
    }
    if (mode.startsWith('document')) {
      assert(await page.evaluate((expected) => document.body.children.length === expected
        && document.body.lastChild.contains(getSelection().focusNode), inline ? 1 : mode === 'document-line' ? 2 : 3))
    }
    if (['delayed-block', 'delayed-block-normalized', 'delayed-block-boundary', 'delayed-block-boundary-mark', 'delayed-block-boundary-nested', 'delayed-block-moved', 'delayed-block-spacer', 'delayed-block-declined'].includes(mode)) {
      await page.evaluate(mode => {
        const editor = document.querySelector('[aria-label="Article body"]')
        // A model-backed editor may only update its selection on the native event.
        let model = getSelection().getRangeAt(0).cloneRange()
        document.addEventListener('selectionchange', () => {
          if (!getSelection().rangeCount) return
          model = getSelection().getRangeAt(0).cloneRange()
          if ((mode === 'delayed-block-normalized' || (mode.startsWith('delayed-block-boundary') && model.startContainer === editor)) && !model.collapsed) {
            getSelection().collapse(editor.lastChild, 0)
            model = getSelection().getRangeAt(0).cloneRange()
          }
          if (mode === 'delayed-block-moved' && !model.collapsed) {
            getSelection().collapse(editor.firstChild, 0)
          }
        })
        editor.onpaste = event => {
          editor.dataset.count = String(Number(editor.dataset.count || 0) + 1)
          if (mode === 'delayed-block-declined') return
          event.preventDefault()
          const range = getSelection().getRangeAt(0)
          const image = new Image(16, 16)
          image.src = URL.createObjectURL(event.clipboardData.files[0])
          if (mode.startsWith('delayed-block-boundary') && !model.collapsed) {
            const text = mode.endsWith('-nested') ? editor.querySelector('p em strong').firstChild
              : mode.endsWith('-mark') ? editor.lastChild.previousSibling.lastChild.lastChild : editor.firstChild.lastChild
            if (model.startContainer === text && model.startOffset === text.length
              && model.endContainer === editor.lastChild && model.endOffset === 0 && !model.toString()) {
              editor.lastChild.replaceWith(image)
              getSelection().collapse(editor, editor.childNodes.length)
            }
          } else if (model.collapsed) editor.append(image)
          else {
            range.deleteContents()
            range.insertNode(image)
            getSelection().collapseToEnd()
          }
        }
      }, mode)
      const checked = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
      const png = await readFile(new URL('../../assets/app-icon/YTray.png', import.meta.url))
      const asset = await send('diagram.png', 'image/png', png, true, checked.capture_id)
      await call(pageId, 'set_files', { draft_scope, capture_id: checked.capture_id, mode: 'paste',
        node_id: checked.editors[0].node_id, file_ids: [asset], action_id: reference() },
        mode === 'delayed-block-moved' ? 'editor_changed' : undefined)
      const state = await page.locator('[aria-label="Article body"]').evaluate(e =>
        [e.dataset.count, e.textContent, e.querySelectorAll('p').length, e.querySelectorAll('img').length, getSelection().isCollapsed])
      if (mode === 'delayed-block-moved') {
        assert.deepEqual(state, [undefined, text, 2, 0, true], mode)
        const after = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
        assert.equal(after.draft_state, 'read_only')
        assert(await page.evaluate(() => getSelection().focusNode === document.querySelector('[aria-label="Article body"]').firstChild))
        continue
      }
      if (mode === 'delayed-block-boundary-mark') {
        assert.equal(await page.locator('[aria-label="Article body"] p strong').textContent(), text)
      }
      const expectedText = mode.startsWith('delayed-block-boundary-') ? 'Lead\n' + text : text
      const paragraphs = mode === 'delayed-block' || mode.startsWith('delayed-block-boundary') ? 1 : 2
      assert.deepEqual(state, ['1', expectedText, paragraphs, mode === 'delayed-block-declined' ? 0 : 1, true], mode)
      continue
    }
    if (['render', 'document-auto', 'document-inline', 'document-inline-rebuilt', 'document-inline-formatted', 'document-inline-bold-formatted', 'document-inline-formatted-end', 'document-inline-formatted-mark', 'document-inline-formatted-mid', 'document-inline-reformatted', 'document-inline-changed', 'document-sticky', 'document-user', 'document-other'].includes(mode)) {
      await page.evaluate(mode => {
        const editor = mode === 'render' ? document.body.firstChild : document.body
        editor.onpaste = event => {
          event.preventDefault()
          const image = new Image(16, 16)
          image.src = URL.createObjectURL(event.clipboardData.files[0])
          if (mode === 'render') return editor.append(image)
          const paragraph = editor.lastElementChild
          setTimeout(() => {
            const widget = document.createElement('span')
            widget.contentEditable = 'false'
            widget.dataset.ckeWidgetWrapper = '1'
            widget.setAttribute('aria-label', 'Image')
            widget.append(image)
            if (mode.startsWith('document-inline')) {
              if (mode === 'document-inline-reformatted') {
                const mark = document.createElement('b')
                mark.textContent = paragraph.textContent
                paragraph.replaceChildren(mark)
              } else if (mode !== 'document-inline' && !mode.includes('formatted')) {
                const text = paragraph.firstChild.data + (mode === 'document-inline-changed' ? ' changed' : '')
                paragraph.replaceChildren(document.createTextNode(text))
              }
              paragraph.append(widget)
            } else paragraph.prepend(widget)
            const proxy = document.createElement('div')
            proxy.dataset.ckeHiddenSel = proxy.dataset.ckeTemp = '1'
            proxy.textContent = mode === 'document-other' ? 'Other' : 'Image'
            editor.append(proxy)
            getSelection().selectAllChildren(proxy)
            // The editor still owns a widget selection after the native
            // range collapses. Only an editor-side update releases it.
            if (mode !== 'document-sticky') {
              editor.addEventListener('selectionchange', () => {
                if (getSelection().isCollapsed && getSelection().anchorNode === paragraph) proxy.remove()
              }, { once: true })
            }
            editor.onpaste = event => {
              event.preventDefault()
              if (proxy.isConnected) paragraph.remove()
              const next = document.createElement('p')
              next.innerHTML = '<span data-cke-widget-wrapper="1" contenteditable="false"><a data-cke-widget-editable="text" contenteditable="true" href="/">Link</a></span>'
              editor.append(next)
              getSelection().collapse(next, 1)
            }
            // Replacing an upload preview with the final widget selects it again.
            setTimeout(() => {
              if (mode === 'document-user') editor.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }))
              const uploaded = widget.cloneNode(true)
              uploaded.dataset.uploaded = 'true'
              widget.replaceWith(uploaded)
              getSelection().selectAllChildren(proxy)
            }, 260)
          }, 10)
        }
      }, mode)
      const png = await readFile(new URL('../../assets/app-icon/YTray.png', import.meta.url))
      const pasteFile = async (name, expectedError, mode = 'paste') => {
        const capture = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
        assert.equal(capture.draft_state, 'body_present')
        const file = await send(name, 'image/png', png, true, capture.capture_id)
        return call(pageId, 'set_files', { draft_scope, capture_id: capture.capture_id, mode,
          node_id: capture.editors.find(e => e.kind === 'body').node_id, file_ids: [file], action_id: reference() }, expectedError)
      }
      if (mode === 'render') {
        await pasteFile('first.png', 'file_target_mismatch', 'input')
        assert.equal(await page.locator('[aria-label="Article body"] img').count(), 0)
      }
      assert.equal((await pasteFile('first.png')).status, 'dispatched')
      if (mode === 'render') {
        await pasteFile('renamed.png', 'draft_check_required')
        assert.equal(await page.locator('[aria-label="Article body"] img').count(), 1)
        await page.evaluate(() => {
          const link = document.createElement('a')
          link.href = '/archive/previous'
          link.textContent = 'Resume editing'
          link.onclick = event => { event.preventDefault(); link.dataset.clicked = 'yes' }
          document.body.append(link)
        })
        const view = await call(pageId, 'observe', { capture_id: reference(), query: 'Resume editing' })
        assert.equal(view.nodes.length, 1)
        await call(pageId, 'click', { capture_id: view.capture_id, node_id: view.nodes[0].node_id, draft_only: true,
          editor_scope: draft_scope, action_id: reference() }, 'draft_only')
        assert.equal(await page.locator('a[data-clicked]').count(), 0)
      } else {
        await page.locator('p [data-uploaded] img').waitFor()
        const current = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
        if (inline) {
          const changed = mode === 'document-inline-formatted-mid' || mode === 'document-inline-changed' || mode === 'document-inline-reformatted'
          assert.equal(current.draft_state, changed ? 'read_only' : 'body_present', mode)
          assert.equal(current.editors[0].images, 1)
          assert.deepEqual(current.editors[0].images_sharing_text_block, [1], mode)
          assert.equal(await page.evaluate(() => getSelection().isCollapsed && getSelection().anchorNode === document.querySelector('p')
            && getSelection().anchorOffset === 2), !changed)
          continue
        }
        assert.equal(current.draft_state, mode === 'document-auto' ? 'body_present' : 'read_only', mode)
        if (mode === 'document-auto') {
          assert(await page.evaluate(() => getSelection().isCollapsed && getSelection().focusNode === document.querySelector('p img').closest('p')
            && getSelection().focusOffset === 1))
          assert(!current.editors[0].text.includes('Image'))
          assert.deepEqual(current.editors[0].images_sharing_text_block, [])
          await call(pageId, 'type', { draft_scope, action_id: reference(), capture_id: current.capture_id,
            node_id: current.editors[0].node_id, mode: 'append', text: '\n' }, 'draft_check_required')
          const verified = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
          assert.equal(verified.draft_state, 'body_present')
          assert.equal(verified.editors[0].text, current.editors[0].text)
          await call(pageId, 'type', { draft_scope, action_id: reference(), capture_id: verified.capture_id,
            node_id: verified.editors[0].node_id, format: 'markdown', mode: 'append', text: '[Link](https://example.org/)' })
          const appended = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
          assert.equal(appended.missing_formatting, undefined)
          assert.equal(appended.editors[0].images, 1)
          assert.equal(appended.editors.length, 1)
          assert.equal(appended.editors[0].formatting.a, 1)
          assert.match(appended.editors[0].text, /Link/)
          assert.equal(appended.draft_state, 'body_present')
          await page.evaluate(() => {
            document.body.onpaste = event => {
              document.body.dataset.plain = event.clipboardData.getData('text/plain')
              event.preventDefault()
              document.body.insertAdjacentHTML('beforeend', event.clipboardData.getData('text/html')
                .replace(/<(\/?)h2>/g, '<$1h1>').replace(/<\/?code[^>]*>/g, '')
                .replace(/href="[^"]+"/, 'href=""'))
            }
          })
          await call(pageId, 'type', { draft_scope, action_id: reference(), capture_id: appended.capture_id,
            node_id: appended.editors[0].node_id, format: 'markdown', mode: 'append', text: '## Section\n\n`Text`  \nNext\n\n3. [Pear](https://example.org/fruit)\n4. Tea\n   - Warm\n   - Cold' })
          const changed = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
          assert.deepEqual(changed.missing_formatting, { h2: 1, code: 1, a: 1 })
          assert.deepEqual(changed.heading_changes, { h2_to_h1: 1 })
          assert.equal(await page.evaluate(() => document.body.dataset.plain), 'Section\n\nText\nNext\n\n3. Pear\n4. Tea\n  - Warm\n  - Cold')
          assert.equal(changed.draft_state, 'body_present')
        }
      }
    }
    if (mode === 'user') {
      const locked = await call(pageId, 'observe', { draft_scope, detail: 'editor', capture_id: reference() })
      assert.equal(locked.draft_state, 'read_only')
      assert.match(locked.draft_hint, /只读/)
      await call(pageId, 'click', { action_id: reference(), editor_scope: draft_scope, draft_only: true,
        node_id: locked.editors.find(e => e.kind === 'body').node_id, capture_id: locked.capture_id }, 'draft_check_required')
      assert.equal(await page.evaluate(() => getSelection().toString()), text)
    }
  }
}
