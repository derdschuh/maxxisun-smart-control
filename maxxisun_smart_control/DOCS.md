# Maxxisun Smart Control

## Einrichten

1. App starten und links in der Seitenleiste **MS Smart Control** öffnen.
2. **CCU suchen** antippen. Findet die Suche nichts, die IP-Adresse der CCU von Hand eintragen.
3. Unter **Strompreise** die Zuschläge des eigenen Stromtarifs eintragen.
4. Unter **Solar** die eigenen Modulflächen eintragen, falls die Ladeautomatik Sonnenstrom einplanen soll.

Nach der Installation ist die Betriebsart **Automatisch** aktiv. Bis du sie umstellst, schreibt die App keinen Zeitplan in die CCU.

## Betriebsarten

- **Automatisch**: Die CCU regelt selbst wie bisher.
- **Ladeautomatik**: Die App plant Laden und Halten nach Strompreis, Solarprognose und Verbrauch.
- **Laden**: Der Speicher lädt aus dem Netz.
- **Halten**: Der Speicher gibt keinen Strom ab, Sonnenstrom lädt weiter.

Laden und Halten schreibt die App nur für drei Stunden im Voraus und verlängert laufend. Fällt sie aus, endet der Vorgang mit dem Zeitfenster. Bleibt sie länger aus, bitte in der Maxxisun-App prüfen, ob noch ein Zeitplan aktiv ist: Er könnte sich am nächsten Tag wiederholen.

Ausführlichere Erklärungen stehen in der App unter **Hilfe** (Fragezeichen oben rechts).

## In Automationen verwenden

Ist in Home Assistant ein MQTT-Broker eingerichtet, erscheint das Gerät **Maxxisun Smart Control** von selbst. Es enthält die Auswahl *Betriebsart* sowie Strompreis, Plan, nächstes Laden, Speicherinhalt und Reichweite, dazu die Messwerte: PV, Hausverbrauch, Netz, Ladestand, Lade- und Entladeleistung. Mit der Betriebsart lässt sich der Speicher aus eigenen Automationen oder aus EOS steuern.

Für das Energie-Dashboard braucht Home Assistant zusätzlich Zählerstände (Netzbezug, Einspeisung, PV-Ertrag, Laden, Entladen). Diese Sensoren erscheinen, sobald die CCU selbst an denselben Broker meldet, einzustellen auf der Seite der CCU unter `/integrations/mqtt`.

## Bitte beachten

- Immer nur **ein** Programm darf die CCU steuern. In „Maxxisun MQTT“ vorher die Automatik ausschalten, ebenso eigene Automationen für Wintermodus oder Zeitplan.
- Ändert jemand den Zeitplan in der Maxxisun-App, schaltet sich die Steuerung aus und meldet das.
- Beim Stoppen der App wird ihr Zeitplan in der CCU beendet.
- Netzladen braucht ein Modell, das aus dem Netz laden kann, und einen passend eingestellten maximalen Ladestand.

## Herkunft

Inoffizielles Community-Projekt, nicht mit Maxxisun verbunden. Nutzung auf eigene Verantwortung.
Strompreise: Bundesnetzagentur | SMARD.de, CC BY 4.0. Wetter: Open-Meteo.com.
