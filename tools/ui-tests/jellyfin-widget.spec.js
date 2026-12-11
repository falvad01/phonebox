// The Jellyfin widget: the three sections from /api/jellyfin (the demo answers as the agent would, from a made-up server),
// the options that hide them, what it says when something is missing, and Settings › General › Jellyfin, where the API key is
// write-only and belongs to the address it was saved for.
const { test, expect } = require('@playwright/test');

const ADA = 'a1'.padStart(32, '0');
const server = { enabled: true, url: 'http://192.168.1.10:8096', apiKey: 'abc123', userId: ADA, userName: 'Ada' };
const widget = (options = {}, size = { w: 12, h: 6 }) => [{ id: 'jf', type: 'jellyfin', x: 0, y: 0, ...size, options }];
const config = (widgets, jellyfin = server, language = 'en') => ({
  night: { enabled: false }, rules: [], shortcuts: [], display: { language }, jellyfin, pages: [{ id: 'one', title: 'One', widgets }],
});

async function open(page, cfg, at = '/panel/') {
  await page.goto('/panel/');
  await page.evaluate((c) => { localStorage.clear(); localStorage.setItem('pb-demo-config', JSON.stringify(c)); }, cfg);
  await page.goto(at);
  await page.reload();
}
const section = (page, title) => page.locator('.w-jellyfin .jf-section').filter({ has: page.locator('.w-title', { hasText: title }) });

/** Replaces the agent's answer, keeping the demo for everything else; `window.__jf` can be changed while the panel runs. */
async function answer(page, value) {
  await page.addInitScript((v) => {
    window.__jf = v;
    let real;
    Object.defineProperty(window, 'fetch', { configurable: true, get: () => async (url, init) => {
      const path = String(url?.url || url);
      if (/\/api\/jellyfin\/poster/.test(path) && window.__noPosters) {
        window.__noPosters++;
        return window.__stall ? new Promise(() => {}) : new Response('', { status: 404 });
      }
      if (!/\/api\/jellyfin(\?|$)/.test(path)) return real(url, init);
      window.__asked = (window.__asked || 0) + 1;
      if (window.__jf === 'slow') return new Promise((done, fail) => {
        window.__fail = () => fail(new TypeError('late'));
        window.__answer = (v) => done(new Response(JSON.stringify(v), { headers: { 'Content-Type': 'application/json' } }));
      });
      if (window.__jf === 'down') throw new TypeError('down');
      return new Response(JSON.stringify(window.__jf), { headers: { 'Content-Type': 'application/json' } });
    }, set: (f) => { real = f; } });
  }, value);
}
const nothing = { errorKind: null, userError: null, playing: [], resume: [], latest: [] };

test('the three sections show titles, people, progress and posters', async ({ page }) => {
  await page.addInitScript(() => {
    const create = URL.createObjectURL;
    window.__posters = 0; // counted in the page, so a reload starts again
    URL.createObjectURL = (b) => { window.__posters++; return create.call(URL, b); };
  });
  await open(page, config(widget()));
  const now = page.locator('.jf-now');
  await expect(now).toHaveCount(1);
  await expect(now.locator('.jf-title')).toHaveText('Harbour Lights');
  await expect(now.locator('.jf-sub').first()).toHaveText('S2 E5 · The Long Tide');
  await expect(now.locator('.jf-who')).toHaveText('Linus · Living room TV');
  await expect(now.locator('.jf-time')).toContainText('/ 52:00');
  const resume = section(page, 'Continue watching').locator('.jf-tile');
  await expect(resume.locator('.jf-name')).toHaveText(['The Paper Comet', 'Northern Line', 'Small Gardens']);
  await expect(resume.locator('.jf-sub')).toHaveText(['2023', 'S1 E3', 'S4 E1 · Next up']);
  await expect(resume.locator('.jf-bar')).toHaveCount(2);
  await expect(resume.first().locator('.jf-bar i')).toHaveAttribute('style', /width: 62%/);
  await expect(section(page, 'Latest additions').locator('.jf-tile')).toHaveCount(6);
  // one per poster: Harbour Lights is both playing and among the latest, and is fetched once
  await expect(page.locator('.w-jellyfin img')).toHaveCount(10);
  expect(await page.evaluate(() => window.__posters)).toBe(9);
  // neither the address nor the key is anywhere on the panel
  expect(await page.locator('.w-jellyfin').innerHTML()).not.toMatch(/192\.168|abc123/);
});

