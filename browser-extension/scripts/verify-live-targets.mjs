import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';

export async function verifyLiveTargets(page, id, call) {
  const observe = (params = {}) => call(id, 'observe', { capture_id: randomUUID(), ...params });
  const node = (view, label) => view.nodes.find((n) => n.label === label);
  const action = (view, label, error, text) => call(id, text ? 'type' : 'click', {
    capture_id: view.capture_id, node_id: node(view, label).node_id, text,
    action_id: randomUUID().replaceAll('-', ''),
  }, error);
  const region = page.locator('#live-targets');
  await page.evaluate(() => {
    const section = document.createElement('section');
    section.id = 'live-targets';
    section.innerHTML = '<span>Row A</span><button>Choose</button><output></output><a href="#a">Details</a>';
    const button = section.querySelector('button');
    button.onclick = () => { section.querySelector('output').textContent = 'clicked'; };
    document.body.append(section);
  });
  const button = region.locator('button');
  const initial = await observe();
  await region.locator('span').evaluate((el) => { el.textContent = 'Row B'; });
  await action(initial, 'Choose', 'stale_node');
  const renamed = await observe();
  await button.evaluate((el) => { el.textContent = 'Other'; });
  await action(renamed, 'Choose', 'stale_node');
  await region.locator('a').evaluate((el) => { el.href = '#b'; });
  await action(renamed, 'Details', 'stale_node');
  for (const event of ['pointerdown', 'mouseup']) {
    const view = await observe();
    await button.evaluate((el, event) => {
      el.addEventListener(event, () => { el.textContent = event; }, { once: true });
    }, event);
    await action(view, await button.textContent(), 'action_unconfirmed');
  }
  await button.evaluate((el) => { el.onpointerdown = () => el.setAttribute('aria-disabled', 'true'); });
  await action(await observe(), 'mouseup', 'action_unconfirmed');
  assert.equal(await region.locator('output').textContent(), '');
  await button.evaluate((el) => {
    el.removeAttribute('aria-disabled');
    el.onpointerdown = () => el.setAttribute('aria-expanded', 'true');
  });
  await action(await observe(), 'mouseup');
  assert.equal(await region.locator('output').textContent(), 'clicked');

  await region.evaluate((section) => {
    section.innerHTML = '<ul><li><span>Initial row</span><button>Select row</button></li></ul>';
  });
  const list = await observe();
  await region.locator('li span').evaluate((el) => { el.textContent = 'Recycled row'; });
  await action(list, 'Select row', 'stale_node');

  await region.evaluate((section) => {
    section.innerHTML = '<ul><li>First record<button>Review record</button></li>' +
      '<li>Second record<button>Review record</button></li></ul>';
  });
  const records = await observe({ query: 'Review record' });
  assert.deepEqual(records.nodes.map(n => n.context), ['First record', 'Second record']);
  await region.locator('li').first().evaluate(el => { el.firstChild.data = 'Third record'; });
  await action(records, 'Review record', 'stale_node');
  await action(await observe(), 'Review record');

  await region.evaluate((section) => {
    section.innerHTML = '<input aria-label="First"><input aria-label="Second">';
    const [first, second] = section.querySelectorAll('input');
    first.oninput = () => { first.dataset.events = String(Number(first.dataset.events || 0) + 1); };
    second.oninput = () => { first.value = ''; };
  });
  const fields = await observe();
  const [first, second] = ['First', 'Second'].map((label) => node(fields, label).node_id);
  const batch = await call(id, 'fill', {
    action_id: randomUUID().replaceAll('-', ''), capture_id: fields.capture_id,
    fields: [{ node_id: first, text: 'alpha' }, { node_id: second, text: 'beta' }],
  });
  assert.equal(batch.status, 'partial');
  assert.equal(batch.value_checked, false);
  assert.deepEqual(batch.checked_nodes, [second]);
  assert.deepEqual(batch.unconfirmed_nodes, [first]);
  assert.equal(batch.automatic_replay_allowed, false);
  assert.equal(await region.locator('input').first().getAttribute('data-events'), '1');
  assert(!/alpha|beta/.test(JSON.stringify(batch)));

  // A dependent field can be remounted by both the previous edit and
  // its own handler. A later edit can also remount earlier fields.
  await region.evaluate((section) => {
    section.innerHTML = '<form><input id="chain1" aria-label="A1"><input id="chain2" aria-label="A2">' +
      '<input id="chain3" aria-label="A3"></form>';
    const form = section.querySelector('form');
    form.oninput = (event) => {
      form.dataset.events = (form.dataset.events || '') + event.target.id;
      for (const field of form.querySelectorAll('input')) field.replaceWith(field.cloneNode());
    };
  });
  const chain = await observe();
  const edits = ['A1', 'A2', 'A3'].map((label) => ({ node_id: node(chain, label).node_id, text: 'new-' + label }));
  const applied = await call(id, 'fill', {
    action_id: randomUUID().replaceAll('-', ''), capture_id: chain.capture_id, fields: edits,
  });
  assert.equal(applied.status, 'applied');
  assert.deepEqual(applied.checked_nodes, edits.map((field) => field.node_id));
  assert.equal(await region.locator('form').getAttribute('data-events'), 'chain1chain2chain3');
  assert.deepEqual(await region.locator('input').evaluateAll((fields) => fields.map((field) => field.value)),
    edits.map((field) => field.text));
  assert(!JSON.stringify(applied).includes('new-'));
  await action(chain, 'A2', 'stale_node');

  // Even a matching value in a new row must not confirm the original field.
  await region.evaluate((section) => {
    section.innerHTML = '<div role="row" data-row-key="one"><input id="row-input" aria-label="Note"></div>' +
      '<input aria-label="Other">';
    const [note, other] = section.querySelectorAll('input');
    other.oninput = () => {
      note.parentElement.dataset.rowKey = 'two';
      note.replaceWith(note.cloneNode());
    };
  });
  const switched = await observe();
  const update = await call(id, 'fill', {
    action_id: randomUUID().replaceAll('-', ''), capture_id: switched.capture_id,
    fields: ['Note', 'Other'].map((label) => ({ node_id: node(switched, label).node_id, text: label })),
  });
  assert.equal(update.status, 'partial');
  assert.deepEqual(update.unconfirmed_nodes, [node(switched, 'Note').node_id]);
  assert.equal(update.automatic_replay_allowed, false);

  await region.evaluate((section) => {
    section.innerHTML = '<div role="row" data-row-key="one"><input aria-label="Moving"></div>';
    const field = section.querySelector('input');
    field.oninput = () => { field.parentElement.dataset.rowKey = 'two'; };
    field.onchange = () => { field.dataset.changed = 'wrong row'; };
  });
  await action(await observe(), 'Moving', 'action_unconfirmed', 'once');
  assert.equal(await region.locator('input').getAttribute('data-changed'), null);

  await region.evaluate((section) => {
    section.innerHTML = '<div role="group" aria-disabled="true"><button>Locked button</button>' +
      '<input aria-label="Locked input"></div><input readonly aria-label="Read only">' +
      '<div id="host"><button>Slotted</button></div>';
    section.querySelector('#host').attachShadow({ mode: 'open' }).innerHTML =
      '<div aria-disabled="true"><slot></slot><button>Shadow child</button></div>';
  });
  const locked = await observe();
  for (const label of ['Locked button', 'Locked input', 'Slotted', 'Shadow child']) {
    assert.equal(node(locked, label).disabled, true, label);
  }
  assert.equal(node(locked, 'Read only').readonly, true);
  await action(locked, 'Locked button', 'node_not_actionable');
  await action(locked, 'Locked input', 'node_not_actionable', 'blocked');
  assert.equal(await region.locator('input').first().inputValue(), '');
  await region.evaluate((section) => {
    setTimeout(() => section.querySelector('[role=group]').removeAttribute('aria-disabled'), 350);
  });
  const ready = await observe({ wait_for: 'Locked button' });
  assert.equal(ready.wait_status, 'ready');
  assert.equal(await region.locator('[role=group]').getAttribute('aria-disabled'), null);
  await region.evaluate((section) => {
    section.innerHTML = '<div role="combobox" aria-expanded="false" aria-label="Format">Select</div>' +
      '<div role="listbox" aria-label="Options"><div role="option" aria-selected="true">Plain</div></div>' +
      '<div role="treeitem" aria-expanded="true">Files</div>' +
      '<div role="textbox" contenteditable="true" aria-label="Draft"></div>' +
      '<fieldset><legend>Primary</legend><button>Apply option</button></fieldset>' +
      '<fieldset><legend>Secondary</legend><button>Apply option</button></fieldset><div id="semantic-host"></div>';
    section.querySelector('[role=option]').onclick = () => section.querySelector('[role=combobox]').ariaExpanded = 'true';
    section.querySelector('#semantic-host').attachShadow({ mode: 'open' }).innerHTML =
      '<span id="switch-text">Auto save</span><div role="switch" aria-checked="false" aria-labelledby="switch-text">Toggle</div>';
  });
  const controls = await observe();
  assert.equal(node(controls, 'Format').expanded, false);
  assert.equal(node(controls, 'Plain').selected, true);
  assert.equal(node(controls, 'Files').expanded, true);
  assert.equal(node(controls, 'Draft').contenteditable, true);
  assert.equal(node(controls, 'Auto save').checked, false);
  assert.deepEqual(controls.nodes.filter(n => n.label === 'Apply option').map(n => n.context), ['Primary', 'Secondary']);
  await region.locator('legend').first().evaluate(el => { el.textContent = 'Reused'; });
  await action(controls, 'Apply option', 'stale_node');
  await action(await observe(), 'Plain');
  assert.equal(node(await observe(), 'Format').expanded, true);
  await action(await observe(), 'Draft', undefined, 'Local edit');
  assert.equal(await region.locator('[role=textbox]').textContent(), 'Local edit');

  // Reusing the button object in a virtual grid must not transfer the action.
  await region.evaluate(section => {
    section.innerHTML = '<div role="grid"><div role="row" aria-label="Record">' +
      '<div role="gridcell"><input type="checkbox"></div><div role="gridcell" id="row-name">Alpha</div>' +
      '<div role="gridcell"><button>Review row</button></div></div>' +
      '<div role="row"><div role="gridcell">Beta</div><div role="gridcell"><button>Review row</button></div></div></div>' +
      '<span id="group-label">Group B</span><div role="group" aria-labelledby="group-label"><button>Review row</button></div>';
    section.onclick = () => { section.dataset.reviewed = 'yes'; };
  });
  const grid = await observe({ query: 'Review row' });
  assert.deepEqual(grid.nodes.map(n => n.context), ['Record · Alpha', 'Beta', 'Group B']);
  await region.locator('#row-name').evaluate(el => { el.textContent = 'Gamma'; });
  await action(grid, 'Review row', 'stale_node');
  assert.equal(await region.getAttribute('data-reviewed'), null);
  const latest = await observe({ query: 'Review row' });
  assert.equal(latest.nodes[0].context, 'Record · Gamma');
  await action(latest, 'Review row');
  assert.equal(await region.getAttribute('data-reviewed'), 'yes');

  await region.evaluate(section => {
    section.innerHTML = '<button disabled>Late choice</button>'.repeat(375) +
      '<form>' + '<button disabled>Late choice</button>'.repeat(50) +
      '<input type="file" style="display:none" aria-label="Late choice">'.repeat(30) +
      '<button type="button">Late choice</button></form>';
  });
  const choices = await observe({ query: 'Late choice' });
  assert.equal(choices.matched_controls, 426);
  assert(choices.truncated && choices.nodes.length === 24 && !choices.nodes[0].disabled);
  const late = await observe({ wait_for: 'Late choice' });
  assert.equal(late.wait_status, 'ready');
  assert(!node(late, 'Late choice').disabled);
  await action(late, 'Late choice');

  await region.evaluate((section) => {
    section.innerHTML = '<button hidden>Bulk</button>'.repeat(410) +
      '<button disabled>Bulk</button>'.repeat(420) +
      '<button>Bulk</button>'.repeat(410) + '<button>Bulk last</button>';
  });
  const dense = await observe({ query: 'Bulk' });
  assert.equal(dense.matched_controls, 831);
  assert(dense.truncated && dense.nodes.length === 24 && dense.nodes.every((entry) => !entry.disabled));
  assert.equal((await observe({ query: 'Bulk last' })).nodes.length, 1);

  // A declaration is a hint, never a permission to invoke or submit.
  await region.evaluate(section => {
    section.innerHTML = '<form toolname="find_item" tooldescription="untrusted-description">' +
      '<label>Fallback<input name="action" aria-label="Search field"></label><button>Search locally</button></form>' +
      '<form toolname="external" tooldescription="blocked" action="https://example.invalid/"><input></form>' +
      '<form toolname="automatic" tooldescription="blocked" toolautosubmit><input></form>' +
      '<form id="sensitive" toolname="files" tooldescription="blocked"><button>Attach</button></form>' +
      '<input type="file" form="sensitive"><form toolname="missing"><input></form>';
    section.onsubmit = event => { event.preventDefault(); section.dataset.submitted = 'yes'; };
  });
  const forms = await observe();
  const hints = forms.nodes.filter(n => n.webmcp);
  assert.equal(hints.length, 1);
  assert.equal(hints[0].label, 'Search field');
  assert.equal(hints[0].webmcp.mode, 'dom_only');
  assert.equal(hints[0].webmcp.name, 'find_item');
  assert(['document', 'navigator', 'unavailable'].includes(hints[0].webmcp.api));
  assert(!JSON.stringify(forms).includes('untrusted-description'));
  await action(forms, 'Search field', undefined, 'example');
  assert.equal(await region.locator('[name=action]').inputValue(), 'example');
  assert.equal(await region.getAttribute('data-submitted'), null);
  await region.locator('form').first().evaluate(el => el.removeAttribute('tooldescription'));
  assert(!(await observe()).nodes.some(n => n.webmcp));

  await region.evaluate(section => {
    section.innerHTML = '<form id="later" toolname="late" tooldescription="hint"></form>' +
      '<span id="late-label">Later</span><input form="later" name="elements" aria-labelledby="late-label" aria-label="Fallback">' +
      '<form toolname="available" tooldescription="hint"><input name="matches" disabled><input name="getAttribute" readonly>' +
      '<button type="button">Usable</button></form>' +
      '<form toolname="blank" tooldescription="hint" target="_blank"><input></form>' +
      '<form toolname="override" tooldescription="hint"><button formtarget="_parent">Go</button></form>' +
      '<div id="tool-host"></div>';
    section.querySelector('#tool-host').attachShadow({ mode: 'open' }).innerHTML =
      '<form toolname="shadow" tooldescription="hint"><input aria-label="In shadow"></form>';
  });
  const declared = async () => (await observe()).nodes.filter(n => n.webmcp).map(n => [n.webmcp.name, n.label]);
  assert.deepEqual(await declared(), [['late', 'Later'], ['available', 'Usable'], ['shadow', 'In shadow']]);
  await region.locator('#later').evaluate(form => {
    form.insertAdjacentHTML('afterend', '<input form="later" type="password">');
  });
  assert.deepEqual(await declared(), [['available', 'Usable'], ['shadow', 'In shadow']]);
  assert(!(await observe({ query: 'Usable' })).nodes.some(n => n.webmcp));

  // A hidden list can scroll before its scroll handler has repainted the row.
  await region.evaluate((section) => {
    section.innerHTML = '<div style="height:60px;overflow:auto"><div style="height:1000px">' +
      '<div role="listitem" style="position:sticky;top:0">Old<button>Inspect row</button>' +
      '<input aria-label="Edit row"></div></div></div>';
    section.querySelector('button').onclick = () => { section.dataset.inspected = 'yes'; };
  });
  const rowView = await observe();
  const summary = await observe({ detail: 'summary' });
  assert.deepEqual(summary.nodes, []);
  assert(!summary.frames);
  assert.equal(summary.truncated, rowView.truncated);
  assert.equal(summary.text, rowView.text);
  const pendingRow = await observe();
  await region.evaluate(section => { section.firstElementChild.scrollTop = 300; });
  await action(pendingRow, 'Inspect row', 'stale_node');
  await action(pendingRow, 'Edit row', 'stale_node', 'wrong');
  assert.equal(await region.getAttribute('data-inspected'), null);
  assert.equal(await region.locator('input').inputValue(), '');
  await region.locator('[role=listitem]').evaluate(el => { el.firstChild.data = 'New record'; });
  await action(await observe({ wait_for: 'New record' }), 'Inspect row');
  assert.equal(await region.getAttribute('data-inspected'), 'yes');

  await region.evaluate((section) => {
    section.innerHTML = '<form><select id="tones" multiple aria-label="Tones">' +
      '<option value="a">Red</option><option selected>Blue</option><option value="c">Cyan</option>' +
      '<option disabled>Black</option><option hidden>White</option><option>Grey</option><option>Grey</option>' +
      '<option value="x">Light</option><option value="x">Dark</option></select>' +
      '<div contenteditable id="caption" aria-label="Caption">Draft</div><input aria-label="Reset"></form>';
    const form = section.querySelector('form');
    form.dataset.sequence = '';
    form.oninput = ({ target }) => {
      form.dataset.sequence += target.id + ',';
      if (target.tagName === 'INPUT') {
        // The first selected option and select.value survive this change.
        form.querySelector('select').options[2].selected = false;
        return;
      }
      const next = target.cloneNode(true);
      if (target.options) Array.from(next.options).forEach((o, i) => { o.selected = target.options[i].selected; });
      target.replaceWith(next);
    };
  });
  const choicesView = await observe();
  assert(node(choicesView, 'Tones').multiple);
  for (const text of ['Red\nBlack', 'White', 'Red\n', 'Red\nMissing']) {
    await action(choicesView, 'Tones', 'option_unavailable', text);
  }
  for (const text of ['Grey', 'Red\nRed', 'Light']) await action(choicesView, 'Tones', 'ambiguous_option', text);
  const tones = region.locator('#tones');
  const chosen = () => tones.evaluate(el => Array.from(el.selectedOptions, o => o.label));
  await tones.evaluate(el => el.addEventListener('beforeinput', () => { el.options[2].disabled = true; }, { once: true }));
  await action(choicesView, 'Tones', 'input_rejected', 'Red\nCyan');
  assert.deepEqual(await chosen(), ['Blue']);
  await tones.evaluate(el => { el.options[2].disabled = false; });
  const appliedChoices = await action(choicesView, 'Tones', undefined, 'Cyan\r\nRed');
  assert(appliedChoices.recovered && appliedChoices.value_checked);
  assert.deepEqual(await chosen(), ['Red', 'Cyan']);
  await action(choicesView, 'Tones', 'stale_node', 'Blue');
  const caption = await action(choicesView, 'Caption', undefined, '重建后的正文');
  assert(caption.recovered && caption.value_checked);
  await action(choicesView, 'Caption', 'stale_node', 'never');
  const again = await observe();
  const partial = await call(id, 'fill', {
    action_id: randomUUID().replaceAll('-', ''), capture_id: again.capture_id,
    fields: [{ node_id: node(again, 'Tones').node_id, text: 'Red\nCyan' },
      { node_id: node(again, 'Reset').node_id, text: 'reset' }],
  });
  assert.equal(partial.status, 'partial');
  assert.deepEqual(partial.unconfirmed_nodes, [node(again, 'Tones').node_id]);
  assert.equal(partial.automatic_replay_allowed, false);
  assert.equal(await region.locator('form').getAttribute('data-sequence'), 'tones,caption,tones,,');

  // A summary must agree with the full collector at the control limit.
  // Hidden file inputs reachable through a visible label count as controls.
  await region.evaluate(section => section.replaceChildren());
  const existing = (await observe()).nodes.length;
  for (const total of [160, 161]) {
    await region.evaluate((section, count) => {
      section.innerHTML = '<input hidden><label for="labelled-file">Pick</label>' +
        '<input type="file" hidden id="labelled-file">' + '<input>'.repeat(count);
    }, total - existing - 1);
    const full = await observe();
    const brief = await observe({ detail: 'summary' });
    assert.equal(full.truncated, total > 160);
    assert.equal(brief.truncated, full.truncated);
    assert.equal(brief.text, full.text);
    await action({ ...full, capture_id: brief.capture_id }, 'Pick', 'stale_node');
  }

  // The scroller may sit below the semantic row. Its outer scroller stays still.
  await region.evaluate(section => {
    section.innerHTML = '<section role="listitem">Nested order<div style="height:80px;overflow:auto">' +
      '<div style="height:900px"><div style="position:sticky;top:0">' +
      '<button>Inside row</button><input aria-label="Inside cell"></div></div></div></section>';
    section.querySelector('button').onclick = () => { section.dataset.inner = 'clicked'; };
  });
  const nested = await observe();
  await region.evaluate(section => { section.querySelector('div').scrollTop = 300; });
  await action(nested, 'Inside row', 'stale_node');
  await action(nested, 'Inside cell', 'stale_node', 'never');
  assert.equal(await region.getAttribute('data-inner'), null);
  assert.equal(await region.locator('input').inputValue(), '');
  await action(await observe(), 'Inside row');
  assert.equal(await region.getAttribute('data-inner'), 'clicked');

  // A new editor can prove that an input was retained. It cannot receive
  // another edit from the old handle, even if all its ancestors match.
  for (const variant of ['same', 'renamed', 'duplicate', 'changed', 'cleared']) {
    await region.evaluate((section, variant) => {
      section.innerHTML = '<form><div id="outer-wrap"><div id="inner-wrap" role="group">' +
        '<div id="note-editor" contenteditable aria-label="Nested notes">draft</div></div></div>' +
        '<input id="dependent-note" aria-label="Follow up"></form>';
      const form = section.querySelector('form');
      form.dataset.edits = '';
      form.oninput = ({ target }) => {
        form.dataset.edits += target.id + ',';
        const outer = form.querySelector('#outer-wrap');
        const next = outer.cloneNode(true);
        if (variant === 'renamed') next.id = 'other-wrap';
        if (variant === 'changed') next.firstElementChild.setAttribute('role', 'region');
        if (variant === 'cleared') next.querySelector('[contenteditable]').textContent = '';
        if (variant === 'duplicate') form.insertAdjacentHTML('beforeend', '<div id="inner-wrap"></div>');
        outer.replaceWith(next);
      };
    }, variant);
    const editor = await observe();
    const result = await call(id, 'fill', {
      action_id: randomUUID().replaceAll('-', ''), capture_id: editor.capture_id,
      fields: [{ node_id: node(editor, 'Nested notes').node_id, text: 'one edit' },
        { node_id: node(editor, 'Follow up').node_id, text: 'done' }],
    });
    assert.equal(result.status, variant === 'same' ? 'applied' : 'partial', variant);
    if (variant === 'same') assert.equal(result.checked_nodes.length, 2);
    else assert.equal(result.automatic_replay_allowed, false);
    await action(editor, 'Nested notes', 'stale_node', 'never');
    assert.equal(await region.locator('form').getAttribute('data-edits'),
      variant === 'same' ? 'note-editor,dependent-note,' : 'note-editor,');
  }

  // CSSOM changes emit no DOM mutations. A background tab must still make progress.
  await region.evaluate(section => {
    section.innerHTML = '<style>#live-targets button{display:none}</style><button>Style ready</button>';
  });
  const css = observe({ wait_for: 'Style ready' });
  await page.waitForTimeout(120);
  await region.evaluate(section => section.querySelector('style').sheet.deleteRule(0));
  assert.equal((await css).wait_status, 'ready');
  await region.evaluate((section) => section.remove());
}
