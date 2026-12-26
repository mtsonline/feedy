# API des Feedy-Servers

Basis: `https://dein-server/api/v1`. Alle Antworten sind JSON (UTF-8). Die Web-App nutzt genau diese API.

## Anmelden

**Programme** schicken einen API-Schlüssel mit jedem Aufruf:

```
Authorization: Bearer fdy_…
```

Einen Schlüssel legt man in der Web-App unter Einstellungen > API-Schlüssel an oder am Server mit
`docker compose exec app /feedy key "Name"`. Er wird nur einmal angezeigt und lässt sich einzeln widerrufen.

Ein Schlüssel darf alles, was zum Lesen und Verwalten von Feeds und Artikeln nötig ist. **Nicht** mit
einem Schlüssel gehen: Schlüssel anlegen oder widerrufen, die Redis-Verbindung ändern, das Passwort
ändern. Diese Aufrufe antworten mit `403` und dem Code `password_required`; sie brauchen die Anmeldung
mit dem Passwort. Das gilt auch, wenn man die Web-App mit einem Schlüssel öffnet. So kann ein
entwendeter Schlüssel keine weiteren Schlüssel erzeugen. Wird ein Schlüssel widerrufen, sind auch die
damit geöffneten Browser abgemeldet.

**Browser** melden sich mit `POST /login` an und bekommen ein Sitzungs-Cookie. Schreibende Aufrufe mit
Cookie brauchen zusätzlich den Header `X-Requested-With: feedy`. Mit API-Schlüssel ist er nicht nötig.

## Fehler

```json
{ "error": { "code": "redis_down", "message": "err.redis" } }
```

| Status | `code` | Bedeutung |
|---|---|---|
| 400 | `bad_…` | Eingabe ungültig |
| 401 | `unauthorized`, `bad_password` | nicht angemeldet, Schlüssel ungültig oder widerrufen |
| 403 | `csrf` | Cookie-Aufruf ohne den Header oder von fremder Herkunft |
| 403 | `password_required` | nur nach Anmeldung mit dem Passwort erlaubt, nicht mit API-Schlüssel |
| 404 | `not_found` | Feed oder Artikel gibt es nicht |
| 409 | `redis_missing`, `already_set_up` | Redis noch nicht eingerichtet; Passwort schon gesetzt |
| 429 | `too_many` | zu viele Fehlversuche, 5 Minuten warten |
| 503 | `redis_down` | Redis nicht erreichbar; die Änderung wurde nicht gespeichert |

## Übersicht

| Aufruf | Zweck |
|---|---|
| `GET /state` | Version, ob eingerichtet und angemeldet, `limited` (mit Schlüssel angemeldet), Zustand von Redis (ohne Anmeldung aufrufbar) |
| `POST /setup` `{code, password}` | erstes Passwort setzen (nur mit Einrichtungscode) |
| `POST /login` `{password}` | anmelden; als Passwort gilt auch ein API-Schlüssel |
| `POST /logout`, `POST /password` `{old, new}` | abmelden; Passwort ändern (meldet andere Geräte ab) |
| `GET /settings` | Einstellungen ohne Geheimnisse |
| `PUT /settings/redis` `{host, port, password?}` | Redis-Verbindung; ohne `password` bleibt das gespeicherte |
| `PUT /settings/app` `{images?, syncMinutes?}` | Bilder laden, Abstand der Aktualisierung |
| `POST /keys` `{name}`, `DELETE /keys/{id}` | API-Schlüssel anlegen (Antwort enthält `key` einmalig), widerrufen |
| `GET /feeds?view=` | Feeds mit Zählern |
| `POST /feeds`, `PUT /feeds/{id}`, `DELETE /feeds/{id}?purge=1` | Feed anlegen, ändern, löschen (mit `purge` samt Artikeln) |
| `GET /articles` | Artikelliste, siehe unten |
| `GET /articles/{id}` | ein Artikel mit bereinigtem Inhalt |
| `POST /articles/flag` `{ids, flag, value?}` | `read`, `marked` (Leseliste) oder `archived` setzen; ohne `value` umschalten |
| `POST /articles/delete` `{ids}`, `POST /articles/undo` | löschen; letztes Löschen rückgängig |
| `POST /sync`, `GET /sync` | jetzt aktualisieren (wartet auf das Ergebnis); letztes Ergebnis |
| `GET /config`, `POST /config` | Konfiguration im Format der Windows-Version exportieren, importieren |
| `GET /opml`, `POST /opml` | Feeds als OPML exportieren, importieren |
| `GET /push/key`, `POST /push/subscribe`, `/push/unsubscribe`, `/push/status`, `/push/test` | Mitteilungen (Web Push) für Browser |

`view` ist `default` (weder Leseliste noch Archiv), `marked` oder `archived`.

## Feeds

```bash
curl -H "Authorization: Bearer $KEY" https://feedy.example.com/api/v1/feeds
```

