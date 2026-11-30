// Renders battery-chart.html to battery-chart-light.png and battery-chart-dark.png (2x, crisp).
// Needs Playwright with Chromium:  node docs/design/render.js
const path = require('path');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 620, height: 400 }, deviceScaleFactor: 2 });
  const file = 'file://' + path.join(__dirname, 'battery-chart.html');
  for (const theme of ['light', 'dark']) {
    await page.goto(`${file}?theme=${theme}`);
    await page.locator('.page').screenshot({ path: path.join(__dirname, `battery-chart-${theme}.png`) });
  }
  await browser.close();
})();
