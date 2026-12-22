// End-to-end business flow: register, switch UI to Russian, issue and repay a debt by card,
// create a product and attach a photo, open a shift, sell at the POS (confirming the out-of-stock dialog), check sales, search the help center, open a support ticket and issue a partner API key.
const { run, settle, randomPhone } = require('./lib');

run('flow', async ({ page, step, shot, BASE }) => {
  await step('register', async () => {
    await page.goto(BASE + '/register');
    const inputs = page.locator('form input.input');
    await inputs.nth(0).waitFor({ timeout: 60000 });
    await inputs.nth(0).fill('Flow Shop');
    await inputs.nth(2).fill('Flow Owner');
    await page.fill('input[type=tel]', randomPhone('+99291'));
    await page.fill('input[type=password]', 'Flow-Passw0rd-1');
    await page.click('button[type=submit]');
    await page.waitForURL(u => !/register|login/.test(u.toString()), { timeout: 30000 });
    await settle(page);
  });

  await step('language-switch-ru', async () => {
    await page.goto(BASE + '/settings');
    await settle(page);
    await page.locator('.tabs button', { hasText: 'Русский' }).first().click({ timeout: 20000 });
    await settle(page);
    const text = await page.locator('body').innerText();
    if (!/Настройки|Язык|Главная/.test(text)) throw new Error('UI not switched to Russian');
    await shot('01-settings-ru');
  });

  await step('customer-issue-and-card-repay', async () => {
    await page.goto(BASE + '/debts/new');
    await page.locator('form input.input').first().waitFor();
    await page.locator('form input.input').first().fill('Farrukh Flow');
    await page.click('button[type=submit]');
    await page.waitForURL(/\/debts\/[0-9a-f-]{36}$/, { timeout: 30000 });
    await settle(page);

    await page.click('button.btn.danger.grow');
    await page.locator('.modal input.amount').fill('150');
    await page.click('.modal button[type=submit]');
    await page.locator('.modal').waitFor({ state: 'detached', timeout: 15000 });
    await settle(page);
    await shot('02-after-issue');
    if (!/150[,.]00/.test(await page.locator('body').innerText())) throw new Error('balance 150,00 not shown after issue');

    await page.click('button.btn.success.grow');
    await page.locator('.modal input.amount').fill('50');
    const select = page.locator('.modal select');
    const card = await select.locator('option').evaluateAll(os => (os.find(o => /card|карт|корт/i.test(o.textContent)) || os[0]).value);
    await select.selectOption(card);
    await page.click('.modal button[type=submit]');
    await page.locator('.modal').waitFor({ state: 'detached', timeout: 15000 });
    await settle(page);
    await shot('03-after-repay');
    if (!/100[,.]00/.test(await page.locator('body').innerText())) throw new Error('balance 100,00 not shown after repayment');
  });

  await step('create-product', async () => {
    await page.goto(BASE + '/products/new');
    await page.locator('form input.input').first().waitFor();
    await page.locator('form input.input').first().fill('Choy sabz');
    await page.locator('form input.amount').first().fill('12,50');
    await page.click('form button[type=submit]');
    await page.waitForURL(u => !/products\/new/.test(u.toString()), { timeout: 15000 });
    await settle(page);
    await shot('04-product');
  });

  await step('product-photo', async () => {
    // 1×1 PNG: the browser re-encodes it to JPEG (RequestImageFileAsync) before upload.
    const png = Buffer.from('iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNk+M9QDwADhgGAWjR9awAAAABJRU5ErkJggg==', 'base64');
    await page.locator('.photo-card input[type=file]').setInputFiles({ name: 'tea.png', mimeType: 'image/png', buffer: png });
    await page.locator('img.product-photo').waitFor({ timeout: 15000 });
    const src = await page.locator('img.product-photo').getAttribute('src');
    if (!src || !src.startsWith('data:image/jpeg;base64,')) throw new Error('unexpected photo src: ' + (src || '').slice(0, 40));
    await page.reload();
    await page.locator('img.product-photo').waitFor({ timeout: 15000 });
    await shot('04b-product-photo');
  });

  await step('open-shift', async () => {
    await page.goto(BASE + '/shifts');
    await settle(page);
    await page.locator('input.amount').first().fill('100');
    await page.click('button.btn.primary.block');
    await settle(page);
    await shot('05-shift-open');
    if (await page.locator('button.btn.danger.block').count() === 0) throw new Error('close-shift button not shown');
  });

  await step('pos-sale', async () => {
    await page.goto(BASE + '/pos');
    await settle(page);
    await page.locator('input.search').fill('Choy');
    await page.locator('button.list-item', { hasText: 'Choy sabz' }).first().click({ timeout: 10000 });
    await page.waitForTimeout(400);
    // Every element of a cart line must stay inside the line (regression: amount overflowed at 360px).
    const overflow = await page.evaluate(() => Math.max(0, ...[...document.querySelectorAll('.card .list-item')]
      .flatMap(li => [...li.querySelectorAll('*')].map(e => e.getBoundingClientRect().right - li.getBoundingClientRect().right))));
    if (overflow > 1) throw new Error(`cart line overflows by ${overflow}px`);
    await shot('06-pos-cart');

    await page.click('.sticky-actions button');
    await settle(page);
    // No stock was received, so the API answers 409 and the POS asks to sell anyway.
    const dialog = page.locator('.modal');
    if (await dialog.count() === 0) throw new Error('out-of-stock confirmation dialog not shown');
    const text = (await dialog.innerText()).replace(/\s+/g, ' ');
    if ((text.match(/Недостаточно на складе/g) || []).length !== 1) throw new Error('confirmation text duplicated: ' + text);
    await shot('07-pos-confirm');
    await dialog.locator('button.btn.primary').click();
    await settle(page);
    await shot('08-after-sale');

    await page.goto(BASE + '/sales');
    await settle(page);
    // The list loads asynchronously after navigation: wait for it instead of checking once.
    await page.waitForFunction(() => /12[,.]50/.test(document.body.innerText), null, { timeout: 10000 })
      .catch(() => { throw new Error('sale 12,50 not in sales list'); });
    await shot('09-sales');
  });

  await step('dashboard', async () => {
    await page.goto(BASE + '/');
    await settle(page);
    await shot('10-dashboard');
  });

  await step('help-search', async () => {
    await page.goto(BASE + '/help');
    await settle(page);
    await page.fill('input[type=search]', 'штрихкод');
    const articles = page.locator('details.help-article');
    if (await articles.count() !== 1) throw new Error('help search expected 1 article, got ' + await articles.count());
    if (!/Продажи и смены/.test(await articles.first().innerText())) throw new Error('wrong help article');
    await shot('11-help');
  });

  await step('support-ticket', async () => {
    await page.goto(BASE + '/support');
    await settle(page);
    await page.fill('form input.input', 'Принтер чеков');
    await page.fill('form textarea', 'Чек печатается пустым');
    await page.click('form button[type=submit]');
    await settle(page);
    const ticket = page.locator('.ticket').filter({ hasText: 'Принтер чеков' });
    await ticket.waitFor({ timeout: 10000 });
    if (!/Открыто/.test(await ticket.innerText())) throw new Error('new ticket is not Open');
    await shot('12-support');
  });

  await step('partner-api-key', async () => {
    await page.goto(BASE + '/partner-api');
    await settle(page);
    await page.fill('form input.input', 'Бухгалтерия');
    await page.click('form button[type=submit]');
    const secretInput = page.locator('.secret-card input');
    await secretInput.waitFor({ timeout: 10000 });
    const secret = await secretInput.inputValue();
    if (!/^hn_[0-9a-f]{64}$/.test(secret)) throw new Error('unexpected secret format');
    // The key reads this shop's catalog (the product created earlier in the flow).
    const res = await page.request.get(BASE + '/api/partner/v1/products', { headers: { 'X-Api-Key': secret } });
    if (res.status() !== 200) throw new Error('partner API status ' + res.status());
    const body = await res.json();
    if (body.total < 1) throw new Error('partner API returned no products');
    const card = page.locator('.api-key').filter({ hasText: 'Бухгалтерия' });
    await card.waitFor({ timeout: 10000 });
    if (!/Активен/.test(await card.innerText())) throw new Error('new key is not Active');
    await shot('13-partner-api');
  });
}, { expectedHttp: [/^http 409 POST \/api\/v1\/sales$/] });
