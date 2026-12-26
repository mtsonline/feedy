# Feedy für Windows

Feedy läuft im Infobereich neben der Uhr, holt Feeds im Hintergrund und speichert Artikel in Redis.
Version 12 ersetzt das PowerShell-Skript `feedy11.ps1` durch ein eigenständiges Programm.

## Einrichten

1. Diesen Ordner (`windows`) auf den Rechner kopieren. Wer bisher das PowerShell-Skript genutzt hat,
   legt die bisherige `config_ps.json` dazu.
2. `build.cmd` ausführen. Es entsteht `Feedy.exe`. Es muss nichts installiert werden;
   der Compiler ist Teil von Windows (.NET Framework 4.8).
3. Das alte Skript beenden, dann `Feedy.exe` starten.

Beim ersten Start wird `config_ps.json` gelesen und als `config.json` gespeichert.
Feeds, Tastenkürzel, Redis-Zugang und gemerkte Listenpositionen werden übernommen.
Die alte Datei bleibt unverändert liegen. Die Artikel in Redis bleiben, wie sie sind.

Autostart: Verknüpfung zu `Feedy.exe` in den Ordner legen, der sich mit
Windows+R und `shell:startup` öffnet.

## Zwei Betriebsarten

**Direkt mit Redis** (Standard, wie bisher): Feedy holt die Feeds selbst und spricht direkt mit Redis.
Dafür muss der Redis-Port vom Rechner aus erreichbar sein.

