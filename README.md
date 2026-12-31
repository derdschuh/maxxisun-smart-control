# Maxxisun Smart Control

Strompreise, Solarprognose, Verlauf und Ladeautomatik für die **Maxxisun CCU V2+** in Home Assistant. Läuft im Heimnetz, ohne Cloud-Konto.

> **Experimentell und inoffiziell.** Community-Projekt, nicht mit Maxxisun verbunden. „Maxxisun“ ist eine Marke des jeweiligen Inhabers. Nutzung auf eigene Verantwortung.

## Installieren

[![Repository zu Home Assistant hinzufügen](https://my.home-assistant.io/badges/supervisor_add_addon_repository.svg)](https://my.home-assistant.io/redirect/supervisor_add_addon_repository/?repository_url=https%3A%2F%2Fgithub.com%2Fderdschuh%2Fmaxxisun-smart-control)

1. Auf den Knopf klicken und das Hinzufügen bestätigen.
2. Im App-Store **Maxxisun Smart Control** auswählen und auf **Installieren** tippen. Das dauert einige Minuten.
3. **Starten** und bei Bedarf **In Seitenleiste anzeigen** einschalten. Links erscheint **MS Smart Control**.

Klappt der Knopf nicht: Im App-Store oben rechts im Menü **Repositories** öffnen und `https://github.com/derdschuh/maxxisun-smart-control` eintragen.

**Voraussetzung:** Home Assistant OS auf 64-Bit-Hardware (z. B. Raspberry Pi 4/5, PC oder virtuelle Maschine) und eine CCU V2+ im selben Heimnetz.

## Bitte beachten

- Nur ein Programm darf die CCU steuern. Andere Automatiken vorher ausschalten.
- Nach der Installation steht die Betriebsart auf **Automatisch**. Bis du sie umstellst, schreibt die App keinen Zeitplan in die CCU.

Mehr dazu in der [Anleitung](maxxisun_smart_control/DOCS.md) und in den [Änderungen](maxxisun_smart_control/CHANGELOG.md).

## Lizenz und Quellen

Programm: MIT, siehe [LICENSE](LICENSE). Das Hausbild stammt aus der Maxxisun-App und fällt nicht unter diese Lizenz.
Strompreise: Bundesnetzagentur | SMARD.de (CC BY 4.0), Prognose: EPEX Predictor. Wetter: Open-Meteo.com (CC BY 4.0). Orte: OpenStreetMap.