```json
{
  "feeds": [
    { "id": "heise", "name": "heise online", "url": "https://www.heise.de/rss/heise-atom.xml",
      "notify": true, "sub": false, "total": 40, "unread": 12 }
  ],
  "all": { "total": 40, "unread": 12 },
  "version": "3-17-812"
}
```

Anlegen: `POST /feeds` mit `{ "id": "heise", "name": "…", "url": "https://…", "notify": false }`.
`id` darf fehlen (dann `feed01`, `feed02` …). Erlaubt sind Buchstaben, Ziffern, `-`, `_` und ein Punkt:
`heise.security` ist eine zusätzliche Adresse des Feeds `heise` (`"sub": true`).

## Artikel

`GET /articles?feed=heise&view=default&filter=unread&q=suchwort&offset=0&limit=200`

- `feed`: ID eines Feeds oder `ALL` (Standard)
- `filter`: `all`, `unread`, `read`
- `q`: Suche in Titel und Beschreibung, mehrere Wörter müssen alle vorkommen
- `limit`: höchstens 1000

```json
{
  "total": 12, "offset": 0, "version": "3-17-812", "canUndo": false,
  "items": [
    { "id": "heise:cd69b81ea00cc2798797293cbc92d643", "feedId": "heise", "title": "…",
      "date": 1794376800, "read": false, "marked": false, "archived": false }
  ]
}
```

Die Liste ist nach `date` (Unix-Sekunden) absteigend sortiert. `deleted: true` heißt: derselbe Link wurde
in einem anderen Feed gelöscht.

### Alles auf einmal, für Programme mit eigenem Zwischenspeicher

`GET /articles?full=1` liefert alle Artikel aller Ansichten, jeweils mit `link` und einem Textauszug
`description` (höchstens 300 Zeichen, ohne HTML). Die Antwort trägt einen `ETag`. Schickt man ihn als
`If-None-Match` wieder mit, antwortet der Server mit `304`, solange sich nichts geändert hat. So fragt
ein Programm günstig nach Änderungen.

### Inhalt

`GET /articles/{id}` (die ID URL-kodieren):

```json
{
  "article": { "id": "…", "feedId": "heise", "title": "…", "link": "https://…", "date": 1794376800,
               "read": false, "marked": false, "archived": false },
  "body": { "html": "<p>…</p>", "fullText": true, "note": "", "detail": "" }
}
```

`html` ist bereinigt (nur erlaubte Elemente, Überschriften ab `h2`, Links mit `target="_blank"`).
Ist `fullText` falsch, konnte die Seite nicht geladen werden; `html` enthält dann den Inhalt aus dem
Feed und `note` den Grund (`note.failed`, `note.nolink`, `note.notext`, `note.empty`).
Der Aufruf markiert den Artikel **nicht** als gelesen; das macht `POST /articles/flag`.

### Ändern

```bash
curl -X POST -H "Authorization: Bearer $KEY" -H "Content-Type: application/json" \
  -d '{"ids":["heise:cd69…"],"flag":"read","value":true}' https://feedy.example.com/api/v1/articles/flag
```

Antwort: `{ "changed": 1 }`. Löschen: `{ "deleted": 1 }`. Rückgängig: `{ "restored": ["heise:cd69…"] }`.

`POST /articles/undo` ohne Rumpf macht das letzte Löschen rückgängig. Mit `{ "ids": ["…"] }` wird genau
das Löschen dieser Artikel rückgängig gemacht; ist das schon geschehen, passiert nichts
(`"restored": []`). Programme, die einen Aufruf nach einer verlorenen Antwort wiederholen, sollten
deshalb die IDs mitschicken und bei `flag` immer `value` angeben statt umzuschalten.

## Aktualisieren

`POST /sync` holt alle Feeds und antwortet, wenn es fertig ist:

```json
{ "skipped": false, "redisDown": false, "new": 3, "ok": 2, "unchanged": 5, "failed": 1,
  "errors": ["orf: HTTP 503"], "at": 1794376800 }
```

Der Server aktualisiert ohnehin selbst im eingestellten Abstand.

## Konfiguration übertragen

`GET /config` liefert eine Datei im Format der `config.json` der Windows-Version, ohne Redis-Passwort:

```json
{ "Feeds": { "heise": { "name": "heise online", "url": "https://…", "notify": true } },
  "Redis_Host": "127.0.0.1", "Redis_Port": 63799, "SyncMinutes": 10, "Images": false }
```

`POST /config` nimmt eine solche Datei (auch die alte `config_ps.json`) als Rumpf und übernimmt die Feeds,
die es noch nicht gibt. Zugangsdaten in der Datei werden ignoriert. Antwort:
`{ "added": 4, "existing": 1, "invalid": 0 }`. Die Feeds behalten ihre IDs, deshalb bleiben die Artikel dieselben.
