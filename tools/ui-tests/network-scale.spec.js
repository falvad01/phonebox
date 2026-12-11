const { test, expect } = require('@playwright/test');

test('the network floor affects chart height and preserves live rates and large spikes', async ({ page }) => {
  await page.goto('/panel/');
  const result = await page.evaluate(async () => {
    const { cfg, D, hist } = await import('/panel/main.js');
    const { W } = await import('/panel/registry.js');
    document.body.dataset.theme = 'default';
    D.state = { pc: { cpu: 40, netDownBps: 980, netUpBps: 490 } };
    hist.down.splice(0, hist.down.length, 0, 980);
    hist.up.splice(0, hist.up.length, 0, 490);
    hist.cpu.splice(0, hist.cpu.length, 0, 40);

    const draw = (type, o) => {
      const box = document.body.appendChild(document.createElement('div'));
      const widget = W[type].create(box, { o });
      const canvas = box.querySelector('canvas');
      canvas.style.cssText = 'width:200px;height:100px';
      const strokes = [];
      let y;
      const context = {
        clearRect() {}, beginPath() {}, moveTo() {}, lineTo(x, next) { y = next; }, closePath() {},
        createLinearGradient: () => ({ addColorStop() {} }),
        fill() {},
        stroke() {
          if (context.lineWidth > 1) strokes.push((canvas.height - y) / (canvas.height - 4 * devicePixelRatio));
        },
      };
      canvas.getContext = () => context;
      widget.update();
      const reading = box.querySelector(type === 'stat' ? '.t-val' : '.s-main').textContent;
      box.remove();
      return { strokes, reading };
    };

    const automatic = draw('stat', { metric: 'net' });
    const disabled = draw('stat', { metric: 'net', netMinKBps: 0 });
    const floor = draw('stat', { metric: 'net', netMinKBps: 10 });
    const mixed = draw('chart', { metrics: ['down', 'up', 'cpu'], netMinKBps: 10 });
    cfg.display.networkSpeedUnit = 'bits';
    const bitFloor = draw('stat', { metric: 'net', netMinKBps: 10 });
    const bitMixed = draw('chart', { metrics: ['down', 'up', 'cpu'], netMinKBps: 10 });
    cfg.display.networkSpeedUnit = 'bytes';
    hist.down.push(20_000);
    D.state.pc.netDownBps = 20_000;
    const spike = draw('stat', { metric: 'net', netMinKBps: 10 });
    return { automatic, disabled, floor, mixed, bitFloor, bitMixed, spike };
  });

  expect(result.disabled).toEqual(result.automatic);
  expect(result.automatic.strokes[0]).toBeCloseTo(1 / 1.15);
  expect(result.floor.strokes[0]).toBeCloseTo(0.098, 3);
  expect(result.floor.reading).toBe(result.automatic.reading);
  expect(result.floor.reading).toMatch(/980\s*B\/s/);
  expect(result.mixed.strokes).toHaveLength(3);
  expect(result.mixed.strokes[0]).toBeCloseTo(0.098, 3);
  expect(result.mixed.strokes[1]).toBeCloseTo(0.049, 3);
  expect(result.mixed.strokes[2]).toBeCloseTo(0.4, 3);
  expect(result.bitFloor.reading).toMatch(/8\s*Kbps/);
  expect(result.bitFloor.strokes).toEqual(result.floor.strokes);
  expect(result.bitMixed.strokes).toEqual(result.mixed.strokes);
  expect(result.spike.strokes[0]).toBeCloseTo(1 / 1.15);
});

test('settings offer the floor when a widget shows network traffic', async ({ page }) => {
  await page.goto('/settings/#pages');
  await page.waitForFunction(() => cfg && cfg.pages);
  const selectWidget = (type, options) => page.evaluate(({ type, options }) => {
    const p = curPage();
    p.widgets.push({ id: type + '-scale-test', type, x: 0, y: 0, w: 6, h: 3, options });
    selWidget = p.widgets.length - 1;
    renderInspector();
  }, { type, options });
  const inspector = page.locator('#inspector');
  const floor = inspector.locator('.field', { hasText: 'Minimum network chart scale' }).locator('input');
  const currentOptions = () => page.evaluate(() => curPage().widgets[selWidget].options);
  await selectWidget('stat', { metric: 'cpu' });
  await expect(floor).toHaveCount(0);
  const metric = inspector.locator('.field', { has: page.getByText('Metric', { exact: true }) }).locator('select');
  await metric.selectOption('net');
  await expect(floor).toHaveValue('0');
  await floor.fill('10');
  await floor.press('Tab');
  await expect.poll(currentOptions).toMatchObject({ metric: 'net', netMinKBps: 10 });
  await metric.selectOption('cpu');
  await expect(floor).toHaveCount(0);
  await metric.selectOption('net');
  await expect(floor).toHaveValue('10');

  await selectWidget('chart', { metrics: ['cpu'] });
  await expect(floor).toHaveCount(0);
  const download = inspector.getByRole('checkbox', { name: 'Download', exact: true });
  const upload = inspector.getByRole('checkbox', { name: 'Upload', exact: true });
  await download.press('Space');
  await expect(floor).toHaveValue('0');
  await expect(download).toBeFocused();
  await page.keyboard.press('Tab');
  await expect(upload).toBeFocused();
  await page.keyboard.press('Space');
  await expect(upload).toBeChecked();
  await expect(upload).toBeFocused();
  await download.press('Space');
  await expect(floor).toHaveValue('0');
  await upload.press('Space');
  await expect(floor).toHaveCount(0);
  await expect(upload).toBeFocused();
});

