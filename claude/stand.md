# Feedy – Stand und Entscheidungen

Stand: 27.12.2026

## Entscheidungen

- **Zwei Programme, ein Redis:** Windows-Version (C#, `windows/`) und Server mit Web-App (Go). Das
  Redis-Format ist für beide gleich und in `docs/daten-in-redis.md` beschrieben.
- **Web-App braucht einen Server:** Browser können weder Redis ansprechen noch fremde Feeds laden noch
  bei geschlossener App benachrichtigen. Der Server liefert die App aus und bietet die API `/api/v1`.
- **API für alle:** Die Web-App nutzt dieselbe API wie andere Programme. Zugang für Programme über
  API-Schlüssel (Einstellungen oder `feedy key NAME`); ein Schlüssel öffnet auch die Web-App.
- **Feed-Liste:** Der Server hält sie in Redis (`feedy:feeds`), die Windows-Version in `config.json`.
  Export und Import der Konfiguration (Format der Windows-Version) und OPML verbinden beide.
- **Windows-Version mit zwei Betriebsarten:** direkt Redis oder `"Mode": "api"` über den Server
  (`ApiStore` ersetzt `Store`, gleiche Oberfläche). Im API-Betrieb liegt die Feed-Liste auf dem Server.
- **Windows im API-Betrieb:** Änderungen wirken sofort im Cache und gehen im Hintergrund der Reihe nach
  an den Server (`ApiStore`, Warteschlange). Ist der Server nicht erreichbar, bleiben sie sichtbar,
  warten (auch über einen Neustart, `feedy_ausstehend.json`) und werden nachgeholt; Ausfall und
  Rückkehr werden je einmal angesagt. Lehnt der Server etwas ab, wird es als „nicht ausgeführt“ benannt
  und der Cache an den Server angeglichen. Aufrufe sind wiederholbar: `flag` immer mit `value`,
  `undo` mit `ids`.
- **Rechte der API-Schlüssel:** Schlüssel anlegen und widerrufen, Redis-Verbindung und Passwort ändern
  geht nur nach Anmeldung mit dem Passwort (`owner`-Routen), nie mit einem Schlüssel, auch nicht in
  einer damit geöffneten Web-App. Widerrufen meldet die damit geöffneten Browser ab.
- **Go ohne fremde Abhängigkeiten**, Oberfläche ohne Framework (Vorlage: Tickytally).
- **Windows-Version:** C#-5-kompatibel, gebaut mit dem in Windows enthaltenen `csc.exe`.
- **Bilder** sind in beiden Versionen standardmäßig aus.
- **Lizenz:** Apache-2.0 wie Tickytally.

## Fokus- und Vorlese-Regeln (aus den Rückmeldungen mit NVDA)

- Gelesene Artikel beginnen in der Ansicht „alle“ mit „gelesen:“, ungelesene haben keinen Vorsatz.
- Nach dem Entfernen einer Zeile steht der Fokus auf dem nächsten älteren Artikel.
- Windows: beim Ansichtswechsel erst die neue Ansicht fokussieren, dann die alte ausblenden; bei der
  Rückkehr aus der Artikelansicht trägt die Liste vorübergehend keinen Namen.
- Windows: nächster/voriger Artikel mit Strg+Bild ab/auf (einstellbar).
- Web: nach jedem Seitenwechsel liegt der Fokus auf der Überschrift, nach der Rückkehr aus einem Artikel
  auf dessen Zeile.

## Offen

- Mit NVDA unter Windows und mit TalkBack/VoiceOver am Handy prüfen (nur am echten Gerät möglich).
- Mitteilungen an echten Geräten prüfen (Push-Dienste der Browser sind in den Tests ersetzt).

## Ideen

- Feed-Gruppen; Stichwort-Regeln (automatisch gelesen oder gelöscht); Artikel als Text exportieren.
- Mehrfachauswahl in der Web-App; Passkeys zur Anmeldung.
