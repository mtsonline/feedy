# Feedy

<img src="web/public/icons/logo.svg" alt="" width="140" align="right">

Barrierefreier RSS-Reader: Feeds lesen, auf die Leseliste setzen, archivieren. Die Artikel liegen in
einem eigenen Redis; alle Geräte teilen sich denselben Stand.

Es gibt zwei Programme, die dieselben Daten nutzen:

| | Windows-Version | Server mit Web-App |
|---|---|---|
| Ordner | [`windows/`](windows/) | `cmd/`, `internal/`, `web/` |
| Für | Windows 10 und 11, läuft im Infobereich | jedes Gerät mit Browser, als App installierbar (Android, iOS, Desktop) |
| Bedienung | nur Tastatur, optimiert für NVDA und JAWS | Tastatur, Screenreader, Touch; WCAG 2.2 AA |
| Daten | direkt aus Redis **oder** über die API des Servers (nur Port 443 nötig) | über die API des Servers, der mit Redis spricht |
| Mitteilungen | – | pro Feed einschaltbar (Web Push), auch bei geschlossener App |
| Sprache | Deutsch | Deutsch und Englisch |

## Funktionen

- **Feeds** (RSS, Atom, RDF) werden im Hintergrund geholt, alle gleichzeitig; unveränderte Feeds werden übersprungen.
- **Drei Ansichten:** Feeds, Leseliste, Archiv. Artikel sind gelesen oder ungelesen, mit Filter und Suche.
- **Volltext:** Feedy lädt die Seite zum Artikel und zeigt nur den eigentlichen Text.
- **Löschen mit Rückgängig.** Gelöschte Artikel kommen bei der nächsten Aktualisierung nicht wieder.
- **Übertragen:** Feeds als OPML oder als `config.json` exportieren und importieren, zwischen allen Versionen.
- **Sicher:** Fremdes HTML wird nach Allowlist bereinigt, es läuft kein fremdes Skript. Details: [SECURITY.md](SECURITY.md).

## Server mit Web-App

Ein Browser kann nicht selbst mit Redis sprechen, darf fremde Feeds nicht direkt laden und kann keine
Mitteilung auslösen, wenn die App geschlossen ist. Das übernimmt der Feedy-Server: ein einzelnes kleines
Programm, das neben Redis läuft, die Web-App ausliefert und die [API](docs/api.md) anbietet.

### Starten

Voraussetzung: Docker mit Compose und ein Redis (derselbe wie für die Windows-Version).

```bash
curl -O https://raw.githubusercontent.com/mtsonline/feedy/main/docker-compose.yml
docker compose up -d
docker compose logs app        # zeigt beim ersten Start den Einrichtungscode
```

Das fertige Image `ghcr.io/mtsonline/feedy` entsteht mit dem ersten Release. Bis dahin, oder wer lieber
selbst baut, startet aus dem Quelltext:

```bash
git clone https://github.com/mtsonline/feedy.git && cd feedy
docker compose -f docker-compose.local.yml up -d --build
docker compose -f docker-compose.local.yml logs app
```

Dann:

1. `http://localhost:8088` öffnen.
2. Einrichtungscode aus dem Protokoll eingeben und ein Passwort festlegen.
3. In den Einstellungen Host, Port und Passwort von Redis eintragen. Läuft Redis auf demselben Server,
   ist der Host `host.docker.internal`.
4. Feeds anlegen oder unter „Daten übertragen“ die `config.json` der Windows-Version importieren.

Für Handy, Installation als App und Mitteilungen braucht die Seite **HTTPS**: einen Reverse Proxy
(Caddy, nginx, Traefik) für eine eigene Domain auf `http://127.0.0.1:8088` weiterleiten lassen und in
einer Datei `.env` neben `docker-compose.yml` `FEEDY_TRUST_PROXY=1` und `FEEDY_BASE_URL=https://…` setzen
(Vorlage: [`.env.example`](.env.example)).

Neue Version holen: `docker compose up -d`. Die Geräte laden die neue Oberfläche selbst.

