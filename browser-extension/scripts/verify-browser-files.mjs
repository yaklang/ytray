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
  const send = async (name, mime, bytes, reset) => {
    const id = reference();
    for (let offset = 0; offset < bytes.length; offset += 147456) {
      const chunk = bytes.subarray(offset, offset + 147456);
      const params = { capture_id: first.capture_id, file_id: id, name, mime, offset, size: bytes.length,
        data: chunk.toString('base64'), reset: reset && offset === 0 };
      if (offset) await call(pageId, 'file_chunk', { ...params, offset: offset - 1 }, 'invalid_arguments');
      assert.equal((await call(pageId, 'file_chunk', params)).received, offset + chunk.length);
    }
    return id;
  };
  const png = await readFile(new URL('../../assets/app-icon/YTray.png', import.meta.url));
  const image = await send('插图 01.png', 'image/png', png, true);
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
  const intro = '# Draft\n' + '图文'.repeat(3500);
  const more = '\n' + '资料'.repeat(800);
  await nodeAction(pageId, 'type', updated, 'Body', { text: intro });
  await nodeAction(pageId, 'type', updated, 'Body', { text: more, mode: 'append' });
  const action_id = reference();
  await nodeAction(pageId, 'click', updated, 'Save draft', { action_id });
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
