// The whole way through the web app in one browser, with an axe check (WCAG 2.2 AA) on every view.
import { test, expect } from '@playwright/test';
import AxeBuilder from '@axe-core/playwright';

const SITE = 'http://127.0.0.1:8094';

async function axe(page, name) {
  const r = await new AxeBuilder({ page }).withTags(['wcag2a', 'wcag2aa', 'wcag21a', 'wcag21aa', 'wcag22aa']).analyze();
  expect(r.violations.map(v => `${name}: ${v.id} (${v.nodes.length}) ${v.nodes[0].html}`)).toEqual([]);
}

/** No horizontal scrolling at 320 px width (WCAG 1.4.10 Reflow). */
async function reflow(page, name) {
  const size = page.viewportSize();
  await page.setViewportSize({ width: 320, height: 640 });
  const wide = await page.evaluate(() => document.documentElement.scrollWidth - document.documentElement.clientWidth);
  expect(wide, `${name}: horizontal scrolling at 320 px`).toBeLessThanOrEqual(0);
  await page.setViewportSize(size);
}

/** Collects script errors; answers like 400 for a wrong input are expected and not errors of the app. */
function watch(page, errors) {
  page.on('pageerror', e => errors.push(e.message));
  page.on('console', m => { if (m.type() === 'error' && !m.text().startsWith('Failed to load resource')) errors.push(m.text()); });
}

const status = (page) => page.locator('#status');
const rows = (page) => page.locator('ul.articles > li');

test.describe.configure({ mode: 'serial' });

