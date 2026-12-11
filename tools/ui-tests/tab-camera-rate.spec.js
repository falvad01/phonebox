// The browser tab camera's share page (agent/PhoneBox.Agent/cast.html) follows a rate saved in the settings during a
// share: a stuck read of the settings is given up, and the shared track is asked for the new rate.
const { test, expect } = require('@playwright/test');
const fs = require('fs');
const path = require('path');

const CAST = fs.readFileSync(path.join(__dirname, '..', '..', 'agent', 'PhoneBox.Agent', 'cast.html'), 'utf8');

test('a stuck rate read is given up, and a new rate is asked of the shared track', async ({ page }) => {
  test.setTimeout(60_000);
  let reads = 0;
  // the page's first read (1 fps), then one that never answers, then the rate saved meanwhile (10 fps)
  await page.route('**/api/config', (route) => {
    reads++;
    if (reads === 2) return; // left hanging
    const fps = reads === 1 ? 1 : 10;
    return route.fulfill({ json: { config: { cameras: [{ id: 'tab1', kind: 'tab', fps }] } } });
  });
  await page.route('**/api/camera/tab?*', (route) => route.fulfill({ json: { wanted: false } }));
  await page.route('**/cast?id=tab1', (route) => route.fulfill({ contentType: 'text/html', body: CAST }));
  await page.addInitScript(() => {
    window.__asked = [];
    navigator.mediaDevices.getDisplayMedia = async (opts) => {
      window.__asked.push(opts.video.frameRate.ideal);
      const canvas = document.createElement('canvas');
      canvas.width = 64; canvas.height = 36;
      canvas.getContext('2d').fillRect(0, 0, 64, 36);
      const stream = canvas.captureStream(1);
      const track = stream.getVideoTracks()[0];
      const settings = track.getSettings.bind(track);
      track.getSettings = () => ({ ...settings(), displaySurface: 'browser' });
      track.applyConstraints = async (c) => { window.__asked.push(c.frameRate.ideal); };
      return stream;
    };
  });
  await page.goto('/cast?id=tab1');
  await expect.poll(() => reads).toBe(1);
  // the read has to be applied, not only asked for, before the share starts with its rate
  await expect.poll(() => page.evaluate(() => (typeof fps === 'undefined' ? null : fps))).toBe(1);
  await page.locator('#choose').click();
  await expect.poll(() => page.evaluate(() => window.__asked)).toEqual([1]);
  // the share's first read hangs; after SEND_MS it is given up and the next one brings 10 fps
  await expect.poll(() => reads, { timeout: 4000 }).toBe(2);
  await expect.poll(() => page.evaluate(() => window.__asked), { timeout: 20_000 }).toEqual([1, 10]);
  expect(reads).toBeGreaterThanOrEqual(3);
});
