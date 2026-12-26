// Prüft die Textdateien: gleiche Schlüssel in de.json und en.json, alphabetisch sortiert, keine leeren Texte.
import { readFileSync } from 'node:fs';

const load = (l) => JSON.parse(readFileSync(new URL(`../web/public/i18n/${l}.json`, import.meta.url), 'utf8'));
const de = load('de'), en = load('en');
const errors = [];
for (const [name, d] of [['de', de], ['en', en]]) {
  const keys = Object.keys(d);
  if (keys.join() !== [...keys].sort().join()) errors.push(`${name}.json ist nicht alphabetisch sortiert`);
  for (const k of keys) if (typeof d[k] !== 'string' || !d[k].trim()) errors.push(`${name}.json: ${k} ist leer`);
}
for (const k of Object.keys(de)) if (!(k in en)) errors.push(`en.json fehlt ${k}`);
for (const k of Object.keys(en)) if (!(k in de)) errors.push(`de.json fehlt ${k}`);
if (errors.length) { console.error(errors.join('\n')); process.exit(1); }
console.log(`i18n: ${Object.keys(de).length} Texte in beiden Sprachen`);