test('each section can be hidden, and the number of posters is an option', async ({ page }) => {
  await open(page, config(widget({ playing: false, resume: false, limit: 2 })));
  await expect(section(page, 'Latest additions').locator('.jf-tile')).toHaveCount(2);
  await expect(section(page, 'Now playing')).toBeHidden();
  await expect(section(page, 'Continue watching')).toBeHidden();
});

test('it says what is missing', async ({ page }) => {
  const note = page.locator('.w-jellyfin .jf-note');
  await open(page, config(widget(), { ...server, enabled: false }));
  await expect(note).toHaveText('Turn on Jellyfin in Settings › General');
  await open(page, config(widget(), { enabled: true, url: server.url }));
  await expect(note).toHaveText('Enter the server address and the API key in Settings › General › Jellyfin');
  await open(page, config(widget(), { ...server, userId: null }));
  await expect(note).toHaveText('Choose a user in Settings › General › Jellyfin');
  await expect(page.locator('.jf-now')).toHaveCount(1); // what is playing needs no user
});

test('a failure replaces the rows, and they come back', async ({ page }) => {
  await page.clock.install();
  const film = { id: 'f'.repeat(32), title: 'A film', name: null, season: null, episode: null, year: 2020, progress: null, poster: null, tag: null };
  const good = { state: 'ok', ...nothing, latest: [film] };
  await answer(page, good);
  await open(page, config(widget()));
  const tiles = page.locator('.jf-tile'), note = page.locator('.jf-note');
  await page.clock.runFor(2000);
  await expect(tiles).toHaveCount(1);
  await expect(page.locator('.jf-initials')).toHaveText('AF');
  for (const [value, text] of [[{ state: 'error', ...nothing, errorKind: 'auth' }, 'Jellyfin refused the API key'],
    [{ state: 'error', ...nothing, errorKind: 'timeout' }, "The Jellyfin server can't be reached"], ['down', 'Unavailable']]) {
    await page.evaluate((v) => { window.__jf = v; }, value);
    await page.clock.runFor(12_000);
    await expect(note).toHaveText(text);
    await expect(tiles).toHaveCount(0);
  }
  await page.evaluate((v) => { window.__jf = v; }, good);
  await page.clock.runFor(12_000);
  await expect(tiles).toHaveCount(1);
  await expect(note).toBeHidden();
});

const asked = (page) => page.evaluate(() => window.__asked || 0);
const turnTo = async (page, i) => { // the page slides in real time, whatever the page's clock says
  await page.locator('#dots .dot').nth(i).click();
  await expect(page.locator('#dots .dot').nth(i)).toHaveClass('dot on');
};
const film = { id: 'f'.repeat(32), title: 'A film', name: null, season: null, episode: null, year: 2020, progress: null, poster: 'f'.repeat(32), tag: 'a' };

test('the server is asked only for the page that is showing', async ({ page }) => {
  await page.clock.install();
  await answer(page, { state: 'ok', ...nothing, latest: [film] });
  const cfg = config([{ id: 'c', type: 'clock', x: 0, y: 0, w: 6, h: 4, options: {} }]);
  cfg.pages.push({ id: 'two', title: 'Two', widgets: widget() });
  await open(page, cfg);
  await page.clock.runFor(30_000);
  expect(await asked(page)).toBe(0); // mounted on the neighbouring page
  await turnTo(page, 1);
  await page.clock.runFor(3000);
  expect(await asked(page)).toBe(1);
  await expect(page.locator('.jf-tile')).toHaveCount(1);
  await turnTo(page, 0);
  await page.clock.runFor(30_000);
  expect(await asked(page)).toBe(1);
});

test('the server is not asked for a Smart Stack card that is not showing', async ({ page }) => {
  await page.clock.install();
  await answer(page, { state: 'ok', ...nothing, latest: [film] });
  const stack = (first, second) => config([{ id: 's', type: 'stack', x: 0, y: 0, w: 12, h: 6, options: { interval: 0, widgets: [first, second] } }]);
  const clock = { id: 'c', type: 'clock', enabled: true, options: {} }, jf = { id: 'j', type: 'jellyfin', enabled: true, options: {} };
  await open(page, stack(clock, jf));
  await expect(page.locator('.stack-item')).toHaveCount(2);
  await page.clock.runFor(30_000);
  expect(await asked(page)).toBe(0);
  await open(page, stack(jf, clock)); // the same card in front is asked for
  await page.clock.runFor(3000);
  expect(await asked(page)).toBe(1);
});

