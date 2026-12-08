#!/usr/bin/env node
// Headless check of the running portal, in a real browser:
//   1. open the portal and sign in through the platform's picker as AIP_DEMO_USER;
//   2. the project `home` is listed with the apps `home` and `codex` and the role `chat`;
//   3. start the project PROJECT2_NAME from the portal and wait for its grant to be active;
//   4. print one JSON line: {"ok":true,"project2":"<id>"}.
// Exit 0 ok, 1 failed, 3 Playwright (or its browser) is not available here.
//
//   PORTAL_URL=http://localhost:7373 AIP_DEMO_USER=mikkel.lund@tangkraft.test PROJECT2_NAME=Kundeservice \
//     node scripts/portal-check.mjs
import { createRequire } from 'node:module';
import { join } from 'node:path';

const portal = (process.env.PORTAL_URL || 'http://localhost:7373').replace(/\/+$/, '');
const user = process.env.AIP_DEMO_USER || 'mikkel.lund@tangkraft.test';
const project2 = process.env.PROJECT2_NAME || 'Kundeservice';
const headed = process.env.HEADED === '1';
const timeout = 30000;

const require = createRequire(join(process.cwd(), 'package.json'));
let chromium;
for (const name of ['playwright', 'playwright-core']) {
  try {
    ({ chromium } = require(name));
    break;
  } catch {
    /* try the next one */
  }
}
if (!chromium) {
  console.error('portal-check: Playwright is not installed here (npm i --no-save playwright).');
  process.exit(3);
}

let browser;
try {
  browser = await chromium.launch({ headless: !headed });
} catch (error) {
  console.error(`portal-check: Playwright could not start Chromium: ${error.message.split('\n')[0]}`);
  process.exit(3);
}

const step = (s) => console.error(`portal-check: ${s}`);
const css = (s) => s.replace(/["\\]/g, '\\$&');

try {
  const page = await browser.newPage();
  page.setDefaultTimeout(timeout);

  step(`open ${portal}`);
  await page.goto(`${portal}/#/projects`);
  await page.locator('body[data-aip-portal="1"]').waitFor({ state: 'attached' });
  await page.locator('[data-action="sign-in"]').click();

  await page.waitForURL((u) => !u.toString().startsWith(portal));
  step(`pick ${user} on the issuer's sign-in page (${new URL(page.url()).origin})`);
  const pick = page
    .locator(`button[value="${css(user)}"], [data-username="${css(user)}"] button, button:has-text("${css(user)}"), [data-username="${css(user)}"]`)
    .first();
  await pick.click();
  // A picker that selects first and confirms second: press its submit button if we are still there.
  try {
    await page.waitForURL((u) => u.toString().startsWith(portal), { timeout: 4000 });
  } catch {
    const submit = page.locator('button[type="submit"], input[type="submit"]').first();
    if (await submit.count()) await submit.click();
    await page.waitForURL((u) => u.toString().startsWith(portal));
  }
  await page.locator(`.user[data-username="${css(user)}"]`).waitFor();

  step('find project home with apps home and codex, role chat');
  if (!page.url().includes('#/projects')) await page.goto(`${portal}/#/projects`);
  const home = page.locator('.card[data-project-id="home"]');
  await home.locator('[data-app-id="home"]').waitFor();
  await home.locator('[data-app-id="codex"]').waitFor();
  await home.locator('[data-app-id="home"] [data-role="chat"]').waitFor();

  step(`start the project "${project2}"`);
  await page.goto(`${portal}/#/projects/new`);
  await page.locator('input[name="displayName"]').fill(project2);
  await page.locator('[data-action="create-project"]').click();
  const grant = page.locator('[data-grant-project]');
  await grant.waitFor();
  await grant.locator('[data-grant-status="active"]').waitFor();
  const id = await grant.getAttribute('data-grant-project');

  step(`project ${id} has an active grant`);
  console.log(JSON.stringify({ ok: true, project2: id }));
  await browser.close();
  process.exit(0);
} catch (error) {
  console.error(`portal-check: FAILED: ${error.message.split('\n')[0]}`);
  await browser.close();
  process.exit(1);
}
