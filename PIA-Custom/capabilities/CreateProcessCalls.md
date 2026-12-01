# Create process calls

## Prompt

Bereite im geöffneten TIA-Portal-Projekt einen IAS-Process-Aufruf vor. Die Process-Bausteine senden Taktzeit und Bauteilstatus an die PIA Industrial App Suite.

1. **Ziel und Bausteinvariante bestimmen.** Ermittle PLC, Station, Zielbaustein und Einfügestelle. Prüfe vorhandene Process-Aufrufe in der Station, einschließlich Aufrufen über Vorlagenbausteine. Verwende `FB_MqttEvaluateProcess` für die Daten eines Bauteils und `FB_MqttEvaluateProcessMultipleParts`, wenn mehrere Bauteildatensätze gemeinsam erfasst und gesendet werden sollen. Kläre die Anzahl der Bauteile, wenn sie aus dem Auftrag und dem Stationsablauf nicht hervorgeht. Lies die Schnittstelle des gewählten FB im Projekt und verwende die Programmiersprache an der Einfügestelle.

2. **Ablauf und Beschaltung ermitteln.** Prüfe, wann der Prozess beginnt und endet, wann die Bauteildaten gültig sind und wann sie gesendet werden sollen. Nutze vorhandene Stationssignale und nahe gelegene IAS-Aufrufe als Referenz. Kläre noch offene Zuordnungen gezielt.

   | Parameter | Beschaltungsregel |
   | --- | --- |
   | `Active` | Setze den Eingang beim Start des Prozesses auf `TRUE` und am Ende auf `FALSE`. Solange `Active` auf `TRUE` steht, misst der Baustein die Bearbeitungszeit. |
   | `SaveData` | Setze den Eingang während `Active = TRUE` einmal auf `TRUE`, sobald die aktuellen Bauteildaten vollständig und gültig sind. Zu diesem Zeitpunkt übernimmt der Baustein die Daten für den späteren Versand. Zeige den Speicherzeitpunkt und seine Bedingung in der Vorschau. |
   | `ProcessData` | Verwende beim Einzelteil-FB die zum Bauteil gehörende Prozessdatenstruktur. Prüfe Quellpfad und Typ anhand der ausgelesenen Schnittstelle. |
   | `Parts` | Übergib beim Mehrteil-FB das zur Schnittstelle passende Array mit den Prozessdaten der Bauteile. Zeige die Zuordnung der Bauteile zu den Arrayplätzen und kläre, wie unbenutzte Plätze im Projekt behandelt werden. |
   | `IgnoreSave` | Setze den Eingang auf `TRUE`, wenn der Takt nicht gesendet werden soll. Typische Fälle sind Teile, die die Station aus logistischen Gründen ohne Bearbeitung durchlaufen, sowie Teile, die zuvor als NOK bewertet wurden. |
   | `Tag` | Kennzeichne, ob es sich um ein Normalteil oder einen Sonderablauf wie Kalibrierung, Wiederholmessung oder DryRun handelt. Sonderabläufe dürfen nicht als normale Taktzeit eines Serienteils gewertet werden. Ermittle die gültigen `Byte`-Werte anhand vorhandener Projektaufrufe oder Dokumentation und frage bei fehlender Zuordnung nach. |
   | `ModuleName`, `StationName`, `RuntimeData`, `RuntimeBuffer`, `RuntimeSettings` | Verwende für vorhandene Pins die geprüften Signale und DB-Strukturen aus den nächstgelegenen IAS-Aufrufen. |
   | `Error` | Prüfe, wie der Ausgang im Projekt verwendet wird, und zeige die vorgesehene Beschaltung in der Vorschau. |

3. **Änderung vorschauen und freigeben lassen.** Zeige Zielstelle, Programmiersprache, FB-Variante, Instanz, Prozesssignale und vollständige Beschaltung. Zeige bei der Mehrteilvariante zusätzlich die Arrayzuordnung. Schlage Netzwerktitel und Kommentare für neue Deklarationen vor. Liste offene oder bewusst leer belegte Eingänge einzeln zur manuellen Prüfung auf. Warte auf die ausdrückliche Freigabe der konkreten Vorschau.

4. **Freigegebenen Aufruf erstellen und prüfen.** Füge den Aufruf über den PIA-MCP ein, wenn die Einfügestelle und die Instanzform unterstützt werden. Lies den Aufruf zurück und vergleiche ihn mit der Vorschau. Übersetze die betroffene PLC-Software offline und melde Fehler, Warnungen und offene Prüfpunkte. Speichere nur nach ausdrücklicher Zustimmung.

### Typische Fragen und erwartete Ausgabe

| Frage im Chat | Vorgehen und erwartete Ausgabe |
| --- | --- |
| „Sende die Prozessdaten für das Bauteil dieser Station.“ | Prüfe den Einzelteil-FB und zeige Prozesssignale, Versandbedingung und die Quelle für `ProcessData`. |
| „Sende die Prozessdaten für beide Bauteile der Station.“ | Prüfe den Mehrteil-FB und zeige, welche Datenstruktur zu welchem Platz in `Parts` gehört. |

## Benötigte Funktionen

| Aufruf | Herkunft / Quellpfad | Zweck und Bedingung | Status |
| --- | --- | --- | --- |
| `GetProjectStructure`, `CheckLibraryUsage` | `PIA-Custom/Server/ProjectStructureTool.cs`, `PIA-Custom/Server/LibraryUsageTool.cs` | Zielstation, Bibliotheksidentität und vorhandene Aufrufe ermitteln. | implementiert |
| `GetPlcBlockInterface`, `GetPlcCallConnections`, `DescribeBlockLogic` | `PIA-Custom/Server/PlcInspectionTools.cs`, Upstream-MCP | Schnittstelle, Datenstrukturen, Prozesssignale und vorhandene Beschaltung prüfen. | verfügbar |
| `PlanPlcFbdAppend`, `ApplyPlcFbdAppend`, `PlanPlcSclAppend`, `ApplyPlcSclAppend`, `GetPlcBlockSource` | `PIA-Custom/Server/PlcFbdTools.cs`, `PIA-Custom/Server/PlcSourceTools.cs` | Aufruf vorschauen, nach Freigabe einfügen und zurücklesen. | Eignung für Zielstelle und Instanzform prüfen |
| `CompilePlcSoftware`, `SaveProject` | `PIA-Custom/Server/PlcCompileTool.cs`, Upstream-MCP | Offline übersetzen und nach Zustimmung speichern. | verfügbar |

## Prüffall

- **Ausgangszustand** – Eine Station bearbeitet zwei Bauteile in einem Prozessdurchlauf. Die PLC enthält den Mehrteil-FB und passende Prozessdaten für beide Bauteile.
- **Eingabe** – „Sende die Prozessdaten für beide Bauteile.“
- **Erwartetes Ergebnis** – Die Vorschau wählt `FB_MqttEvaluateProcessMultipleParts` und zeigt die Zuordnung beider Bauteile im Array `Parts`. Sind Datenquelle oder Versandbedingung offen, fragt die Fähigkeit vor der Umsetzung nach.
- **Zusätzlicher Prüffall** – Die Vorschau zeigt für einen Normalteil-Takt, wann die Zeitmessung läuft und wann die gültigen Bauteildaten mit `SaveData` übernommen werden. Für ein unbearbeitetes Durchlaufteil zeigt sie, wie `IgnoreSave` den Versand unterdrückt. Für einen Sonderablauf zeigt sie den dafür belegten `Tag`-Wert.
