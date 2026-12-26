// UI texts in German and English (i18n/de.json, i18n/en.json).
let dict = {};
export let lang = 'de';

export async function loadLang(l) {
  lang = l === 'en' ? 'en' : 'de';
  const res = await fetch(`i18n/${lang}.json`, { cache: 'no-cache' });
  dict = await res.json();
  document.documentElement.lang = lang;
}

/** t('key', {n: 3}) – unknown keys show the key, so a gap is visible in tests. */
export function t(key, vars = {}) {
  let s = dict[key] ?? key;
  for (const [k, v] of Object.entries(vars)) s = s.replaceAll(`{${k}}`, String(v));
  return s;
}

/** "1 Artikel" / "3 Artikel": key.one and key.other. */
export const tn = (key, n) => t(n === 1 ? key + '.one' : key + '.other', { n });

export const fmtDate = (unix) => new Date(unix * 1000).toLocaleString(lang === 'en' ? 'en-GB' : 'de-AT', { dateStyle: 'medium', timeStyle: 'short' });
export const isoDate = (unix) => new Date(unix * 1000).toISOString();