test('one read at a time, however slow the answer is', async ({ page }) => {
  await page.clock.install();
  await answer(page, 'slow');
  await open(page, config(widget()));
  await page.clock.runFor(13_000);
  expect(await asked(page)).toBe(1); // past the 10 s interval, before its own time is up
  await page.evaluate((v) => { window.__jf = v; window.__fail(); }, { state: 'ok', ...nothing, latest: [film] });
  await page.clock.runFor(3000);
  expect(await asked(page)).toBe(2);
  await expect(page.locator('.jf-tile')).toHaveCount(1);
});

test('a poster that failed is asked for again after a minute, with the same rows', async ({ page }) => {
  await page.clock.install();
  await page.addInitScript(() => { window.__noPosters = 1; });
  await answer(page, { state: 'ok', ...nothing, latest: [{ ...film, poster: '61'.padStart(32, '0') }] });
  await open(page, config(widget()));
  const tries = () => page.evaluate(() => window.__noPosters - 1);
  await page.clock.runFor(3000);
  await expect(page.locator('.jf-initials')).toHaveText('AF');
  expect(await tries()).toBe(1);
  await page.clock.runFor(30_000);
  expect(await tries()).toBe(1);
  await page.clock.runFor(50_000);
  expect(await tries()).toBe(2);
  await expect(page.locator('.jf-tile')).toHaveCount(1);
});

test('a poster that never arrives is given up and asked for again', async ({ page }) => {
  await page.clock.install();
  await page.addInitScript(() => { window.__noPosters = 1; window.__stall = true; });
  await answer(page, { state: 'ok', ...nothing, latest: [film] });
  await open(page, config(widget()));
  const tries = () => page.evaluate(() => window.__noPosters - 1);
  await page.clock.runFor(3000);
  expect(await tries()).toBe(1);
  await page.clock.runFor(20_000); // its 15 s are over
  await page.clock.runFor(75_000); // and so is the minute after that
  expect(await tries()).toBe(2);
});

test('an answer that comes after the page was left asks for no posters until it is back', async ({ page }) => {
  await page.clock.install();
  await page.addInitScript(() => { window.__noPosters = 1; });
  await answer(page, 'slow');
  const cfg = config(widget());
  cfg.pages.push({ id: 'two', title: 'Two', widgets: [{ id: 'c', type: 'clock', x: 0, y: 0, w: 6, h: 4, options: {} }] });
  await open(page, cfg);
  await page.clock.runFor(2000);
  expect(await asked(page)).toBe(1);
  await turnTo(page, 1);
  await page.evaluate((v) => window.__answer(v), { state: 'ok', ...nothing, latest: [film] });
  await page.clock.runFor(3000);
  expect(await page.evaluate(() => window.__noPosters - 1)).toBe(0);
  await turnTo(page, 0);
  await page.clock.runFor(1500);
  await expect(page.locator('.jf-tile')).toHaveCount(1);
  expect(await page.evaluate(() => window.__noPosters - 1)).toBe(1);
});

test('with only Now playing and nothing on, it says so', async ({ page }) => {
  await answer(page, { state: 'ok', ...nothing });
  await open(page, config(widget({ resume: false, latest: false })));
  await expect(page.locator('.jf-note')).toHaveText('Nothing playing');
});

test('names from the server are text, never markup', async ({ page }) => {
  const item = { id: 'e'.repeat(32), title: '<img src=x onerror=window.__hit=1>', name: '<b>x</b>', season: 1, episode: 1, year: null, progress: 5, poster: null, tag: null };
  await answer(page, { state: 'ok', ...nothing, playing: [{ item, user: '<i>u</i>', device: 'TV', paused: true, position: 60, duration: 600 }] });
  await open(page, config(widget()));
  await expect(page.locator('.jf-title')).toHaveText(item.title);
  await expect(page.locator('.jf-who')).toHaveText('<i>u</i> · TV');
  await expect(page.locator('.jf-time')).toContainText('⏸ 1:00 / 10:00');
  expect(await page.evaluate(() => window.__hit)).toBeUndefined();
});

test('a small widget scrolls instead of cutting the lists, and it speaks the panel language', async ({ page }) => {
  await open(page, config(widget({}, { w: 3, h: 2 }), server, 'it'));
  await expect(section(page, 'Continua a guardare')).toHaveCount(1);
  const body = page.locator('.jf-body');
  await expect(body).toHaveCSS('overflow-y', 'auto');
  expect(await body.evaluate((e) => e.scrollHeight > e.clientHeight && e.scrollWidth <= e.clientWidth)).toBe(true);
});

