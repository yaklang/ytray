import assert from 'node:assert/strict';
import { randomUUID } from 'node:crypto';

export async function verifyLiveTargets(page, id, call, worker, tabId) {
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
  // A nearest scroll can leave a control fully behind a fixed header.
  // Reveal it only before dispatch. Never click through a covering overlay.
  for (const modal of [false, true]) {
    await region.evaluate((section, modal) => {
      const fixture = document.createElement('div')
      fixture.id = 'covered-target'
      fixture.style.paddingBlock = '125vh'
      fixture.innerHTML = '<button>Open records</button><div style="position:fixed;top:0;left:0;right:0;height:48px;z-index:10000"><div style="height:100%"></div></div>'
      if (modal) fixture.lastElementChild.setAttribute('role', 'dialog')
      section.after(fixture)
      const button = fixture.firstChild
      button.onclick = () => { fixture.dataset.clicked = (fixture.dataset.clicked || '') + '1' }
      button.scrollIntoView({ block: 'start', behavior: 'instant' })
    }, modal)
    const view = await observe({ query: 'Open records' })
    await action(view, 'Open records', modal ? 'node_obscured' : undefined)
    assert.equal(await page.locator('#covered-target').getAttribute('data-clicked'), modal ? null : '1')
    await page.locator('#covered-target').evaluate(el => el.remove())
  }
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

  // Distinguish duplicate row headings even when the grid recycles every control.
  await region.evaluate(section => {
    section.innerHTML = '<table><tbody>' + ['North', 'South'].map(area =>
      '<tr><th scope="row">Service</th><td>' + area + '</td><td>12</td>' +
      '<td><textarea>private</textarea></td><td><button>Allocate</button></td></tr>'
    ).join('') + '</tbody></table>';
    section.onclick = e => { section.dataset.allocated = e.target.closest('tr').cells[1].textContent; };
  });
  const allocation = await observe({ query: 'Allocate' });
  assert.deepEqual(allocation.nodes.map(n => n.context), ['Service · North · 12', 'Service · South · 12']);
  const tableRows = region.locator('tr');
  await tableRows.evaluateAll(([a, b]) => { a.cells[1].textContent = 'South'; b.cells[1].textContent = 'North'; });
  await action(allocation, 'Allocate', 'stale_node');
  assert.equal(await region.getAttribute('data-allocated'), null);
  const fresh = await observe({ query: 'Allocate' });
  await tableRows.last().evaluate(row => { row.cells[2].textContent = '0'; });
  await action(fresh, 'Allocate');
  assert.equal(await region.getAttribute('data-allocated'), 'South');
  const beforeChange = await observe({ query: 'Allocate' });
  await tableRows.first().evaluate(row => { row.cells[2].textContent = '0'; });
  await action(beforeChange, 'Allocate', 'stale_node');
  await tableRows.first().evaluate(row => {
    row.querySelector('button').onpointerdown = () => { row.cells[1].textContent = 'West'; };
  });
  await action(await observe(), 'Allocate', 'action_unconfirmed');
  assert.equal(await region.getAttribute('data-allocated'), 'South');
  await region.evaluate(section => {
    section.onclick = null;
    section.innerHTML = '<ul><li><strong>' + 'Long name'.repeat(15) +
      '</strong><span>Original</span><span>Available</span><button>Inspect entry</button></li></ul>';
  });
  // The short context sent to the model is not the comparison key.
  const entry = await observe();
  await region.locator('li span').first().evaluate(cell => { cell.textContent = 'Replacement'; });
  await action(entry, 'Inspect entry', 'stale_node');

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

  // In-place editors often expose the title as a clickable label until focused.
  await region.evaluate((section) => {
    section.innerHTML = '<span>无标题说明</span><span style="cursor:pointer">【无标题】</span>' +
      '<div contenteditable="true"><span style="cursor:pointer">正文无标题</span></div>';
    const label = section.querySelector('span[style]');
    label.addEventListener('click', () => {
      const field = document.createElement('input');
      field.placeholder = '请输入文章标题';
      label.replaceWith(field);
      field.focus();
    });
  });
  const title = await observe({ query: '无标题' });
  assert.ok(node(title, '【无标题】'));
  assert.equal(node(title, '无标题说明'), undefined);
  assert.ok(!title.nodes.some((n) => n.tag === 'span' && n.label === '正文无标题'));
  await action(title, '【无标题】');
  const editable = await observe({ query: '请输入文章标题' });
  await action(editable, '请输入文章标题', undefined, 'Test draft');
  assert.equal(await region.locator('input').inputValue(), 'Test draft');

  // Icon-only toolbars may name their buttons through the icon or a tooltip.
  await region.evaluate((section) => {
    section.innerHTML = '<button><img alt="插入图片"></button><button aria-describedby="uploadTip"></button>' +
      '<span hidden id="uploadTip" role="tooltip">本地上传</span><button data-tooltip="正文插图"><svg></svg></button>' +
      '<button aria-label="取消"><span title="上传"></span></button>' +
      '<button aria-describedby="unrelated"></button><p id="unrelated">批量上传</p>';
  });
  assert.ok(node(await observe({ query: '图片' }), '插入图片'));
  assert.ok(node(await observe({ query: '正文插图' }), '正文插图'));
  const upload = await observe({ query: '上传' });
  assert.deepEqual(upload.nodes.map((n) => n.label), ['本地上传']);
  await region.locator('#uploadTip').evaluate((el) => { el.textContent = '删除'; });
  await action(upload, '本地上传', 'stale_node');

  await region.evaluate((section) => {
    section.innerHTML = '<a style="cursor:pointer"><span>编辑草稿</span></a><a>编辑草稿说明</a>';
    section.querySelector('a').onclick = () => { section.dataset.opened = 'yes'; };
  });
  const draft = await observe({ query: '编辑草稿' });
  assert.deepEqual(draft.nodes.map((n) => n.label), ['编辑草稿']);
  const unconfirmed = await action(draft, '编辑草稿');
  assert.equal(unconfirmed.new_tab, 'unconfirmed');
  assert.equal(unconfirmed.automatic_replay_allowed, false);
  assert.equal(await region.getAttribute('data-opened'), 'yes');
  await region.evaluate((section) => {
    section.querySelector('a').onclick = (event) => {
      if (event.isTrusted && navigator.userActivation.isActive) window.open('/draft-check', '_blank');
    };
  });
  const [opened, edit] = await Promise.all([
    page.waitForEvent('popup', { timeout: 4500 }),
    action(await observe({ query: '编辑草稿' }), '编辑草稿'),
  ]);
  assert.equal(edit.new_tab, 'observed');
  assert.equal(edit.status, 'dispatched');
  await opened.close();
  await region.evaluate(section => {
    section.querySelector('a').onclick = () => {
      const child = window.open('about:blank', '_blank');
      setTimeout(() => { child.location.href = '/draft-check'; }, 120);
    };
  });
  const delayedDraft = await observe({ query: '编辑草稿' });
  const [delayedTab, delayedClick] = await Promise.all([
    page.waitForEvent('popup', { timeout: 4500 }),
    call(id, 'click', { capture_id: delayedDraft.capture_id, node_id: node(delayedDraft, '编辑草稿').node_id,
      draft_only: true, action_id: randomUUID().replaceAll('-', '') }),
  ]);
  assert.equal(delayedClick.new_tab, 'observed');
  assert.equal(delayedClick.draft_editor_url, undefined);
  await delayedTab.close();
  await region.evaluate((section) => {
    section.innerHTML = '<div role="main"><div class="news-list-item">' +
      '<div class="left-area"><div class="main"><div class="title">原始标题</div></div></div>' +
      '<div class="right-area"><div class="operations"><a class="op-button">编辑</a>' +
      '<a class="op-button">删除</a></div></div></div></div>';
  });
  assert.equal(node(await observe(), '编辑').context, '原始标题');
  const draftRow = await observe({ query: '编辑' });
  assert.equal(node(draftRow, '编辑').context, '原始标题');
  await region.locator('.title').evaluate((label) => { label.textContent = '其他草稿'; });
  await action(draftRow, '编辑', 'stale_node');
  await region.evaluate((section) => {
    section.innerHTML = '<button class="demo-toolbar-button"><svg width="18" height="18"></svg></button>';
    const button = section.querySelector('button');
    button.scrollIntoView({ block: 'center' });
    button.onclick = () => { throw new Error('Unexpected toolbar click'); };
    button.onmouseenter = () => {
      section.dataset.hovered = 'yes';
      const tip = document.createElement('div');
      tip.setAttribute('role', 'tooltip');
      const rect = button.getBoundingClientRect();
      tip.style.cssText = `position:fixed;top:${rect.bottom + 4}px;left:${rect.left}px;width:80px`;
      tip.textContent = '插入图片';
      section.append(tip);
    };
    button.onmouseleave = () => section.querySelector('[role=tooltip]').remove();
  });
  assert.equal(node(await observe({ query: '图片' }), '插入图片'), undefined);
  assert.equal(await region.getAttribute('data-hovered'), null);
  const toolbar = await observe({ query: '图片', probe_toolbar: true });
  assert.ok(node(toolbar, '插入图片'));
  await region.locator('button').evaluate((el) => { el.innerHTML = '<svg width="24"></svg>'; });
  await action(toolbar, '插入图片', 'stale_node');

  await region.evaluate((section) => {
    section.innerHTML = '<button class="demo-toolbar-button"><i></i></button><div class="demo-tooltip" style="position:fixed;inset:0;pointer-events:none"><span style="position:fixed;left:-99999px">添加图片</span></div>';
    const button = section.querySelector('button');
    const text = section.querySelector('span');
    button.scrollIntoView({ block: 'center' });
    button.onmouseenter = () => {
      const rect = button.getBoundingClientRect();
      text.style.left = rect.left + 'px';
      text.style.top = (rect.bottom + 4) + 'px';
    };
    button.onmouseleave = () => { text.style.left = '-99999px'; };
  });
  assert.equal(node(await observe({ query: '图片' }), '添加图片'), undefined);
  const parked = await observe({ query: '图片', probe_toolbar: true });
  assert.ok(node(parked, '添加图片'));
  assert.ok(parked.toolbar_probe.hovered >= 1 && parked.toolbar_probe.identified >= 1)
  // Background tabs throttle timers. A tooltip already present after hover
  // must not require a timer turn for every preceding toolbar button.
  await region.evaluate(section => {
    section.innerHTML = ''
    for (let i = 0; i < 17; i++) {
      const icon = document.createElement('button')
      icon.className = 'demo-toolbar-button'
      icon.innerHTML = '<i></i>'
      const hint = document.createElement('span')
      hint.setAttribute('role', 'tooltip')
      hint.textContent = i === 15 ? '插入图片' : '格式 ' + i
      hint.style.cssText = 'position:fixed;display:none;pointer-events:none'
      icon.onmouseenter = () => {
        const rect = icon.getBoundingClientRect()
        Object.assign(hint.style, { display: 'block', left: rect.left + 'px', top: rect.bottom + 'px' })
      }
      icon.onmouseleave = () => { hint.style.display = 'none' }
      section.append(icon, hint)
    }
    section.scrollIntoView({ block: 'center' })
  })
  const manyIcons = await observe({ query: '图片', probe_toolbar: true })
  assert.ok(node(manyIcons, '插入图片'))

  // A rich editor handles paste itself. The agent may not assign HTML,
  // erase an existing draft or silently fall back if the site ignores it.
  await region.evaluate(section => {
    section.innerHTML = '<div aria-label="示例正文" contenteditable="true"><p><br></p></div>'
    const body = section.querySelector('div')
    body.addEventListener('paste', e => {
      if (body.dataset.ignore) return
      e.preventDefault()
      const range = getSelection().getRangeAt(0)
      range.deleteContents()
      range.insertNode(range.createContextualFragment(e.clipboardData.getData('text/html')))
    })
  })
  const richPaste = async (text, mode, error) => {
    const view = await observe({ detail: 'editor' })
    return call(id, 'type', {
      capture_id: view.capture_id, node_id: node(view, '示例正文').node_id, text,
      action_id: randomUUID().replaceAll('-', ''), format: 'markdown', mode
    }, error)
  }
  // Playwright forces CSS focus even for background tabs. Reproduce the
  // inactive window's selector result only on this isolated test field.
  await worker.evaluate(tabId => chrome.scripting.executeScript({
    target: { tabId },
    world: 'ISOLATED',
    func: () => {
      const editor = document.querySelector('#live-targets div')
      editor.matches = selector => selector === ':focus' ? false : Element.prototype.matches.call(editor, selector)
    },
  }), tabId)
  const receipt = await richPaste('**后台段落**', 'replace')
  assert.equal(receipt.status, 'dispatched')
  assert.equal(await region.locator('div strong').textContent(), '后台段落')
  // A toolbar may save the current selection and replace it when the user confirms.
  const toolbarInsert = await region.locator('div').evaluate(editor => {
    const range = getSelection().getRangeAt(0).cloneRange()
    const selected = range.toString()
    range.deleteContents()
    const image = document.createElement('img')
    range.insertNode(image)
    const prefix = document.createRange()
    prefix.selectNodeContents(editor)
    prefix.setEndBefore(image)
    return { selected, text: editor.textContent.trim(), afterText: prefix.toString().trim() }
  })
  assert.deepEqual(toolbarInsert, { selected: '', text: '后台段落', afterText: '后台段落' })
  // A handler that installs a different selection owns it, even before
  // dispatch returns. Leave that range unchanged and report it.
  await region.locator('div').evaluate(editor => {
    editor.innerHTML = '<p><br></p>'
    editor.addEventListener('paste', () => {
      const chosen = document.createRange()
      chosen.selectNodeContents(editor.querySelector('strong'))
      getSelection().removeAllRanges()
      getSelection().addRange(chosen)
    }, { once: true })
  })
  await richPaste('保留**指定范围**', 'replace')
  assert.equal(await region.locator('div').evaluate(() => getSelection().toString()), '指定范围')
  const selectedView = await observe({ detail: 'editor' })
  assert.equal(selectedView.editors.find(e => e.node_id === node(selectedView, '示例正文').node_id).selection_active, true)
  // The background window has no CSS focus, but the document owns this
  // editor. A draft click must preserve the editor's selection.
  await call(id, 'click', {
    capture_id: selectedView.capture_id, node_id: node(selectedView, '示例正文').node_id,
    action_id: randomUUID().replaceAll('-', ''), draft_only: true
  })
  assert.equal(await region.locator('div').evaluate(editor => document.activeElement === editor), true)
  assert.equal(await region.locator('div').evaluate(() => getSelection().toString()), '指定范围')
  // A model-driven editor can mirror the pre-paste selection into a new
  // range when it redraws the empty paragraph. Never start with select-all.
  for (const placeholder of ['', '<span contenteditable="false" data-placeholder>输入正文</span>']) {
    await region.locator('div').evaluate((editor, hint) => {
      editor.innerHTML = '<p>' + hint + '<br></p>'
      editor.addEventListener('paste', event => {
        event.preventDefault()
        event.stopImmediatePropagation()
        const selection = getSelection()
        const caret = selection.isCollapsed && selection.anchorNode === editor.firstChild
        editor.innerHTML = event.clipboardData.getData('text/html')
        selection.selectAllChildren(editor)
        if (caret) selection.collapseToEnd()
      }, { capture: true, once: true })
    }, placeholder)
    await richPaste('保留首段', 'replace')
    assert.equal(await region.locator('div').evaluate(() => getSelection().isCollapsed), true,
      'paste starts at a caret in the empty paragraph')
  }
  // A redraw can replace the Range and select exactly the text just pasted,
  // from the editor root to the text endpoint before a trailing empty block.
  for (const [deferred, suffix, collapse] of [
    [false, '', true], [true, '', true], ['nested', '', true], ['interrupted', '', false], [false, '\n\n', true], [true, '\r\n\r\n', true],
    ['placeholder', '\n\n', true], ['placeholder-interrupted', '\n\n', false], ['later', '\n\n', false],
    [false, '  \n\n', false] // Markdown drops the spaces. Do not assume the text is identical.
  ]) {
    await region.locator('div').evaluate((editor, defer) => {
      const placeholder = defer === 'placeholder' || defer === 'placeholder-interrupted'
      editor.innerHTML = placeholder ? '<p><span contenteditable="false" data-placeholder>请输入正文</span><br></p>' : '<p><br></p>'
      editor.addEventListener('paste', event => {
        event.preventDefault()
        event.stopImmediatePropagation()
        const html = event.clipboardData.getData('text/html')
        const redraw = () => {
          editor.innerHTML = html + '<p><br></p>'
          const text = editor.firstChild.firstChild
          const select = () => getSelection().setBaseAndExtent(editor, 0, text, text.length)
          if (defer === 'later') setTimeout(select, 0)
          else select()
        }
        if (placeholder) {
          // Removing an empty editor's hint and rendering the paste are separate mutations.
          editor.querySelector('[data-placeholder]').remove()
          if (defer === 'placeholder-interrupted') editor.dispatchEvent(new Event('keydown', { bubbles: true }))
          setTimeout(redraw, 0)
        } else if (defer === 'nested' || defer === 'interrupted') {
          queueMicrotask(() => {
            if (defer === 'interrupted') editor.dispatchEvent(new Event('pointerdown', { bubbles: true }))
            queueMicrotask(redraw)
          })
        } else if (defer) queueMicrotask(redraw)
        else redraw()
      }, { capture: true, once: true })
    }, deferred)
    await richPaste('正文不能被图片替换' + suffix, 'replace')
    if (typeof deferred === 'string') await page.evaluate(() => new Promise(resolve => setTimeout(resolve, 0)))
    const caret = await region.locator('div').evaluate(editor => {
      const s = getSelection()
      return [s.isCollapsed, s.focusNode === editor.firstChild.firstChild, s.focusOffset]
    })
    assert.deepEqual(caret, [collapse, true, '正文不能被图片替换'.length], JSON.stringify({ deferred, suffix }))
  }
  // A redraw after an image can select every new block, including formatted
  // text, without selecting earlier paragraphs. Never collapse a wider range.
  for (const kind of ['sync', 'microtask', 'block', 'block-user', 'block-skip', 'prefix', 'partial', 'changed', 'media', 'previous', 'later']) {
    await region.locator('div').evaluate((editor, kind) => {
      editor.innerHTML = '<p>已有段落</p><figure contenteditable="false"><img alt="已插图"></figure><p><br></p>'
      editor.addEventListener('paste', event => {
        event.preventDefault()
        event.stopImmediatePropagation()
        const html = event.clipboardData.getData('text/html')
        const redraw = () => {
          const doc = new DOMParser().parseFromString(html, 'text/html')
          if (kind === 'microtask') {
            for (const item of doc.querySelectorAll('ul,blockquote')) item.replaceChildren(...item.children)
          }
          editor.lastChild.before(...doc.body.children)
          if (kind === 'media') editor.children[2].append(document.createElement('img'))
          if (kind === 'previous') editor.firstChild.textContent = '旧段落发生改变'
          const end = editor.lastChild.previousSibling.lastChild
          if (kind === 'changed') end.data += '改'
          const select = () => {
            if (kind.startsWith('block')) {
              if (kind === 'block-user') editor.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }))
              const start = editor.children[2]
              if (kind === 'block-skip') start.before(document.createElement('p'))
              getSelection().setBaseAndExtent(start, 0, end, end.length)
            } else getSelection().setBaseAndExtent(editor, kind === 'prefix' ? 1 : 2,
              end, end.length - (kind === 'partial' ? 1 : 0))
          }
          if (kind === 'later') setTimeout(select, 0)
          else select()
        }
        if (kind === 'microtask') queueMicrotask(redraw)
        else redraw()
      }, { capture: true, once: true })
    }, kind)
    await richPaste('**要点**与[入口](https://example.net/)\n\n## 标题\n\n- 列表\n\n> 引用\n\n最后一段\n\n', 'append')
    if (kind === 'later') await page.evaluate(() => new Promise(resolve => setTimeout(resolve, 0)))
    const caret = await region.locator('div').evaluate(el => {
      const s = getSelection()
      return [s.isCollapsed, s.focusNode === el.lastChild.previousSibling.lastChild, s.focusOffset]
    })
    assert.deepEqual(caret, [['sync', 'microtask', 'block'].includes(kind), true, kind === 'partial' ? 3 : kind === 'changed' ? 5 : 4], kind)
  }
  // A block editor can select just the new text node after an image.
  for (const kind of ['entire', 'partial', 'user', 'changed', 'skipped']) {
    await region.locator('div').evaluate((editor, kind) => {
      editor.innerHTML = '<p>已有段落</p><figure contenteditable="false"><img></figure><p><br></p>'
      editor.addEventListener('paste', event => {
        event.preventDefault()
        event.stopImmediatePropagation()
        const p = editor.lastChild
        p.textContent = event.clipboardData.getData('text/plain')
        if (kind === 'skipped') p.before(document.createElement('p'))
        if (kind === 'changed') p.firstChild.appendData('改')
        p.insertAdjacentHTML('afterend', '<p><br></p>')
        if (kind === 'user') editor.dispatchEvent(new PointerEvent('pointerdown', { bubbles: true }))
        getSelection().setBaseAndExtent(p.firstChild, kind === 'partial' ? 1 : 0, p.firstChild, p.textContent.length)
      }, { capture: true, once: true })
    }, kind)
    await richPaste('图后的一行普通文字', 'append')
    assert.equal(await region.locator('div').evaluate(() => getSelection().isCollapsed), kind === 'entire', kind)
  }
  // A selection restored by the editor after focus must stop the paste.
  await region.locator('div').evaluate(editor => {
    editor.blur()
    editor.innerHTML = '<p><br></p>'
    editor.addEventListener('focus', () => {
      queueMicrotask(() => getSelection().selectAllChildren(editor))
    }, { once: true })
  })
  await richPaste('不能替换新选区', 'replace', 'stale_node')
  assert.equal(await region.locator('div').evaluate(editor => editor.innerHTML), '<p><br></p>')
  await region.locator('div').evaluate(el => { el.innerHTML = '<p><br></p>' })
  await region.evaluate(section => {
    const field = document.createElement('input')
    section.append(field)
    const editor = section.querySelector('div')
    field.focus()
    editor.addEventListener('focus', () => field.focus(), { once: true })
  })
  await richPaste('不得粘贴到其他字段', 'replace', 'stale_node')
  assert.equal(await region.locator('div').textContent(), '')
  await region.locator('input').evaluate(el => el.remove())
  const richReceipt = await richPaste('## 分节\n\n**要点**与[入口](https://example.net/)', 'replace')
  assert.equal(richReceipt.status, 'dispatched')
  assert.equal(richReceipt.value_checked, false)
  await richPaste('不应覆盖', 'replace', 'editor_not_empty')
  await region.locator('div').evaluate(body => body.insertAdjacentHTML('beforeend', '<figure contenteditable="false"><img alt="本地配图"></figure>'))
  await richPaste('> 例子\n\n- `代码`', 'append')
  assert.equal(await region.locator('div').evaluate(() => getSelection().isCollapsed), true)
  const richView = await observe({ detail: 'editor' })
  const richBody = richView.editors.find(e => e.node_id === node(richView, '示例正文').node_id)
  const inlineLink = node(richView, '入口')
  assert.equal(inlineLink.tag, 'a')
  assert.equal(inlineLink.contenteditable, undefined)
  assert(!richView.editors.some(e => e.node_id === inlineLink.node_id))
  await action(richView, '入口', 'node_not_actionable', '不允许改写链接')
  assert.deepEqual(richBody.formatting, { h2: 1, strong: 1, a: 1, blockquote: 1, ul: 1, li: 1, code: 1 })
  assert.match(richBody.text, /分节\n\n要点与入口\n\n\[图片1\]\n\n例子/)
  await region.locator('div').evaluate(body => { body.dataset.ignore = 'true' })
  await richPaste('不应重发', 'append', 'action_unconfirmed')
  assert.doesNotMatch(await region.innerText(), /不应重发|不应覆盖/)
  // An editor can expose a synthetic title as a real input value.
  await region.evaluate(section => {
    section.innerHTML = '<input placeholder="请输入文章标题" value="【无标题】">' +
      '<button>填写标题才可自动保存</button><pre aria-label="示例源码" contenteditable="true"><br></pre>'
  })
  const titleText = '请输入文章标题'
  const initialTitle = await observe({ detail: 'editor' })
  const defaultTitle = initialTitle.editors.find(e => e.node_id === node(initialTitle, titleText).node_id)
  assert.equal(defaultTitle.empty, true)
  assert.equal(defaultTitle.default_title, true)
  const setFreshTitle = (view, error) => call(id, 'type', {
    capture_id: view.capture_id, node_id: node(view, titleText).node_id, text: '新稿示例',
    action_id: randomUUID().replaceAll('-', ''), empty_only: true
  }, error)
  await region.locator('pre').evaluate(el => { el.textContent = '已有正文' })
  await setFreshTitle(initialTitle, 'editor_not_empty')
  assert.equal(await region.locator('input').inputValue(), '【无标题】')
  await region.locator('pre').evaluate(el => { el.innerHTML = '<br>' })
  await region.locator('button').evaluate(el => { el.textContent = '已保存' })
  await setFreshTitle(await observe({ detail: 'editor' }), 'editor_not_empty')
  await region.locator('button').evaluate(el => { el.textContent = '填写标题才可自动保存' })
  await setFreshTitle(await observe({ detail: 'editor' }))
  assert.equal(await region.locator('input').inputValue(), '新稿示例')
  await setFreshTitle(await observe({ detail: 'editor' }), 'editor_not_empty')
  // In draft mode a submit needs explicit draft intent, including implicit
  // form buttons and submitters associated through the form attribute.
  await region.evaluate(section => {
    section.innerHTML = '<form id="action-form">' +
      '<button>Continue</button><button type="submit">确认提交</button>' +
      '<button type="submit" aria-label="Save draft">Continue anyway</button>' +
      '<input type="image" alt="Next" width="40" height="20">' +
      '<button type="reset">Clear fields</button><button type="button">Format text</button>' +
      '<button type="submit">存入草稿</button></form>' +
      '<button form="action-form">Proceed</button>' +
      '<input form="action-form" type="submit" aria-label="Save as draft" value="Save as draft">';
    section.querySelector('form').onsubmit = event => {
      event.preventDefault();
      section.dataset.submits = (section.dataset.submits || '') + '1';
    };
    section.onclick = () => { section.dataset.clicks = (section.dataset.clicks || '') + '1'; };
  });
  const draftClick = async (label, error) => {
    const view = await observe({ query: label });
    await call(id, 'click', {
      capture_id: view.capture_id, node_id: node(view, label).node_id,
      action_id: randomUUID().replaceAll('-', ''), draft_only: true,
    }, error);
  };
  for (const label of ['Continue', '确认提交', 'Save draft', 'Next', 'Clear fields', 'Proceed']) {
    await draftClick(label, 'draft_only');
  }
  assert.equal(await region.getAttribute('data-clicks'), null);
  await draftClick('Format text');
  assert.equal(await region.getAttribute('data-submits'), null);
  await draftClick('存入草稿');
  await draftClick('Save as draft');
  assert.equal(await region.getAttribute('data-submits'), '11');
  await action(await observe(), 'Continue');
  assert.equal(await region.getAttribute('data-submits'), '111');
  await region.evaluate(section => {
    section.innerHTML = '<form><button aria-label="Save draft">Save draft</button></form>';
    const button = section.querySelector('button');
    button.onpointerdown = () => { button.textContent = 'Confirm'; };
    section.querySelector('form').onsubmit = e => { e.preventDefault(); section.dataset.submits += '1'; };
  });
  await draftClick('Save draft', 'action_unconfirmed');
  assert.equal(await region.getAttribute('data-submits'), '111');
  await region.evaluate(section => { section.onclick = null; });

  await region.evaluate(section => {
    section.innerHTML = '<button>预览并发布</button><input aria-label="草稿标题" value="保留旧标题">';
    section.querySelector('button').onclick = () => { section.dataset.didPublish = 'yes'; };
  });
  const protectedDraft = await observe();
  await call(id, 'click', {
    capture_id: protectedDraft.capture_id, node_id: node(protectedDraft, '预览并发布').node_id,
    action_id: randomUUID().replaceAll('-', ''), draft_only: true,
  }, 'draft_only');
  assert.equal(await region.getAttribute('data-did-publish'), null);
  const existingDraftView = await observe();
  await call(id, 'type', {
    capture_id: existingDraftView.capture_id, node_id: node(existingDraftView, '草稿标题').node_id,
    action_id: randomUUID().replaceAll('-', ''), text: '改写', empty_only: true,
  }, 'editor_not_empty');
  assert.equal(await region.locator('input').inputValue(), '保留旧标题');
  await region.evaluate(section => {
    section.innerHTML = '<button type="button"><svg width="24" height="24"></svg></button>'
    section.firstChild.onclick = () => { section.dataset.guessed = 'yes' }
  })
  for (const label of ['', '撤销', '撤消', '撤消 (Ctrl+Z)', 'Redo']) {
    await region.locator('button').evaluate((button, label) => button.setAttribute('aria-label', label), label)
    const toolbar = await observe()
    const button = toolbar.nodes.find(item => item.tag === 'button' && item.label === (label || 'button'))
    await call(id, 'click', { capture_id: toolbar.capture_id, node_id: button.node_id,
      action_id: randomUUID().replaceAll('-', ''), draft_only: true }, 'draft_only')
    assert.equal(await region.getAttribute('data-guessed'), null)
  }
  await region.locator('button').evaluate(button => button.setAttribute('aria-label', '图片'))
  const namedButton = await observe()
  await call(id, 'click', { capture_id: namedButton.capture_id, node_id: node(namedButton, '图片').node_id,
    action_id: randomUUID().replaceAll('-', ''), draft_only: true })
  assert.equal(await region.getAttribute('data-guessed'), 'yes')
  await region.evaluate(section => {
    section.innerHTML = '<a href="#unknown" style="display:block;width:90px;height:28px"></a>'
    section.firstChild.onclick = e => { e.preventDefault(); section.dataset.followed = 'yes' }
  })
  const unknownLink = await observe()
  await call(id, 'click', {
    capture_id: unknownLink.capture_id, node_id: unknownLink.nodes.find(n => n.tag === 'a' && n.label === 'a').node_id,
    action_id: randomUUID().replaceAll('-', ''), draft_only: true
  }, 'draft_only')
  assert.equal(await region.getAttribute('data-followed'), null)
  await region.locator('a').evaluate(a => a.setAttribute('aria-label', '草稿管理'))
  const namedLink = await observe()
  await call(id, 'click', {
    capture_id: namedLink.capture_id, node_id: node(namedLink, '草稿管理').node_id,
    action_id: randomUUID().replaceAll('-', ''), draft_only: true
  })
  assert.equal(await region.getAttribute('data-followed'), 'yes')

  // A targeted query may omit the source field. Leaving a populated
  // editor can open a native confirmation that stalls all other tabs.
  await region.evaluate(section => {
    section.innerHTML = '<a href="#previous">返回</a><pre contenteditable="true">已有正文</pre>'
    section.firstChild.onclick = event => { event.preventDefault(); section.dataset.left = 'yes' }
  })
  const back = async expected => {
    const view = await observe({ query: '返回' })
    await call(id, 'click', {
      capture_id: view.capture_id, node_id: node(view, '返回').node_id,
      action_id: randomUUID().replaceAll('-', ''), draft_only: true
    }, expected)
  }
  await back('draft_only')
  assert.equal(await region.getAttribute('data-left'), null)
  await region.locator('pre').evaluate(editor => editor.replaceChildren(document.createElement('br')))
  await back()
  assert.equal(await region.getAttribute('data-left'), 'yes')


  await region.evaluate(section => {
    section.innerHTML = '<div aria-label="图文正文" contenteditable><p><span class="ProseMirror-widget" contenteditable="false">请输入正文</span><br></p></div>';
  });
  const blankHint = await observe({ detail: 'editor' });
  const bodyId = node(blankHint, '图文正文').node_id;
  assert.equal(blankHint.editors.find(e => e.node_id === bodyId).empty, true);
  await call(id, 'type', {
    capture_id: blankHint.capture_id, node_id: bodyId, text: '新正文',
    action_id: randomUUID().replaceAll('-', ''), empty_only: true,
  });
  assert.equal(await region.locator('div').innerText(), '新正文');
  await region.locator('div').evaluate(el => {
    el.parentElement.classList.add('demo-editor');
    el.className = 'ProseMirror';
    el.innerHTML = '<p class="placeholder"><span contenteditable="false">请输入正文</span><br class="ProseMirror-trailingBreak"></p>';
  });
  const decoratedHint = await observe({ detail: 'editor' });
  assert.equal(decoratedHint.editors.find(e => e.node_id === node(decoratedHint, '图文正文').node_id).empty, true);
  await region.locator('div').evaluate(el => {
    el.innerHTML = '<div class="demo-placeholder ProseMirror-widget" contenteditable="false">请输入正文</div>' +
      '<p><img class="ProseMirror-separator" alt="" style="display:none"><br class="ProseMirror-trailingBreak"></p>';
  })
  const proseMirror = await observe({ detail: 'editor' })
  const proseId = node(proseMirror, '图文正文').node_id
  assert.equal(proseMirror.editors.find(e => e.node_id === proseId).empty, true)
  await call(id, 'type', {
    capture_id: proseMirror.capture_id, node_id: proseId, text: '正文第一段',
    action_id: randomUUID().replaceAll('-', ''), empty_only: true,
  })
  assert.equal(await region.locator('.ProseMirror > p').innerText(), '正文第一段')
  const typed = await observe({ detail: 'editor' })
  assert.equal(typed.editors.find(e => e.node_id === node(typed, '图文正文').node_id).text.trim(), '正文第一段')
  await region.locator('.ProseMirror').evaluate(el => {
    el.innerHTML = '<p><br class="ProseMirror-trailingBreak"></p>'
    el.addEventListener('input', () => {
      el.insertAdjacentHTML('beforeend', '<p><br class="ProseMirror-trailingBreak"></p>')
    }, { once: true })
  })
  const trailing = await observe({ detail: 'editor' })
  await call(id, 'type', {
    capture_id: trailing.capture_id, node_id: node(trailing, '图文正文').node_id,
    action_id: randomUUID().replaceAll('-', ''), text: '正文第一段', empty_only: true,
  })
  assert.equal(await region.locator('.ProseMirror').textContent(), '正文第一段')
  await region.locator('.ProseMirror').evaluate(el => {
    el.innerHTML = '<div class="demo-placeholder ProseMirror-widget" contenteditable="false">请输入正文</div>' +
      '<p><img src="/image" hidden><br class="ProseMirror-trailingBreak"></p>'
  })
  const hiddenContent = await observe({ detail: 'editor' })
  const imageEditor = node(hiddenContent, '图文正文').node_id
  assert.equal(hiddenContent.editors.find(e => e.node_id === imageEditor).empty, false)
  await call(id, 'type', {
    capture_id: hiddenContent.capture_id, node_id: imageEditor, text: '不可覆盖',
    action_id: randomUUID().replaceAll('-', ''), empty_only: true,
  }, 'editor_not_empty')
  await region.locator('.ProseMirror').evaluate(el => {
    el.innerHTML = '<p><br class="ProseMirror-trailingBreak"></p>'
    el.addEventListener('input', () => {
      el.innerHTML = '<p>第一段</p><p><br class="ProseMirror-trailingBreak"></p><p>第二段</p>' +
        '<p><span class="ProseMirror-widget" contenteditable="false"></span><br class="ProseMirror-trailingBreak"></p>'
    }, { once: true })
  })
  const decorated = await observe({ detail: 'editor' })
  await call(id, 'type', {
    capture_id: decorated.capture_id, node_id: node(decorated, '图文正文').node_id,
    action_id: randomUUID().replaceAll('-', ''), text: '第一段\n\n第二段', empty_only: true,
  })
  const firstLine = '开头' + '文'.repeat(50)
  await region.locator('.ProseMirror').evaluate((el, text) => {
    el.innerHTML = '<p><br></p>'
    el.addEventListener('input', () => {
      el.innerHTML = '<p data-track></p><p><br></p>'
      el.firstElementChild.textContent = text
    }, { once: true })
  }, firstLine)
  const plainBreak = await observe({ detail: 'editor' })
  await call(id, 'type', {
    capture_id: plainBreak.capture_id, node_id: node(plainBreak, '图文正文').node_id,
    action_id: randomUUID().replaceAll('-', ''), text: firstLine, empty_only: true,
  })
  const plainRead = await observe({ detail: 'editor' })
  assert.equal(plainRead.editors.find(e => e.node_id === node(plainRead, '图文正文').node_id).text, firstLine + '\n\n')
  const nextBlock = '段'.repeat(442) + '\n\n' + '末'.repeat(17)
  await region.locator('.ProseMirror').evaluate((el, text) => {
    el.lastElementChild.insertAdjacentHTML('beforebegin', '<div contenteditable="false"><img alt="第一张"></div>')
    el.addEventListener('input', () => {
      // Chromium may already have split the inserted lines into paragraphs.
      // The editor keeps the first paragraph and image and replaces the tail.
      el.replaceChildren(el.firstElementChild, el.children[1])
      for (const line of text.split('\n')) {
        const p = document.createElement('p')
        if (line) p.textContent = line
        else p.append(document.createElement('br'))
        el.append(p)
      }
      el.insertAdjacentHTML('beforeend', '<p><br></p>')
      getSelection().collapse(el.lastElementChild.previousElementSibling.firstChild, 3)
    }, { once: true })
  }, nextBlock)
  const beforeAppend = await observe({ detail: 'editor' })
  await call(id, 'type', {
    capture_id: beforeAppend.capture_id, node_id: node(beforeAppend, '图文正文').node_id,
    action_id: randomUUID().replaceAll('-', ''), text: nextBlock, mode: 'append',
  })
  await region.locator('.ProseMirror').evaluate(el => {
    const selection = getSelection()
    const image = document.createElement('img')
    image.alt = '第二张'
    selection.getRangeAt(0).insertNode(image)
  })
  const afterInsert = await observe({ detail: 'editor' })
  const inserted = afterInsert.editors.find(e => e.node_id === node(afterInsert, '图文正文').node_id)
  assert.equal(inserted.images, 2)
  assert.ok(inserted.text.includes(nextBlock + '\n[图片2]'))
  await region.locator('.ProseMirror').evaluate(el => {
    el.innerHTML = '<p><br></p>'
    el.addEventListener('input', () => { el.innerHTML = '<p>被改写</p><p><br></p>' }, { once: true })
  })
  const changed = await observe({ detail: 'editor' })
  await call(id, 'type', {
    capture_id: changed.capture_id, node_id: node(changed, '图文正文').node_id,
    action_id: randomUUID().replaceAll('-', ''), text: firstLine, empty_only: true,
  }, 'input_rejected')
  await region.locator('.ProseMirror').evaluate(el => {
    el.innerHTML = '<p>先不要发布</p><div contenteditable="false"><img alt="首图"></div><div><br class="ProseMirror-trailingBreak"></div>'
    el.addEventListener('input', () => {
      el.innerHTML = '<p>先不要发布</p><div contenteditable="false"><img alt="首图"></div>' +
        '<div>下一段</div><div>这句不能断开。</div><div><br class="ProseMirror-trailingBreak"></div>'
      getSelection().collapse(el.children[3].firstChild, 2)
    }, { once: true })
  })
  const appendMedia = await observe({ detail: 'editor' })
  await call(id, 'type', {
    capture_id: appendMedia.capture_id, node_id: node(appendMedia, '图文正文').node_id,
    action_id: randomUUID().replaceAll('-', ''), text: '下一段\n这句不能断开。', mode: 'append',
  })
  assert.equal(await region.locator('.ProseMirror').evaluate(el => {
    const selection = getSelection()
    return selection.isCollapsed && selection.anchorNode === el.lastChild && selection.anchorOffset === 0
  }), true)
  await region.locator('.ProseMirror').evaluate(el => {
    el.blur()
    el.addEventListener('click', () => { el.dataset.clicked = 'true' }, { once: true })
  })
  const focusBody = await observe({ detail: 'editor' })
  await call(id, 'click', {
    capture_id: focusBody.capture_id, node_id: node(focusBody, '图文正文').node_id,
    action_id: randomUUID().replaceAll('-', ''), draft_only: true,
  })
  assert.equal(await region.locator('.ProseMirror').evaluate(el => el.matches(':focus') && !el.dataset.clicked), true)
  await region.locator('.ProseMirror').evaluate(el => {
    el.innerHTML = '<p>开头</p><span class="cke_widget_wrapper" contenteditable="false">' +
      '<img alt="同一配图"><span class="cke_widget_drag_handler_container"><img class="cke_widget_drag_handler"></span>' +
      '<button><img alt="移除"></button><img hidden><img style="display:none"></span>' +
      '<p>中间</p><span contenteditable="false"><img alt="同一配图"><img alt="第三张"></span>' +
      '<p>结尾<img class="ProseMirror-separator" alt=""></p>'
  })
  const widget = await observe({ detail: 'editor' })
  const body = widget.editors.find(e => e.node_id === node(widget, '图文正文').node_id)
  assert.equal(body.images, 3)
  assert.equal(body.text.replace(/\s/g, ''), '开头[图片1]中间[图片2][图片3]结尾')
  assert.equal(body.empty, false)
  await region.evaluate(section => section.classList.remove('demo-editor'));
  await region.locator('.ProseMirror').evaluate(el => { el.innerHTML = '<p>请输入正文</p>' })
  const realDraft = await observe({ detail: 'editor' });
  const draftBody = node(realDraft, '图文正文').node_id;
  assert.equal(realDraft.editors.find(e => e.node_id === draftBody).empty, false);
  await call(id, 'type', {
    capture_id: realDraft.capture_id, node_id: draftBody, text: '不可覆盖',
    action_id: randomUUID().replaceAll('-', ''), empty_only: true,
  }, 'editor_not_empty');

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
