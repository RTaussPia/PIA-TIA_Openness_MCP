# Create IAS runtime data blocks

**Beispiele im Chat** – „Lege die IAS DBs an.“ oder im IAS-Kontext „Lege die allgemeinen Bausteine an.“

## Prompt

Prüfe beim Hinzufügen eines IAS-Bausteins mit `RuntimeData`, `RuntimeBuffer` oder `RuntimeSettings` automatisch, ob die Ziel-CPU bereits passende globale Runtime-DBs verwendet. Die DBs gelten für die gesamte CPU.

Fehlen benötigte DBs, nimm ihre Bereitstellung nach den folgenden Schritten in denselben IAS-Auftrag auf. Schlage anhand der Projektstruktur einen allgemeinen Ablageordner vor, frage nach dem Zielordner und zeige die benötigten DBs und UDTs zusammen mit dem IAS-Aufruf zur Freigabe.

1. **Bestand prüfen.** Lies die Schnittstelle der vorgesehenen IAS-Bausteine. Prüfe vorhandene IAS-Aufrufe derselben CPU sowie die Deklarationen der DBs und der zugehörigen Bibliotheks-UDTs. Verwende vorhandene DBs weiter, wenn ihre Zuordnung und ihre Datentypen eindeutig passen. Melde widersprüchliche Zuordnungen und Namenskonflikte.

2. **Kopiervorlagen bestimmen.** Sind weder passende DB-Referenzen noch die dafür benötigten Bibliotheks-UDTs in der Ziel-CPU vorhanden, ermittle die drei DB-Kopiervorlagen in der maßgeblichen IAS-Bibliothek. Prüfe, welche UDTs beim Kopieren mitkommen und welche separat bereitgestellt werden müssen. Sind einzelne DBs oder UDTs bereits vorhanden, zeige den Bestand und kläre, welche Objekte noch ergänzt werden sollen.

   | Eingang | Erwartete Kopiervorlage | Prüfung |
   | --- | --- | --- |
   | `RuntimeData` | `MQTT_RuntimeData` | Prüfe den DB-Typ gegen die Schnittstelle des IAS-Bausteins. |
   | `RuntimeBuffer` | `MQTT_RuntimeBuffer` | Prüfe Elementtyp und Grenzen des Array-DBs. Ermittle den Symbolpfad für das gesamte Array, etwa `"MQTT_RuntimeBuffer"."THIS"`. |
   | `RuntimeSettings` | `MQTT_RuntimeSettings` | Prüfe den DB-Typ gegen die Schnittstelle des IAS-Bausteins. |

3. **Ablage vorschlagen und freigeben lassen.** Ermittle passende vorhandene Ordner anhand der Projektstruktur. Schlage einen CPU-weiten Ordner für IAS-Kommunikation oder einen anderen allgemeinen Programmbausteinordner vor. Zeige die vollständigen Zielpfade und frage, wo die DBs angelegt werden sollen. Zeige anschließend die Kopiervorlagen, DB-Namen und benötigten UDTs in der konkreten Vorschau. Warte auf die ausdrückliche Freigabe.

4. **DBs übernehmen und prüfen.** Übernimm die freigegebenen Kopiervorlagen über den PIA-MCP im Offlineprojekt. Halte bei Konflikten an. Lies die angelegten DBs, ihre Typen und die für IAS zu verwendenden Symbolpfade zurück. Übersetze die betroffene PLC-Software offline und melde die Ergebnisse. Speichere nur nach ausdrücklicher Zustimmung. Fehlt ein erforderlicher MCP-Aufruf, benenne die Lücke und frage nach Freigabe für eine Erweiterung.

## Benötigte Funktionen

| Aufruf | Herkunft / Quellpfad | Zweck und Bedingung | Status |
| --- | --- | --- | --- |
| `GetProjectStructure`, `CheckLibraryUsage` | `PIA-Custom/Server/ProjectStructureTool.cs`, `PIA-Custom/Server/LibraryUsageTool.cs` | Ziel-CPU, mögliche Ablageordner sowie Kopiervorlagen und Typen ermitteln. | verfügbar |
| `GetPlcBlockInterface`, `GetPlcBlockSource`, `GetPlcCallConnections` | `PIA-Custom/Server/PlcInspectionTools.cs`, `PIA-Custom/Server/PlcSourceTools.cs` | Vorhandene Beschaltungen, DB-Typen und Array-Deklarationen prüfen und zurücklesen. | verfügbar |
| `PlanProjectLibraryBlock`, `ApplyProjectLibraryBlock` | `PIA-Custom/Server/ProjectLibraryBlockTool.cs` | Versionierte PLC-Bausteine, UDTs und DB-Kopiervorlagen aus der gewählten Bibliothek vorschauen, nach Freigabe übernehmen und zurücklesen. | implementiert |
| `CompilePlcSoftware`, `SaveProject` | `PIA-Custom/Server/PlcCompileTool.cs`, Upstream-MCP | Offline übersetzen und nach Zustimmung speichern. | verfügbar |

## Prüffall

- **Ausgangszustand** – In der Ziel-CPU fehlen die Runtime-DBs und ihre UDTs. In der IAS-Bibliothek sind die passenden Kopiervorlagen vorhanden.
- **Eingabe** – „Lege die gemeinsamen IAS-Runtime-DBs für diese CPU an.“
- **Erwartetes Ergebnis** – Die Vorschau zeigt die drei DBs, ihre Abhängigkeiten und einen CPU-weiten Ablagevorschlag. Nach Ordnerwahl und Freigabe werden die DBs übernommen und ihre Symbolpfade geprüft.
- **Zusätzlicher Prüffall** – Sind passende DBs bereits vorhanden, zeigt die Fähigkeit deren Symbolpfade zur Wiederverwendung.
- **Prüffall beim Einfügen eines IAS-Bausteins** – Der Benutzer fordert nur den IAS-Aufruf an. Die Fähigkeit erkennt die fehlenden Runtime-DBs, schlägt einen CPU-weiten Ablageordner vor und nimmt die fehlenden DBs in die gemeinsame Änderungsvorschau auf.