const saved = (page) => page.evaluate(() => JSON.parse(localStorage.getItem('pb-demo-config')).jellyfin);
const save = async (page) => { await page.locator('#save').click(); await expect(page.locator('#save')).toBeDisabled(); };

test('settings: connect loads the users, and the chosen one is saved', async ({ page }) => {
  await open(page, config([], { enabled: false }), '/settings/#s/connections/jellyfin');
  await page.locator('#jellyfinConnect').click();
  await expect(page.locator('#jellyfinState')).toHaveText(/^Enter an address that starts with https/);
  await page.locator('#jellyfinUrl').fill('http://192.168.1.10:8096');
  await page.locator('#jellyfinConnect').click();
  await expect(page.locator('#jellyfinState')).toHaveText('Enter the API key');
  await page.locator('#jellyfinKey').fill('abc123');
  await page.locator('#jellyfinConnect').click();
  await expect(page.locator('#jellyfinState')).toHaveText('Connected. Users: 2');
  await page.locator('#jellyfinUser').selectOption({ label: 'Linus' });
  await save(page);
  expect(await saved(page)).toMatchObject({ apiKey: 'abc123', userName: 'Linus', userId: 'a2'.padStart(32, '0') });
  // the page has only "a key is set" from now on, and the next save keeps it
  await expect(page.locator('#jellyfinKey')).toHaveValue('');
  await expect(page.locator('#jellyfinKey')).toHaveAttribute('placeholder', '••••••••');
  await expect(page.locator('#jellyfinUser')).toHaveValue('a2'.padStart(32, '0'));
  await page.locator('#jellyfinUser').selectOption('');
  await save(page);
  expect((await saved(page)).apiKey).toBe('abc123');
});

test('settings: a changed address says the key is needed again; changing it back does not', async ({ page }) => {
  await open(page, config([]), '/settings/#s/connections/jellyfin');
  const again = page.locator('#jellyfinKeyAgain');
  await expect(page.locator('#jellyfinUrl')).toHaveValue(server.url);
  await expect(again).toBeHidden();
  await page.locator('#jellyfinUrl').fill('https://other.example');
  await expect(again).toBeVisible();
  await expect(page.locator('#jellyfinKey')).toHaveAttribute('placeholder', '');
  await page.locator('#jellyfinUrl').fill(server.url + '/');
  await expect(again).toBeHidden();
  await page.locator('#jellyfinUrl').fill('https://other.example');
  await page.locator('#jellyfinKey').fill('new1');
  await expect(again).toBeHidden();
  await save(page);
  expect(await saved(page)).toMatchObject({ url: 'https://other.example', apiKey: 'new1' });
  await expect(again).toBeHidden();
});

test('settings: an address or a key that cannot be used is refused on save, and stays to be corrected', async ({ page }) => {
  await open(page, config([]), '/settings/#s/connections/jellyfin');
  const refused = async (text) => {
    await page.locator('#save').click();
    await expect(page.locator('#toast')).toContainText(text);
    await expect(page.locator('#save')).toBeEnabled();
    expect(await saved(page)).toMatchObject({ url: server.url, apiKey: server.apiKey });
  };
  for (const url of ['http://8.8.8.8:8096', 'ftp://192.168.1.10', 'https://user:pw@media.example', 'https://media.example/?x=1']) {
    await page.locator('#jellyfinUrl').fill(url);
    await refused('The Jellyfin address must start with');
    await expect(page.locator('#jellyfinUrl')).toHaveValue(url);
  }
  await page.locator('#jellyfinUrl').fill(server.url);
  await page.locator('#jellyfinKey').fill('no"quotes');
  await refused('letters and digits');
  await page.locator('#jellyfinConnect').click();
  await expect(page.locator('#jellyfinState')).toHaveText('Jellyfin refused the API key');
});

