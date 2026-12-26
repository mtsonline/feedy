# Daten in Redis

Beide Versionen von Feedy lesen und schreiben dieselben Schlüssel. Wer dieses Format einhält, kann
weitere Programme anschließen.

| Schlüssel | Typ | Inhalt |
|---|---|---|
| `feed:<basis>:chunks` | Liste | Namen der Chunks eines Feeds, der neueste zuerst |
| `chunk:<basis>:<n>` | Hash | höchstens 1000 Artikel: Feld = Artikel-ID, Wert = JSON |
| `feed:<basis>:chunkseq` | Zahl | Zähler für den nächsten Chunk-Namen |
| `deleted_articles` | Sortierte Menge | MD5 gelöschter Links, Wert = Zeitpunkt; Einträge älter als 100 Tage entfallen |
| `feedy:rev` | Zahl | wird bei jeder Änderung erhöht; daran erkennen andere Geräte Änderungen |
| `feedy:feeds` | Hash | Feed-Liste des Servers: Feld = Feed-ID, Wert = `{"name","url","notify"}` |
| `migrated_to_chunks_v3` | Text | Merker der einmaligen Umstellung alter Datenstände |

`<basis>` ist die Feed-ID vor dem Punkt: `heise.security` liegt unter `heise`.

## Artikel

ID: `<basis>:<md5 des Links, klein geschrieben>`.

```json
{ "id": "heise:cd69b81ea00cc2798797293cbc92d643", "feedId": "heise", "title": "…", "link": "https://…",
  "description": "…", "content": "…", "date": 1794376800,
  "archived": "false", "marked": "false", "read": "true" }
```

- `date` ist eine Zahl (Unix-Sekunden).
- `archived`, `marked` und `read` sind die **Texte** `"true"` oder `"false"`. Fehlt `read`, gilt der Artikel als ungelesen.
- Unbekannte Felder müssen beim Speichern erhalten bleiben.
- `content` und `description` sind ungeprüftes HTML aus dem Feed; vor der Anzeige immer bereinigen.

## Regeln beim Schreiben

1. Neue Artikel mit `HSETNX` in den neuesten Chunk. Ist er voll, einen neuen Namen über
   `INCR feed:<basis>:chunkseq` holen und mit `LPUSH` an die Liste hängen.
2. Beim Löschen: `HDEL` aus dem Chunk und `ZADD deleted_articles <jetzt> <md5>`. Ein leerer Chunk wird
   aus der Liste genommen (`LREM`), aber nur, wenn er wirklich leer ist.
3. Nach jeder Änderung `INCR feedy:rev`.
4. Vor dem Anlegen prüfen, ob die MD5 in `deleted_articles` steht; dann den Artikel nicht anlegen.

Die Windows-Version hält ihre Feed-Liste in `config.json`, der Server in `feedy:feeds`. Mit dem
Export und Import der Konfiguration bleiben beide gleich.