test('network speed units save in Settings and apply to network widgets', async ({ page }) => {
  await page.goto('/panel/style.css');
  await page.evaluate(() => {
    localStorage.setItem('pb-demo-config', JSON.stringify({
      display: { language: 'en' }, night: { enabled: false }, shortcuts: [],
      pages: [{ id: 'network', title: 'Network', widgets: [
        { id: 'network-tile', type: 'stat', x: 0, y: 0, w: 4, h: 3, options: { metric: 'net', netMinKBps: 10 } },
        { id: 'cpu-gauge', type: 'gauge', x: 4, y: 0, w: 4, h: 3, options: { metric: 'cpu' } },
        { id: 'network-chart', type: 'chart', x: 8, y: 0, w: 4, h: 3, options: { metrics: ['down', 'up'], netMinKBps: 20 } },
      ] }],
    }));
  });
  await page.goto('/settings/#s/data/ping');
  const units = page.getByRole('combobox', { name: 'Network speed units' });
  await expect(units).toHaveValue('bytes');
  await units.selectOption('bits');
  await page.locator('#save').click();
  await expect(page.locator('#toast')).toHaveText(/^Saved/);
  await page.reload();
  await expect(units).toHaveValue('bits');

  await page.goto('/panel/');
  const readings = page.locator('.w-stat .t-val small, .w-chart .s-main .multi b');
  await expect(readings).toHaveText(Array(3).fill(/\b[KMG]?bps$/));
  await expect(page.locator('.w-stat .t-sub')).toContainText(/\b[KMG]?bps/);
  await expect(page.locator('.w-gauge .g-val small')).toHaveText('%');
  expect(await page.evaluate(async () => {
    const { cfg, fmtRate } = await import('/panel/main.js');
    return {
      floors: cfg.pages[0].widgets.map(widget => widget.options.netMinKBps ?? null),
      rates: [null, 0, 100, 22_000, 187_500, 125_000_000].map(fmtRate),
    };
  })).toEqual({
    floors: [10, null, 20],
    rates: [['—', ''], ['0', 'bps'], ['800', 'bps'], ['176', 'Kbps'], ['1.5', 'Mbps'], ['1.0', 'Gbps']],
  });

  await page.goto('/settings/#s/data/ping');
  await units.selectOption('bytes');
  await page.locator('#save').click();
  await expect(page.locator('#toast')).toHaveText(/^Saved/);
  await page.goto('/panel/');
  await expect(readings).toHaveText(Array(3).fill(/\b[KMG]?B\/s$/));
});

test('bits per second are written the way the language writes its bytes', async ({ page }) => {
  await page.goto('/panel/');
  const result = await page.evaluate(async () => {
    const { cfg, fmtRate } = await import('/panel/main.js');
    cfg.display.networkSpeedUnit = 'bits';
    const read = (lang) => { window.PhoneBoxI18n.setLang(lang); return [1000, 2e6, 3e8, 100].map((b) => fmtRate(b).join(' ')); };
    const out = { en: read('en'), ru: read('ru'), de: read('de') };
    cfg.display.networkSpeedUnit = 'bytes';
    out.ruBytes = read('ru');
    window.PhoneBoxI18n.setLang('en');
    return out;
  });
  expect(result.en).toEqual(['8 Kbps', '16.0 Mbps', '2.4 Gbps', '800 bps']);
  expect(result.ru).toEqual(['8 Кбит/с', '16.0 Мбит/с', '2.4 Гбит/с', '800 бит/с']);
  expect(result.de).toEqual(['8 kbit/s', '16.0 Mbit/s', '2.4 Gbit/s', '800 bit/s']);
  expect(result.ruBytes[0]).toBe('1 КБ/с');
});