test('settings: a choice made while the users load is kept', async ({ page }) => {
  await open(page, config([]), '/settings/#s/connections/jellyfin');
  await expect(page.locator('#jellyfinUrl')).toHaveValue(server.url);
  await page.evaluate(() => {
    const real = window.fetch;
    window.fetch = (url, init) => (String(url).includes('/api/jellyfin/test')
      ? new Promise((done) => { window.__users = (users) => done(new Response(JSON.stringify({ ok: true, errorKind: null, users }), { headers: { 'Content-Type': 'application/json' } })); })
      : real(url, init));
  });
  const connect = async () => {
    await page.evaluate(() => { window.__users = null; });
    await page.locator('#jellyfinConnect').click();
    await page.waitForFunction(() => !!window.__users);
  };
  const only = [{ id: ADA, name: 'Ada' }], user = page.locator('#jellyfinUser');
  await connect();
  await user.selectOption('');
  await page.evaluate((u) => window.__users(u), only);
  await expect(page.locator('#jellyfinState')).toHaveText('Connected. Users: 1');
  await expect(user).toHaveValue('');
  await connect(); // without a later choice the only user is picked
  await page.evaluate((u) => window.__users(u), only);
  await expect(user).toHaveValue(ADA);
});

test('settings: an answer that comes after Revert leaves the reverted form alone', async ({ page }) => {
  await open(page, config([], { ...server, userId: null, userName: null }), '/settings/#s/connections/jellyfin');
  await expect(page.locator('#jellyfinUrl')).toHaveValue(server.url);
  await page.evaluate(() => {
    const real = window.fetch;
    window.fetch = (url, init) => (String(url).includes('/api/jellyfin/test')
      ? new Promise((done) => { window.__users = (users) => done(new Response(JSON.stringify({ ok: true, errorKind: null, users }), { headers: { 'Content-Type': 'application/json' } })); })
      : real(url, init));
  });
  await page.locator('#jellyfinCard .switch').click(); // an unrelated change, so Revert can be pressed
  await expect(page.locator('#revert')).toBeEnabled();
  await page.locator('#jellyfinConnect').click();
  await page.waitForFunction(() => !!window.__users);
  await page.locator('#revert').click();
  await expect(page.locator('#revert')).toBeDisabled();
  await page.evaluate((u) => window.__users(u), [{ id: ADA, name: 'Ada' }]);
  await expect(page.locator('#jellyfinState')).toHaveText('');
  await expect(page.locator('#jellyfinUser')).toHaveValue('');
  await expect(page.locator('#revert')).toBeDisabled();
});

test('settings: a stored address that cannot be used does not block other settings, and spaces are no key', async ({ page }) => {
  await open(page, config([], { enabled: false, url: 'nowhere' }), '/settings/#s/connections/jellyfin');
  await page.locator('#jellyfinKey').fill('abc1');
  await save(page);
  expect(await saved(page)).toMatchObject({ url: 'nowhere', apiKey: 'abc1' });
  await page.locator('#jellyfinCard .switch').click();
  await page.locator('#save').click();
  await expect(page.locator('#toast')).toContainText('The Jellyfin address must start with');
  const put = (jellyfin) => page.evaluate(async (j) => {
    const c = await (await fetch('/api/settings')).json();
    return (await fetch('/api/settings', { method: 'PUT', body: JSON.stringify({ ...c, jellyfin: j }) })).status;
  }, jellyfin);
  expect(await put({ enabled: false, url: ' https://media.example ', apiKey: '  ' })).toBe(200);
  expect(await saved(page)).toEqual({ enabled: false, url: 'https://media.example' });
});

test('settings: the saved key can be removed, and typing then emptying the field keeps it removed', async ({ page }) => {
  await open(page, config([]), '/settings/#s/connections/jellyfin');
  await page.locator('#jellyfinKeyRemove').click();
  await expect(page.locator('#jellyfinKeyRemove')).toBeHidden();
  await page.locator('#jellyfinKey').fill('x');
  await page.locator('#jellyfinKey').fill('');
  await save(page);
  expect((await saved(page)).apiKey).toBeUndefined();
});

test('settings: a key removed through Apply JSON stays removed when a key is typed and cleared', async ({ page }) => {
  await open(page, config([]), '/settings/#advanced');
  // the settings are filled in after the page loads: wait for them before reading
  await expect(page.locator('#json')).toHaveValue(/"jellyfin"/);
  const json = JSON.parse(await page.locator('#json').inputValue());
  json.jellyfin.apiKey = '';
  await page.locator('#json').fill(JSON.stringify(json));
  await page.locator('#applyJson').click();
  await expect(page.locator('#jsonErr')).toHaveText('');
  await page.goto('/settings/#s/connections/jellyfin');
  await page.locator('#jellyfinKey').fill('x');
  await page.locator('#jellyfinKey').fill('');
  await save(page);
  expect((await saved(page)).apiKey).toBeUndefined();
});