test('Einrichten, Anmelden, Redis verbinden', async ({ page, context }) => {
  const errors = [];
  watch(page, errors);
  await page.goto('/');
  await expect(page.getByRole('heading', { level: 1, name: 'Feedy einrichten' })).toBeFocused();
  await axe(page, 'setup');
  await reflow(page, 'setup');
  await page.getByLabel('Einrichtungscode').fill('falsch');
  await page.getByLabel('Neues Passwort').fill('ein-langes-passwort');
  await page.getByLabel('Passwort wiederholen').fill('ein-langes-passwort');
  await page.getByRole('button', { name: 'Passwort festlegen' }).click();
  const code = page.getByLabel('Einrichtungscode');
  await expect(code).toHaveAttribute('aria-invalid', 'true');
  await expect(code).toBeFocused();
  await expect(page.getByText('Der Einrichtungscode stimmt nicht.')).toBeVisible();
  await code.fill('e2e-code');
  await page.getByRole('button', { name: 'Passwort festlegen' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Feeds' })).toBeFocused();
  await expect(page.getByText('Redis ist noch nicht eingerichtet.')).toBeVisible();
  await axe(page, 'feeds without redis');

  // the session cookie is not readable by scripts and only sent to this site
  const cookie = (await context.cookies()).find(c => c.name === 'feedy_session');
  expect(cookie.httpOnly).toBe(true);
  expect(cookie.sameSite).toBe('Strict');

  await page.getByRole('link', { name: 'Zu den Einstellungen' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Einstellungen' })).toBeFocused();
  const [host, port] = (process.env.FEEDY_TEST_REDIS || '127.0.0.1:16399').split(':');
  await page.getByLabel('Host').fill(host);
  await page.getByLabel('Port').fill(port);
  await page.getByRole('button', { name: 'Speichern und verbinden' }).click();
  await expect(status(page)).toHaveText('Redis ist verbunden.');
  await axe(page, 'settings');
  await reflow(page, 'settings');

  // log out and in again
  await page.getByRole('button', { name: 'Abmelden' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Anmelden' })).toBeFocused();
  await axe(page, 'login');
  await page.getByLabel('Passwort').fill('falsch');
  await page.getByRole('button', { name: 'Anmelden' }).click();
  await expect(page.getByText('Das Passwort stimmt nicht.')).toBeVisible();
  await page.getByLabel('Passwort').fill('ein-langes-passwort');
  await page.getByRole('button', { name: 'Anmelden' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Einstellungen' })).toBeFocused();
  expect(errors).toEqual([]);
});

test('Feeds anlegen, Artikel lesen, verwalten', async ({ page }) => {
  const errors = [];
  watch(page, errors);
  await page.goto('/');
  await page.getByLabel('Passwort').fill('ein-langes-passwort');
  await page.getByRole('button', { name: 'Anmelden' }).click();
  await expect(page.getByText('Noch keine Feeds.')).toBeVisible();

  // add two feeds
  await page.getByRole('button', { name: 'Feed hinzufügen' }).click();
  const dlg = page.getByRole('dialog');
  await expect(dlg.getByLabel('Name')).toBeFocused();
  await axe(page, 'feed dialog');
  await dlg.getByLabel('Name').fill('heise online');
  await dlg.getByLabel('Adresse des Feeds').fill('file:///etc/passwd');
  await dlg.getByRole('button', { name: 'Speichern' }).click();
  await expect(dlg.getByLabel('Adresse des Feeds')).toHaveAttribute('aria-invalid', 'true');
  await dlg.getByLabel('Adresse des Feeds').fill(SITE + '/heise.xml');
  await dlg.getByLabel('ID').fill('heise');
  await dlg.getByLabel('Mitteilung bei neuen Artikeln').check();
  await dlg.getByRole('button', { name: 'Speichern' }).click();
  await expect(status(page)).toContainText('Feed hinzugefügt');
  await page.getByRole('button', { name: 'Feed hinzufügen' }).click();
  await dlg.getByLabel('Name').fill('ORF');
  await dlg.getByLabel('Adresse des Feeds').fill(SITE + '/orf.xml');
  await dlg.getByRole('button', { name: 'Speichern' }).click();
  await expect(page.getByRole('link', { name: /ORF/ })).toBeVisible();
  await page.getByRole('button', { name: 'Aktualisieren' }).click();
  await expect(page.getByRole('link', { name: 'Alle Einträge 5 ungelesen, 5 gesamt' })).toBeVisible();
  await expect(page.getByRole('link', { name: 'heise online 4 ungelesen, 4 gesamt · Mitteilungen an' })).toBeVisible();
  await axe(page, 'feeds');
  await reflow(page, 'feeds');

  // article list: newest first, title of the feed as heading
  await page.getByRole('link', { name: /heise online/ }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'heise online' })).toBeFocused();
  await expect(rows(page)).toHaveCount(4);
  await expect(rows(page).first().getByRole('link')).toContainText('Heise Eins');
  await expect(rows(page).nth(1).getByRole('link')).toContainText('Heise Zwei <b>fett</b>'); // markup in a title is text
  await expect(page.locator('#list-count')).toHaveText('4 Artikel');
  await axe(page, 'article list');
  await reflow(page, 'article list');

  // open an article: cleaned full text, focus on the heading, marked as read
  await rows(page).first().getByRole('link').click();
  await expect(page.getByRole('heading', { level: 1, name: 'Heise Eins' })).toBeFocused();
  const body = page.locator('.article-body');
  await expect(body).toContainText('Volltext von /h1.html.');
  await expect(body.getByRole('heading', { level: 2, name: 'Überschrift im Artikel' })).toBeVisible();
  await expect(body).toContainText('[Bild: Ein Bild]');
  await expect(body).not.toContainText('Navigation der Seite');
  expect(await body.locator('script, img, [onerror], a[href^="javascript"]').count()).toBe(0);
  await expect(body.getByRole('link', { name: 'guter Link' })).toHaveAttribute('href', SITE + '/weiter.html');
  await expect(body.getByRole('link', { name: 'guter Link' })).toHaveAttribute('rel', 'noopener noreferrer');
  expect(await page.title()).toBe('Heise Eins – Feedy'); // no script of the page ran
  await expect(page.getByText('Artikel 1 von 4')).toBeVisible();
  await axe(page, 'article');
  await reflow(page, 'article');

  // next / previous without the list
  await page.getByRole('link', { name: 'Nächster Artikel' }).first().click();
  await expect(page.getByRole('heading', { level: 1, name: 'Heise Zwei <b>fett</b>' })).toBeFocused();
  await page.getByRole('link', { name: 'Voriger Artikel' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Heise Eins' })).toBeFocused();
  await page.getByRole('link', { name: 'Nächster Artikel' }).first().click();
  await expect(page.getByRole('heading', { level: 1, name: 'Heise Zwei <b>fett</b>' })).toBeFocused();

  // Escape goes back; the focus is on the article that was read last, now marked "gelesen:"
  await page.keyboard.press('Escape');
  await expect(rows(page).nth(1).getByRole('link')).toBeFocused();
  await expect(rows(page).nth(1).getByRole('link')).toContainText('gelesen: Heise Zwei');
  await expect(rows(page).first().getByRole('link')).toContainText('gelesen: Heise Eins');
  await expect(rows(page).nth(2).getByRole('link')).not.toContainText('gelesen:');

  // an article whose page is missing shows the feed content with a note
  await rows(page).nth(3).getByRole('link').click();
  await expect(page.getByText('Der Volltext konnte nicht geladen werden.')).toBeVisible();
  await expect(page.locator('.article-body')).toContainText('Kurz zu Suchwort Vier');
  await page.getByRole('button', { name: 'Zurück zur Liste' }).first().click();
  await expect(rows(page).nth(3).getByRole('link')).toBeFocused();

  // filter and search
  await page.getByLabel('Anzeigen').selectOption('unread');
  await expect(rows(page)).toHaveCount(1);
  await expect(status(page)).toHaveText('1 Artikel, nur ungelesene');
  await expect(rows(page).first().getByRole('link')).not.toContainText('gelesen:');
  await page.getByLabel('Anzeigen').selectOption('read');
  await expect(rows(page)).toHaveCount(3);
  await page.getByLabel('Anzeigen').selectOption('all');
  await page.getByLabel('Suche in Titel und Beschreibung').fill('suchwort');
  await expect(rows(page)).toHaveCount(1);
  await page.getByLabel('Suche in Titel und Beschreibung').fill('');
  await expect(rows(page)).toHaveCount(4);

  // actions dialog: archive -> the row leaves, the focus moves to the next (older) article
  await rows(page).nth(1).getByRole('button', { name: /Aktionen für: Heise Zwei/ }).click();
  await axe(page, 'actions dialog');
  await page.getByRole('dialog').getByRole('button', { name: 'Ins Archiv' }).click();
  await expect(rows(page)).toHaveCount(3);
  await expect(status(page)).toHaveText('Ins Archiv verschoben.');
  await expect(rows(page).nth(1).getByRole('link')).toBeFocused();
  await expect(rows(page).nth(1).getByRole('link')).toContainText('Heise Drei');

  // Delete key on a row, then undo
  await page.keyboard.press('Delete');
  await expect(rows(page)).toHaveCount(2);
  await expect(rows(page).nth(1).getByRole('link')).toBeFocused();
  await expect(rows(page).nth(1).getByRole('link')).toContainText('Suchwort Vier');
  await page.getByRole('button', { name: 'Löschen rückgängig' }).click();
  await expect(status(page)).toHaveText('1 Artikel wiederhergestellt.');
  await expect(rows(page)).toHaveCount(3);

  // reading list via the article view
  await rows(page).nth(1).getByRole('link').click();
  await page.getByRole('button', { name: 'Auf die Leseliste' }).click();
  await expect(status(page)).toHaveText('Auf die Leseliste gesetzt.');
  await expect(page.getByRole('button', { name: 'Von der Leseliste nehmen' })).toBeVisible();

  // tabs: reading list and archive
  await page.getByRole('navigation', { name: 'Bereiche' }).getByRole('link', { name: 'Leseliste' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Leseliste' })).toBeFocused();
  await expect(rows(page)).toHaveCount(1);
  await expect(page.getByRole('navigation', { name: 'Bereiche' }).getByRole('link', { name: 'Leseliste' })).toHaveAttribute('aria-current', 'page');
  await axe(page, 'reading list');
  await page.getByRole('navigation', { name: 'Bereiche' }).getByRole('link', { name: 'Archiv' }).click();
  await expect(rows(page)).toHaveCount(1);
  await expect(rows(page).first().getByRole('link')).toContainText('Heise Zwei');

  // a new article arrives with the next update
  await page.request.get(SITE + '/more');
  await page.getByRole('navigation', { name: 'Bereiche' }).getByRole('link', { name: 'Feeds' }).click();
  await page.getByRole('button', { name: 'Aktualisieren' }).click();
  await expect(status(page)).toHaveText('1 neuer Artikel.');
  expect(errors).toEqual([]);
});

test('Einstellungen: Schlüssel, Export und Import, Mitteilungen je Feed', async ({ page }) => {
  await page.goto('/#/settings');
  await page.getByLabel('Passwort').fill('ein-langes-passwort');
  await page.getByRole('button', { name: 'Anmelden' }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Einstellungen' })).toBeFocused();

  // notifications per feed
  const orf = page.getByRole('group', { name: 'Mitteilungen für diese Feeds' }).getByLabel('ORF');
  await expect(page.getByRole('group', { name: 'Mitteilungen für diese Feeds' }).getByLabel('heise online')).toBeChecked();
  await expect(orf).not.toBeChecked();
  await orf.check();
  await expect(status(page)).toHaveText('Mitteilungen für ORF eingeschaltet.');

  // an API key is shown once and opens the web app as well
  await page.getByLabel('Name des Schlüssels').fill('Windows-PC');
  await page.getByRole('button', { name: 'Schlüssel anlegen' }).click();
  const key = await page.getByRole('dialog').getByLabel('API-Schlüssel').inputValue();
  expect(key).toMatch(/^fdy_[\w-]{40,}$/);
  await axe(page, 'key dialog');
  await page.getByRole('dialog').getByRole('button', { name: 'Schließen' }).click();
  await expect(page.getByText('Windows-PC', { exact: true })).toBeVisible();
  const withKey = await page.request.get('/api/v1/feeds', { headers: { Authorization: 'Bearer ' + key, Cookie: '' } });
  expect(withKey.status()).toBe(200);

  // opened with the key, the web app works, but keys, Redis and password are reserved for the password
  const ctx2 = await page.context().browser().newContext({ locale: 'de-AT' });
  const p2 = await ctx2.newPage();
  await p2.goto('http://localhost:8093/#/settings');
  await p2.getByLabel('Passwort').fill(key);
  await p2.getByRole('button', { name: 'Anmelden' }).click();
  await expect(p2.getByRole('heading', { level: 1, name: 'Einstellungen' })).toBeFocused();
  await expect(p2.getByText('Du bist mit einem API-Schlüssel angemeldet.')).toHaveCount(3);
  await expect(p2.getByLabel('Host')).toHaveCount(0);
  await expect(p2.getByRole('button', { name: 'Schlüssel anlegen' })).toHaveCount(0);
  await expect(p2.getByRole('button', { name: 'Passwort ändern' })).toHaveCount(0);
  await expect(p2.getByRole('group', { name: 'Mitteilungen für diese Feeds' })).toBeVisible();
  await axe(p2, 'settings with key login');
  const refused = await p2.request.post('http://localhost:8093/api/v1/keys', { headers: { 'X-Requested-With': 'feedy' }, data: { name: 'noch einer' } });
  expect(refused.status()).toBe(403);
  await ctx2.close();

  // configuration export in the format of the Windows version, without secrets
  const cfg = await (await page.request.get('/api/v1/config')).json();
  expect(cfg.Feeds.heise).toEqual({ name: 'heise online', url: SITE + '/heise.xml', notify: true });
  expect(JSON.stringify(cfg)).not.toContain('assword');

  // import of an old config_ps.json: new feeds come in, the Redis password of the file is ignored
  const old = { Redis_Password: 'GEHEIM', Redis_Host: '127.0.0.1', Redis_Port: 63799, Hotkey_Key: 82,
    Feeds: { heise: { name: 'heise', url: SITE + '/heise.xml' }, 'tages-schau': { name: 'Tagesschau', url: 'https://www.tagesschau.de/index~rss2.xml' }, 'bö se': { name: 'x', url: 'https://example.com/' }, lokal: { name: 'Lokal', url: 'file:///etc/passwd' } } };
  const chooser = page.waitForEvent('filechooser');
  await page.getByRole('button', { name: 'Konfiguration importieren' }).click();
  await (await chooser).setFiles({ name: 'config_ps.json', mimeType: 'application/json', buffer: Buffer.from('\ufeff' + JSON.stringify(old)) });
  await expect(status(page)).toHaveText('1 Feeds hinzugefügt, 1 schon vorhanden, 2 ungültig.');
  const settings = await (await page.request.get('/api/v1/settings')).text();
  expect(settings).not.toContain('GEHEIM');
  await page.getByRole('navigation', { name: 'Bereiche' }).getByRole('link', { name: 'Feeds' }).click();
  await expect(page.getByRole('link', { name: /Tagesschau/ })).toBeVisible();

  // delete a feed with its articles
  await page.getByRole('button', { name: 'ORF bearbeiten' }).click();
  await page.getByRole('dialog').getByRole('button', { name: 'Feed löschen' }).click();
  const confirm = page.getByRole('dialog', { name: '„ORF“ löschen?' });
  await confirm.getByLabel('Auch die gespeicherten Artikel dieses Feeds löschen').check();
  await confirm.getByRole('button', { name: 'Feed löschen' }).click();
  await expect(status(page)).toHaveText('Feed gelöscht.');
  await expect(page.getByRole('link', { name: /^ORF/ })).toHaveCount(0);

  // English
  await page.getByRole('navigation', { name: 'Bereiche' }).getByRole('link', { name: 'Einstellungen' }).click();
  await page.getByLabel('Sprache').selectOption('en');
  await page.getByRole('button', { name: 'Speichern', exact: true }).click();
  await expect(page.getByRole('heading', { level: 1, name: 'Settings' })).toBeVisible();
  await expect(page.locator('html')).toHaveAttribute('lang', 'en');
  // no text key is shown instead of a text (a missing translation would show its key)
  expect(await page.locator('main').innerText()).not.toMatch(/\b(act|app|article|back|data|err|feeds|filter|keys|list|login|note|push|pw|redis|setup|sync|tab)\.[a-zA-Z]+/);
  await axe(page, 'settings en');
});
