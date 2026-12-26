# Feedy – Hinweise für Claude

Barrierefreier RSS-Reader. Zwei Programme teilen sich ein Redis: die Windows-Version (`windows/`, C#,
Windows Forms) und der Server mit Web-App (Go, `cmd/`, `internal/`, `web/public`). Details: `README.md`.
Der Projektinhaber arbeitet mit Screenreader (NVDA) und Tastatur. Antworten auf Deutsch.

## Grundsätze
- Sicherheit zuerst, keine Lücken; nichts darf verloren gehen; alles muss korrekt sein.
- Barrierefreiheit: WCAG in der neuesten Version, mindestens AA. Web: jede neue Ansicht bekommt einen
  axe-Check und eine 320-px-Prüfung im Browser-Test. Windows: nur Standard-Controls, jedes mit
  `AccessibleName`, alles per Tastatur, Rückmeldungen über `MainForm.SetStatus(text, true)`.
- Nach einer Aktion steht der Fokus auf einem sinnvollen Element; nach dem Entfernen einer Zeile auf dem
  nächsten älteren Artikel. Nichts unnötig doppelt vorlesen lassen.
- Keine Geheimnisse, Zugangsdaten oder persönlichen Daten im Repository; Beispiele mit `example.com`.
- Immer eigene Verbesserungsvorschläge nennen; Umbauten vor dem Bau mit dem Projektinhaber besprechen.
- Entscheidungen und Stand stehen in `claude/`; vor der Arbeit lesen, danach nachführen.

## Daten (nie brechen)
- Redis-Format siehe `docs/daten-in-redis.md`: Chunks, Artikel-ID = Feed-Basis + ":" + MD5 des Links,
  Status als Text "true"/"false", unbekannte Felder bleiben erhalten.
- Die Link-Ermittlung in beiden Feed-Parsern nie ändern, sonst kommen alte Artikel doppelt zurück.
- `config.json` der Windows-Version bleibt lesbar (auch die alte `config_ps.json`).
- Die API `/api/v1` bleibt abwärtskompatibel; Neues nur ergänzen, in `docs/api.md` beschreiben.

## Windows-Version
- C#-5-kompatibel bleiben (gebaut wird mit dem in Windows enthaltenen `csc.exe`): keine
  String-Interpolation, kein `?.`, kein `nameof`, kein `out var`, kein `await` in catch/finally.
- Quelldateien als UTF-8 mit BOM, `build.cmd` reines ASCII mit CRLF.

## Server und Web-App
- Go ohne fremde Abhängigkeiten (nur Standardbibliothek). Oberfläche ohne Framework, DOM nur über `h()`;
  HTML gelangt allein über die Trusted-Types-Policy `feedy-article` in die Seite.
- Texte in `web/public/i18n/de.json` und `en.json`, gleiche Schlüssel, alphabetisch sortiert.
- Nach Änderungen an der Oberfläche die Version in `web/public/sw.js` und `index.html` erhöhen.

## Prüfen
- `scripts/precheck.sh` (gofmt, vet, Go-Tests mit echtem Redis über `FEEDY_TEST_REDIS`, Browser-Tests).
- `windows/run-tests.sh --bench` (Mono, echtes Redis, Oberfläche unter Xvfb).
- Für jeden behobenen Fehler ein Regressionstest. Offen sagen, was nur unter Windows mit NVDA prüfbar ist.

## Git
- Ein Branch pro Aufgabe; nie `git commit -a`, nie Force-Push.
