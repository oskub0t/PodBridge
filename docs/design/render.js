// Renders the design previews to PNG (2x, crisp). Needs Playwright with Chromium:  node docs/design/render.js
//   battery-chart.html → battery-chart-light.png, battery-chart-dark.png
//   settings.html      → settings-light.png, settings-dark.png (as it opens: "More" collapsed),
//                        settings-expanded-light.png, settings-expanded-dark.png (every disclosure open)
const path = require('path');
const { chromium } = require('playwright');

(async () => {
  const browser = await chromium.launch();
  const page = await browser.newPage({ viewport: { width: 620, height: 400 }, deviceScaleFactor: 2 });
  const url = name => 'file://' + path.join(__dirname, name);
  for (const theme of ['light', 'dark']) {
    await page.goto(`${url('battery-chart.html')}?theme=${theme}`);
    await page.locator('.page').screenshot({ path: path.join(__dirname, `battery-chart-${theme}.png`) });

    for (const [suffix, query] of [['', ''], ['-expanded', '&expanded=1']]) {
      await page.goto(`${url('settings.html')}?theme=${theme}${query}`);
      await page.waitForLoadState('networkidle');
      await page.locator('#window').screenshot({ path: path.join(__dirname, `settings${suffix}-${theme}.png`) });
    }
  }
  await browser.close();
})();
