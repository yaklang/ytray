import assert from 'node:assert/strict'
import { mkdir, mkdtemp, readFile, rm, writeFile } from 'node:fs/promises'
import { tmpdir } from 'node:os'
import { join, resolve } from 'node:path'
import { chromium } from 'playwright-core'
import { resolveChromiumPath } from './resolve-chromium.mjs'

// A new profile for each version cannot exercise the cached MV3 worker.
const current = resolve(import.meta.dirname, '..', '.output/chrome-mv3-enterprise')
const { key, version } = JSON.parse(await readFile(join(current, 'manifest.json'), 'utf8'))
assert.ok(key)
const executablePath = await resolveChromiumPath()
const root = await mkdtemp(join(tmpdir(), 'ytray-upgrade-'))
const profile = join(root, 'profile')
const old = join(root, 'previous')
const launch = folder => chromium.launchPersistentContext(profile, {
  executablePath, headless: false,
  args: ['--headless=new', '--disable-extensions-except=' + folder, '--load-extension=' + folder],
})
const probe = page => page.evaluate(() => chrome.runtime.sendMessage({ action: 'bridge.worker.version' }))
try {
  await mkdir(old)
  await writeFile(join(old, 'manifest.json'), JSON.stringify({
    name: 'YTray upgrade fixture', version: '0.0.1', key, manifest_version: 3,
    background: { service_worker: 'background.js', type: 'module' },
  }))
  await writeFile(join(old, 'background.js'),
    "chrome.runtime.onMessage.addListener((_, sender, reply) => { reply({ok:false, error:'未知扩展操作'}) })")
  await writeFile(join(old, 'test.html'), '<title>Previous version</title>')
  let origin
  const previous = await launch(old)
  try {
    const worker = previous.serviceWorkers()[0] || await previous.waitForEvent('serviceworker')
    origin = 'chrome-extension://' + new URL(worker.url()).host
    const page = previous.pages()[0]
    await page.goto(origin + '/test.html')
    assert.equal((await probe(page)).ok, false)
  } finally {
    await previous.close()
  }

  // Only this disposable fixture opts in to reloading unpacked extensions.
  const preferences = join(profile, 'Default', 'Preferences')
  const settings = JSON.parse(await readFile(preferences, 'utf8'))
  settings.extensions ??= {}
  settings.extensions.ui = { ...settings.extensions.ui, developer_mode: true }
  await writeFile(preferences, JSON.stringify(settings))
  const restored = await launch(current)
  try {
    const url = origin + '/ytray-bootstrap.html?connectionOnly=1'
    let page = restored.pages()[0]
    await page.goto(url)
    assert.equal(await page.evaluate(() => chrome.runtime.getManifest().version), version)
    const first = await probe(page)
    if (first.data?.version !== version) {
      await page.evaluate(() => { setTimeout(() => chrome.runtime.reload(), 50) })
      await new Promise(resolve => setTimeout(resolve, 1200))
      page = await restored.newPage()
      await page.goto(url)
    }
    assert.equal((await probe(page)).data?.version, version)
    console.log(JSON.stringify({ version, reloaded: first.data?.version !== version }))
  } finally {
    await restored.close()
  }
} finally {
  await rm(root, { recursive: true, force: true })
}
