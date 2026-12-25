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
  const first = await observe(pageId);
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
}
