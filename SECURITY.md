# Sicherheit

## Eine Lücke melden

Bitte nicht als öffentliches Issue, sondern über „Report a vulnerability“ im Reiter *Security* dieses
Repositorys (GitHub Security Advisories).

## Was Feedy schützt

**Fremde Inhalte.** Feeds und Webseiten sind nicht vertrauenswürdig.

- HTML wird nach Allowlist bereinigt: Nur erlaubte Elemente und Attribute bleiben, jedes Tag wird neu
  aufgebaut. Skripte, Ereignis-Attribute, eingebettete Objekte und `javascript:`-, `data:`- oder
  `file:`-Adressen kommen nicht durch. Dazu gehören Tests mit bekannten Angriffsmustern und
  Zufallseingaben, in beiden Versionen.
- Web-App: zusätzlich Content Security Policy ohne Inline-Skripte und Trusted Types; bereinigtes HTML
  ist die einzige Stelle, an der HTML in die Seite gelangt.
- XML (Feeds, OPML) wird ohne DTD und ohne externe Zugriffe gelesen; Antworten sind auf 10 MB begrenzt.
- Adressen: nur `http` und `https`. Der Server verbindet sich nicht mit privaten, lokalen oder
  Link-Local-Adressen (geprüft an der aufgelösten Adresse beim Verbindungsaufbau, auch nach
  Weiterleitungen), außer `FEEDY_ALLOW_PRIVATE=1` ist gesetzt.
- Bilder sind standardmäßig aus (keine Zählpixel); eingeschaltet nur über HTTPS.

**Zugang zum Server.**

- Passwort mit PBKDF2-SHA256 (600 000 Runden) gespeichert; Sitzungen und API-Schlüssel nur als Hash.
- Sitzungs-Cookie `HttpOnly`, `SameSite=Strict`, über HTTPS `Secure`. Schreibende Aufrufe brauchen
  einen eigenen Header und die eigene Herkunft (Schutz vor CSRF).
- Höchstens 5 Fehlversuche in 5 Minuten pro Adresse bei Anmeldung, Einrichtung und Passwortwechsel.
- Das erste Passwort lässt sich nur mit dem Einrichtungscode setzen.
- API-Schlüssel haben weniger Rechte als das Passwort: Sie können keine Schlüssel anlegen oder
  widerrufen und weder die Redis-Verbindung noch das Passwort ändern. Ein entwendeter Schlüssel lässt
  sich deshalb vollständig durch Widerrufen entwerten; damit geöffnete Browser werden dabei abgemeldet.
- Mitteilungen gehen nur an die Push-Dienste der Browser (feste Liste von Hosts).
- Der Container läuft als Nicht-root, ohne Shell, mit schreibgeschütztem Dateisystem und ohne Capabilities.

**Geheimnisse.** Passwörter stehen nie in Protokollen und werden von der API nie ausgegeben; der
Konfigurations-Export enthält kein Redis-Passwort. Das Redis-Passwort selbst liegt im Klartext in
`config.json` (Windows) bzw. `feedy.json` (Server, Dateirechte 0600), weil Feedy es zum Verbinden braucht.

## Was man selbst tun muss

- Den Server nur über HTTPS ins Internet stellen (Reverse Proxy), Redis gar nicht.
- Redis mit Passwort betreiben und nur dort erreichbar machen, wo Feedy läuft.
- `config.json`, `feedy.json` und `.env` nie in ein Repository legen (`.gitignore` schließt sie aus).