### Einstellungen (Umgebungsvariablen)

| Variable | Standard | Bedeutung |
|---|---|---|
| `FEEDY_LISTEN` | `:8080` | Adresse, auf der der Server lauscht |
| `FEEDY_DATA` | `/data` | Ordner für den eigenen Zustand des Servers (`feedy.json`) |
| `FEEDY_BASE_URL` | – | öffentliche Adresse, z. B. `https://feedy.example.com` |
| `FEEDY_SETUP_CODE` | zufällig | Code für das erste Öffnen; ohne Angabe steht er im Protokoll |
| `FEEDY_TRUST_PROXY` | `0` | `1`, wenn ein Reverse Proxy davor steht |
| `FEEDY_ALLOW_PRIVATE` | `0` | `1` erlaubt Feeds und Seiten in privaten Netzen |
| `FEEDY_REDIS_HOST`, `_PORT`, `_PASSWORD` | – | erste Redis-Verbindung, später in der App änderbar |

### Befehle am Server

```bash
docker compose exec app /feedy key "Windows-PC"    # API-Schlüssel anlegen (wird einmal angezeigt)
docker compose exec app /feedy keys                # Schlüssel auflisten
docker compose exec app /feedy revoke ID           # Schlüssel widerrufen
docker compose exec app /feedy reset-password      # Passwort vergessen: danach neu starten, neuer Einrichtungscode
```

### Mitteilungen

In den Einstellungen der Web-App „Auf diesem Gerät einschalten“ wählen und die Feeds ankreuzen, für die
neue Artikel gemeldet werden sollen. Auf iPhone und iPad geht das nur für die App auf dem
Home-Bildschirm (Teilen, dann „Zum Home-Bildschirm“).

### API für andere Programme

Die Web-App nutzt dieselbe API wie jedes andere Programm. Ein API-Schlüssel (Einstellungen oder
`feedy key NAME`) genügt; er öffnet auch die Web-App, wenn man ihn ins Passwortfeld eingibt.
Beschreibung mit Beispielen: [docs/api.md](docs/api.md).

## Windows-Version

Anleitung, Tasten und Einstellungen: [windows/LIESMICH.md](windows/LIESMICH.md).

Sie arbeitet wahlweise direkt mit Redis oder über die API des Servers; dann genügt HTTPS auf Port 443
(siehe „Zwei Betriebsarten“ in der Anleitung).

Kurz: Ordner `windows` herunterladen, `build.cmd` starten (nutzt den in Windows eingebauten Compiler,
es muss nichts installiert werden), `Feedy.exe` starten. Fertige Programme liegen, sobald es ein
Release gibt, unter [Releases](https://github.com/mtsonline/feedy/releases); ein Release entsteht
durch einen Tag der Form `v12.1.0`.

## Daten

- **Redis** enthält Artikel, Löschliste und (für den Server) die Feed-Liste. Aufbau: [docs/daten-in-redis.md](docs/daten-in-redis.md).
- **`config.json`** (Windows) enthält Feeds, Tastenkürzel und den Redis-Zugang. Sie gehört nicht ins Repository.
- **`feedy.json`** (Server, im Volume `/data`) enthält das Passwort als Hash, Sitzungen und API-Schlüssel als
  Hash, den Redis-Zugang und die Geräte für Mitteilungen.

## Entwickeln und Prüfen

```bash
scripts/precheck.sh          # gofmt, go vet, Go-Tests mit echtem Redis, Browser-Tests mit axe
cd windows && ./run-tests.sh # 79 Tests der Windows-Version (Mono, echtes Redis, API-Betrieb gegen den Server)
```

Jeder Stand auf `main` läuft durch die [CI](.github/workflows/ci.yml): Server-Tests, Browser-Tests,
Tests der Windows-Version und ein Bau mit dem echten Windows-Compiler.

## Lizenz

Apache-2.0, siehe [LICENSE](LICENSE). Die Verschlüsselung der Mitteilungen stammt aus
[Tickytally](https://github.com/mtsonline/tickytally).