**Über den Feedy-Server** (`"Mode": "api"`): Feedy spricht nur per HTTPS (Port 443) mit dem
[Feedy-Server](../README.md#server-mit-web-app). Der Server holt die Feeds, lädt die Volltexte und spricht
mit Redis. Das hilft überall dort, wo nur Port 443 offen ist. In `config.json`:

```json
"Mode": "api",
"Api_Url": "https://feedy.example.com",
"Api_Key": "fdy_…"
```

Den Schlüssel legst du in der Web-App unter Einstellungen > API-Schlüssel an, oder am Server mit
`docker compose exec app /feedy key "Windows-PC"`. Er liegt wie das Redis-Passwort im Klartext in
`config.json`; das Redis-Passwort selbst braucht dieser Rechner dann nicht mehr.

Im API-Betrieb liegt die Feed-Liste auf dem Server. Hinzufügen, Bearbeiten und Löschen von Feeds
wirken dort und gelten damit auch für die Web-App. Die Bedienung ist in beiden Betriebsarten gleich.
Gelesen wird wie immer aus dem Zwischenspeicher im Arbeitsspeicher. Änderungen (gelesen, Archiv,
Leseliste, Löschen, Rückgängig) sind sofort in der Liste sichtbar und gehen im Hintergrund der Reihe
nach an den Server; auch bei langsamer Verbindung wartet die Bedienung nicht. 

Ist der Server nicht erreichbar, sagt Feedy das einmal an und nennt, was noch nicht ausgeführt ist.
Die Änderungen bleiben in der Liste sichtbar, warten in einer Warteschlange und werden von selbst
nachgeholt, sobald der Server wieder antwortet; auch das wird angesagt. Die Warteschlange übersteht
ein Beenden und einen Neustart (Datei `feedy_ausstehend.json`, enthält nur Artikel-IDs). Lehnt der
Server eine Änderung ab, nennt Feedy sie als „nicht ausgeführt“ und zeigt wieder den Stand des Servers.

Eine unverschlüsselte Adresse (`http://`) nimmt Feedy nur für den eigenen Rechner an, sonst nur mit
`"Api_AllowHttp": true`.

## Konfiguration übertragen

Im Menü (Pfeil links in der Feed-Liste):

- **Konfiguration exportieren** schreibt Feeds und Einstellungen in eine Datei, ohne Redis-Passwort und
  ohne API-Schlüssel. Diese Datei versteht auch die Web-App (Einstellungen > Daten übertragen).
- **Konfiguration importieren** übernimmt die Feeds aus einer `config.json`, einer alten `config_ps.json`
  oder dem Export der Web-App. Vorhandene Feeds bleiben unberührt, Zugangsdaten aus der Datei werden
  nicht übernommen. Die Feeds behalten ihre IDs, deshalb bleiben die Artikel dieselben.

Umstieg auf den Server in drei Schritten: Konfiguration exportieren, in der Web-App importieren,
dann `Mode`, `Api_Url` und `Api_Key` in `config.json` eintragen und Feedy neu starten.

## Tasten

Globales Kürzel (wie bisher, Standard Strg+Windows+R): Fenster öffnen bzw. wieder schließen.

**Feed-Liste**

| Taste | Wirkung |
|---|---|
| Eingabe, Pfeil rechts | Feed öffnen |
| Pfeil links | Menü öffnen |
| F2 | Filter wechseln: alle, nur ungelesene, nur gelesene |
| F5 | Feeds jetzt aktualisieren |
| Einfg | Feed hinzufügen |
| F4 | Feed bearbeiten |
| Entf | Feed löschen (mit Rückfrage) |
| Escape | Fenster schließen, Feedy läuft weiter |
| F1 | Tastenhilfe |

**Artikelliste**

| Taste | Wirkung |
|---|---|
| Eingabe | Artikel öffnen, wird dabei als gelesen markiert |
| Entf | löschen (auch mehrere mit Umschalt+Pfeil) |
| Strg+Z | letztes Löschen rückgängig |
| Pfeil rechts | ins Archiv bzw. zurück |
| Pfeil links | auf die Leseliste bzw. herunter |
| Strg+U | gelesen/ungelesen umschalten |
| Strg+Umschalt+U | alle angezeigten als gelesen markieren |
| F2 | Filter wechseln |
| Strg+F, F3, Alt+S | Suche in Titel und Beschreibung |
| F5 | aktualisieren |
| Escape | Suche leeren bzw. zurück zur Feed-Liste |

**Artikelansicht**

| Taste | Wirkung |
|---|---|
| Escape | zurück zur Liste |
| Entf | Artikel löschen und zurück |
| Strg+Bild ab | nächster (älterer) Artikel, ohne Umweg über die Liste |
| Strg+Bild auf | voriger (neuerer) Artikel |

Bild auf und Bild ab ohne Strg blättern wie gewohnt im Text. Die Belegung lässt sich in `config.json` ändern.

## Screenreader

- Alle Listen und Felder haben Namen; der Listenname nennt Feed, Anzahl und aktiven Filter.
- Bei der Rückkehr aus der Artikelansicht wird der Listenname nicht wiederholt, damit gleich der
  Artikeltitel kommt. Feed und Anzahl stehen im Fenstertitel (NVDA+T).
- Gelesene Artikel beginnen in der Ansicht „alle“ mit dem Wort „gelesen“. Ungelesene haben keinen Vorsatz.
- Jede Rückmeldung steht in der Statusleiste (NVDA: NVDA+Ende) und wird zusätzlich angesagt.
- Für die Ansage versucht Feedy drei Wege: NVDA direkt, JAWS direkt, UI Automation.
  Der direkte NVDA-Weg braucht die Datei `nvdaControllerClient64.dll` (aus dem
  NVDA-Controller-Client von NV Access) im Feedy-Ordner. Ohne die Datei wird UI Automation benutzt.
- Automatische Aktualisierungen alle 10 Minuten bleiben still und bauen die Liste nicht um.
  F5 holt neue Artikel in die Liste und sagt das Ergebnis an.
- Ansagen abschalten: `"Announce": false` in `config.json`.

## Einstellungen in config.json

| Schlüssel | Standard | Bedeutung |
|---|---|---|
| `Redis_Host`, `Redis_Port`, `Redis_Password` | wie bisher | Zugang zu Redis, Passwort im Klartext |
| `Mode` | redis | `redis` (direkt) oder `api` (über den Feedy-Server) |
| `Api_Url`, `Api_Key` | leer | Adresse und API-Schlüssel des Feedy-Servers |
| `Hotkey_Modifier`, `Hotkey_Key` | 10, 82 | globales Kürzel (2 Strg, 1 Alt, 4 Umschalt, 8 Windows) |
| `SyncMinutes` | 10 | Abstand der automatischen Aktualisierung |
| `ReadFilter` | all | `all`, `unread` oder `read`; F2 ändert den Wert |
| `Prefetch` | true | Volltext des ausgewählten Artikels vorab laden, damit er sofort aufgeht |
| `Key_NextArticle` | Ctrl+PageDown | Taste(n) für den nächsten Artikel in der Artikelansicht, mehrere mit Komma |
| `Key_PrevArticle` | Ctrl+PageUp | Taste(n) für den vorigen Artikel |
| `Images` | false | Bilder in Artikeln laden; aus = es erscheint der Alternativtext |
| `Announce` | true | Rückmeldungen ansagen |
| `Debug` | false | ausführliches Protokoll `feedy_debug.txt` |

Tastenangaben: ein Tastenname, davor optional `Ctrl+` (oder `Strg+`), `Alt+`, `Shift+` (oder `Umschalt+`).
Namen sind zum Beispiel `PageDown`, `PageUp`, `F7`, `N`, `Right`, `Space`. Escape, Entf, F1 und F5 sind fest belegt.
Eine unbekannte Angabe meldet Feedy beim Start; dann gilt die Standardtaste.

Fehler stehen immer in `feedy_fehler.log` im Programmordner. Passwörter werden nie protokolliert.

## Was sich gegenüber feedy11 geändert hat

**Sicherheit**
- Artikel-HTML wird nach Allowlist bereinigt: keine Skripte, keine Ereignis-Attribute,
  keine eingebetteten Objekte, keine `javascript:`-, `data:`- oder `file:`-Adressen.
- Titel und Link werden in der Anzeige maskiert.
- Links öffnen nur bei `http`/`https` den Standardbrowser. Lokale Dateien und
  Protokoll-Handler werden nie gestartet oder gelesen.
- XML (Feeds, OPML) ohne DTD und ohne externe Zugriffe; Antworten sind auf 10 MB begrenzt.

**Behobene Fehler**
- Chunk-Namen können nicht mehr kollidieren; vorhandene doppelte Einträge werden bereinigt.
- Ein unlesbares Datum bricht den Feed nicht mehr ab.
- Der Heise-Rückfall und die Extraktion über mehrere Zeilen funktionieren.
- Kein gleichzeitiger zweiter Sync mehr; Redis-Fehler werden gemeldet statt verschluckt.
- Eine defekte Konfiguration wird gesichert statt überschrieben.

**Geschwindigkeit**
- Alle Artikel liegen im Arbeitsspeicher. Listen, Zähler, Filter und Suche brauchen keinen Redis-Zugriff.
- Änderungen gehen in einem einzigen Rundlauf nach Redis (Pipeline).
- Feeds werden gleichzeitig geladen; unveränderte Feeds werden übersprungen (ETag, Prüfsumme).
- Volltexte werden im Hintergrund geladen und gemerkt; die Oberfläche friert nicht mehr ein.

**Neu**
- Gelesen/Ungelesen mit Filter, Zähler je Feed, Suche, Löschen rückgängig,
  Feed bearbeiten, OPML-Import und -Export, Statusleiste, Tastenhilfe.

## Hinweise

- Das Feld `read` ist neu im Artikel-JSON. Das alte Skript ignoriert es, entfernt es aber,
  wenn es denselben Artikel ändert. Beide Programme sollten nicht parallel laufen.
- Ändert ein anderes Gerät Daten in Redis, bemerkt Feedy das beim Öffnen des Fensters
  und bei jeder Aktualisierung. F5 lädt immer den vollständigen Stand.

## Tests

`tests/Tests.cs` enthält 79 Tests (der API-Betrieb wird gegen den echten Feedy-Server geprüft). Sie laufen unter Linux mit Mono gegen ein echtes Redis
und einen lokalen Webserver: `./run-tests.sh --bench`. Die CI des Repositorys führt sie bei jeder
Änderung aus und baut zusätzlich mit dem echten Windows-Compiler.
