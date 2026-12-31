# Maxxisun Smart Control

Strompreise, Solarprognose, Verlauf und Ladeautomatik für die **Maxxisun CCU V2+** in Home Assistant, unter Windows oder in Docker. Läuft im Heimnetz, ohne Cloud-Konto.

> **Experimentell und inoffiziell.** Community-Projekt, nicht mit Maxxisun verbunden. „Maxxisun“ ist eine Marke des jeweiligen Inhabers. Nutzung auf eigene Verantwortung.

## Home Assistant

[![Repository zu Home Assistant hinzufügen](https://my.home-assistant.io/badges/supervisor_add_addon_repository.svg)](https://my.home-assistant.io/redirect/supervisor_add_addon_repository/?repository_url=https%3A%2F%2Fgithub.com%2Fderdschuh%2Fmaxxisun-smart-control)

1. Auf den Knopf klicken und das Hinzufügen bestätigen.
2. Im App-Store **Maxxisun Smart Control** auswählen und auf **Installieren** tippen. Das dauert einige Minuten.
3. **Starten** und bei Bedarf **In Seitenleiste anzeigen** einschalten. Links erscheint **MS Smart Control**.

Klappt der Knopf nicht: Im App-Store oben rechts im Menü **Repositories** öffnen und `https://github.com/derdschuh/maxxisun-smart-control` eintragen.

**Voraussetzung:** Home Assistant OS auf 64-Bit-Hardware (z. B. Raspberry Pi 4/5, PC oder virtuelle Maschine) und eine CCU V2+ im selben Heimnetz.

## Windows

1. Unter [Releases](https://github.com/derdschuh/maxxisun-smart-control/releases) bei der neuesten Version `MaxxisunSmartControl.exe` herunterladen.
2. In einen eigenen Ordner legen und starten. Eine Installation ist nicht nötig, die Einstellungen liegen im selben Ordner.
3. Neue Version: die alte EXE im selben Ordner ersetzen. Vorher unter **Einstellungen** auf **Programm beenden** klicken, das X schließt nur das Fenster.

Die EXE ist nicht signiert, deshalb kann Windows beim ersten Start warnen. Wer sie lieber selbst baut, startet `src/build.bat` (braucht das .NET 10 SDK).

## Docker (NAS, Raspberry Pi)

`MaxxisunSmartControl-Docker.zip` aus den [Releases](https://github.com/derdschuh/maxxisun-smart-control/releases) entpacken, in `docker-compose.yml` ein Passwort eintragen und `docker compose up -d --build` ausführen. Danach im Browser `http://<IP des Geräts>:8099` öffnen, der Benutzername ist beliebig.

## Bitte beachten

- Nur ein Programm darf die CCU steuern. Andere Automatiken vorher ausschalten.
- Nach der Installation steht die Betriebsart auf **Automatisch**. Bis du sie umstellst, schreibt die App keinen Zeitplan in die CCU.

Mehr dazu in der [Anleitung](maxxisun_smart_control/DOCS.md) und in den [Änderungen](maxxisun_smart_control/CHANGELOG.md).

## Unterstützen

Das Programm ist kostenlos. Wer mag, kann die Entwicklung [per PayPal unterstützen](https://www.paypal.me/DominikBundschuh). Damit hilfst du auch, den Betrieb von [MS-Wiki.de](https://ms-wiki.de) zu finanzieren.

## Für Entwickler

Der Quellcode liegt in [`src/`](src/) (.NET 10, ohne fremde Pakete). Neue Version: Nummer in `src/SmartControl.csproj`, `maxxisun_smart_control/config.yaml` und `Dockerfile` erhöhen, `CHANGELOG.md` ergänzen, `./paket.sh` ausführen und nach `main` pushen. EXE und Docker-Paket baut GitHub dann selbst.

## Lizenz und Quellen

Programm: MIT, siehe [LICENSE](LICENSE). Das Hausbild (`src/wwwroot/house.png`) stammt aus der Maxxisun-App und fällt nicht unter diese Lizenz.
Strompreise: Bundesnetzagentur | SMARD.de (CC BY 4.0), Prognose: EPEX Predictor. Wetter: Open-Meteo.com (CC BY 4.0). Orte: OpenStreetMap.
