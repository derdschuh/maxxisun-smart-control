# Changelog

## 1.5.0

- Ein Zeitplan hat höchstens 8 Zeitfenster statt 12. Lehnt die CCU ihn trotzdem ab, plant das Programm sofort neu mit weniger
- Speicher kompakt als Liste: Ladestand, Leistung und Module in einer Zeile
- Am PC lässt sich die linke Seite für sich scrollen, das Haus passt sich der Fensterhöhe an
- Bei mehreren Speichern steht die Solarleistung je Speicher wieder direkt am Haus
- „CCU steuern“ ist in die Einstellungen umgezogen. Unter „Steuern“ bleiben Wintermodus und eigener Zeitplan
- Strompreise: Balken unter dem Diagramm entfernt, die Farben erklärt die Legende

## 1.4.3

- Kleinere Anpassungen

## 1.4.2

- Hilfe neu gestaltet: Themen in Gruppen, mit Symbolen

## 1.4.1

- „Nach Bedarf“ plant mit allen feststehenden Preisen statt nur mit den nächsten 24 Stunden und erkennt so auch den nächsten teuren Abend
- Feste Ladestunden werden gleitend geplant: höchstens so viele Stunden in jeweils 24 Stunden. Das Laden wartet auf billigeren Strom nach Mitternacht
- Ein Plan hat zusammen höchstens 12 Zeitfenster, auch über Mitternacht
- Übernimmt die CCU einen Zeitplan nicht, steht der Grund in der Meldung. Das Programm gibt ihr außerdem etwas mehr Zeit

## 1.4.0

- Home Assistant bekommt jetzt auch die Messwerte: PV, Hausverbrauch, Netz, Ladestand, Lade- und Entladeleistung, Temperatur und eingestellte Ladegrenzen
- Meldet die CCU selbst an denselben MQTT-Broker, kommen die Zählerstände dazu, passend für das Energie-Dashboard, außerdem Autarkie und Störung

## 1.3.1

- Oberfläche überarbeitet: Betriebsart als Karten mit Symbol und Kurzbeschreibung, einheitliche Schalter und Auswahlfelder, Tagesauswahl bei Solar in einer Zeile
- Strompreise: Begründung kurz, Details zum Aufklappen
- Preistabelle: eine Zeile je Stunde mit vier Viertelstunden, eingefärbt nach Plan

## 1.3.0

- Wintermodus: Zeitraum im Jahr einstellbar, zum Beispiel 1. November bis 28. Februar
- Hilfe zum Wintermodus um Solarprognose und Zeitraum ergänzt

## 1.2.3

- Verlauf: Zeitraum als gleichmäßige Leiste, Monate mit Pfeilen blättern
- Nach dem automatischen Neuladen bleibt der geöffnete Bereich erhalten

## 1.2.2

- Nach einem Update lädt sich die geöffnete Oberfläche selbst neu

## 1.2.1

- Verlauf: Tabelle fürs Handy überarbeitet, mit Summenzeile

## 1.2.0

- Am Handy eine feste Leiste unten: Alle Bereiche sind ohne Wischen erreichbar, Einstellungen und Hilfe oben rechts
- Neue Hilfeseite im Programm
- Diagramme: Angetippte Werte bleiben offen, bis man woanders tippt

## 1.1.5

- Heißt in der Seitenleiste von Home Assistant jetzt „MS Smart Control“
- Als experimentell gekennzeichnet

## 1.1.4

- Balken in „Verlauf“ und „Solar“ füllen auch breite Bildschirme
- Windows: Eine neue Version beendet die noch laufende alte selbst
- Fehlende Erklärungen unter den Eingabefeldern ergänzt
- Richtiger Grund, wenn der Ladestand unter dem Mindest-Ladestand liegt

## 1.1.3

- Die grünen Punkte folgen jetzt genau den Leitungen im Hausbild und laufen hinter dem Speicher durch
- Nach dem ersten Fund der CCU werden die Stundenwerte sofort gelesen, nicht erst zur nächsten vollen Stunde
- Messlücken: angebrochener erster Tag richtig berücksichtigt

## 1.1.2

- Neue Verbindung zum Supervisor von Home Assistant (die bisherige wird dort abgeschafft)

## 1.1.1

- Dunkle Darstellung ist jetzt Standard, in den Einstellungen umschaltbar: Dunkel, Hell, Wie das Gerät
- Messlücken: übliche Aussetzer von wenigen Minuten am Tag und der erste Tag der Aufzeichnung zählen nicht mehr

## 1.1.0

- Verlauf: „Dieser Monat“ und „Letzter Monat“ als echte Kalendermonate, passend zum Zählerstand
- Hinweis auf Messlücken der CCU, mit hochgerechnetem Netzbezug
- Monatsertrag weiterer Balkonkraftwerke eintragen, er zählt dann zum Hausverbrauch

## 1.0.0

- Erste Version. Funktionen aus „Maxxisun MQTT“ 3.10.0, jetzt mit Oberfläche im Browser
- Läuft als Home-Assistant-App, in Docker und unter Windows
- Betriebsart in Home Assistant auswählbar: Automatisch, Ladeautomatik, Laden, Halten
