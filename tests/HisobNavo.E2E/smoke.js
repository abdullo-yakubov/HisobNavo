// Smoke: login redirect, registration, customer creation, then every page renders
// without the Blazor error UI and without horizontal overflow at 360px.
const { run, randomPhone } = require('./lib');

const PAGES = ['/debts', '/pos', '/products', '/inventory', '/sales', '/shifts', '/money', '/suppliers',
  '/purchase-orders', '/reports', '/branches', '/staff', '/billing', '/onboarding', '/assistant',
  '/notifications', '/audit', '/sync', '/settings', '/more', '/payment-methods', '/data'];

run('smoke', async ({ page, step, shot, BASE }) => {
  await step('root-redirects-to-login', async () => {
    await page.goto(BASE + '/');
    await page.waitForURL(/\/login/, { timeout: 60000 });
    await page.waitForSelector('input[type=password]');
    await shot('01-login');
  });

  await step('register', async () => {
    await page.goto(BASE + '/register');
    const inputs = page.locator('form input.input');
    await inputs.nth(0).waitFor({ timeout: 60000 });
    await inputs.nth(0).fill('Smoke Shop');
    await inputs.nth(1).fill('Dushanbe');
    await inputs.nth(2).fill('Smoke Owner');
    await page.fill('input[type=tel]', randomPhone('+99290'));
    await page.fill('input[type=password]', 'Smoke-Passw0rd-1');
    await page.click('button[type=submit]');
    await page.waitForURL(u => !/register|login/.test(u.toString()), { timeout: 30000 });
    await page.waitForLoadState('networkidle');
    await shot('02-after-register');
  });

  await step('create-customer', async () => {
    await page.goto(BASE + '/debts/new');
    await page.locator('form input.input').first().waitFor();
    await page.locator('form input.input').first().fill('Alisher Test');
    await page.fill('form input[type=tel]', randomPhone('+99293'));
    await page.click('button[type=submit]');
    await page.waitForURL(/\/debts\/[0-9a-f-]{36}$/, { timeout: 30000 });
    await page.waitForLoadState('networkidle');
    await shot('03-customer');
  });

  for (const p of PAGES) {
    await step('page ' + p, async () => {
      await page.goto(BASE + p);
      await page.waitForLoadState('networkidle');
      await page.waitForTimeout(300);
      if (await page.locator('#blazor-error-ui').isVisible()) throw new Error('blazor error UI visible');
      const overflow = await page.evaluate(() => document.documentElement.scrollWidth - window.innerWidth);
      if (overflow > 2) throw new Error(`horizontal overflow ${overflow}px at 360px`);
      await shot('page' + p.replace(/\//g, '_'));
    });
  }
});
