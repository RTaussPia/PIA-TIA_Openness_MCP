# Create MQTT runtime call

**Beispiel im Chat** – „Instanziiere den IAS Kommunikationsbaustein im allgemeinen Projektbereich.“

## Prompt

Bereite im geöffneten TIA-Portal-Projekt einen zyklischen Aufruf von `FB_MqttRuntime` vor. Löse die Bezeichnung anhand des [IAS-Bibliothekswissens](../knowledge/PiaIndustrialAppSuiteLibrary.md) auf.

1. **Ziel und Bibliotheksversion bestimmen.** Ermittle die PLC, den aufrufenden Baustein und die Einfügestelle. Prüfe, ob `FB_MqttRuntime` bereits aufgerufen wird und welche Bibliotheksversion in der PLC vorhanden ist. Zeige einen bestehenden Aufruf mit seiner Fundstelle. Kläre vor einem weiteren Aufruf, wofür er benötigt wird. Lies die tatsächliche Schnittstelle über den PIA-MCP und verwende die vorhandene Programmiersprache an der Einfügestelle. Fehlt die benötigte Typversion in der PLC, wähle die Quelle nach den Regeln von [Add library block](AddLibraryBlock.md) und nimm die Übernahme in die Vorschau auf.

2. **Beschaltung ermitteln.** Übernimm vorhandene Projektsignale und prüfe ihre Symbolpfade und Datentypen. Frage bei fehlenden oder mehrdeutigen Zuordnungen gezielt nach.

   | Parameter | Beschaltungsregel |
   | --- | --- |
   | `FirstScan` | Verbinde den Eingang mit dem konfigurierten `FirstScan`-Flag der Ziel-CPU. Der Baustein verwendet das Flag zur Initialisierung. Kläre die Zuordnung, wenn das Flag nicht eindeutig ermittelt werden kann. |
   | `FaultReset` | Verwende das projektspezifische Signal zur Fehlerquittierung. Ermittle es anhand vorhandener Quittieraufrufe im selben Steuerkreis oder PLC-Bereich. |
   | `RuntimeData`, `RuntimeBuffer`, `RuntimeSettings` | Verwende die vordefinierten Strukturen in den globalen DBs des Projekts. Prüfe Typ und Symbolpfad anhand der Projektschnittstelle und vorhandener IAS-Aufrufe. |
   | Array-DB für `RuntimeBuffer` | Wird der Puffer als Array-DB bereitgestellt, prüfe anhand des DB-Quelltexts seinen Elementtyp und seine Grenzen. Verwende für das gesamte Array den vom vorhandenen Aufruf belegten Zugriff, zum Beispiel `"MQTT_RuntimeBuffer"."THIS"`. |
   | `ConError` | Der Ausgang zeigt einen Fehler der MQTT-Verbindung an. Verwende ihn nur für Diagnose oder Anzeige. Prüfe auch bei einer Weiterleitung an bestehende Meldelogik, dass das Signal keine Maschinenfreigabe entzieht und den Maschinenablauf oder die Produktion nicht unterbricht. |

   Ohne vorgesehenen Diagnoseempfänger kann `ConError` am Aufruf offen bleiben. Prüfe trotzdem, ob andere Bausteine das Signal direkt aus dem Instanz-DB lesen. Verfolge gefundene Zugriffe bis zur Diagnose- oder Freigabelogik und weise unvollständige Querverweise aus.

3. **Änderung vorschauen und freigeben lassen.** Zeige PLC, Zielbaustein, Netzwerk, Programmiersprache, Bibliotheksversion, Instanz und vollständige Beschaltung. Zeige den Netzwerktitel, Kommentare zu neuen Deklarationen und die vorgesehene Verwendung von `ConError`. Liste offene oder bewusst leer belegte Eingänge zur manuellen Prüfung auf. Warte auf die ausdrückliche Freigabe der konkreten Vorschau.

4. **Freigegebenen Aufruf erstellen und prüfen.** Setze den Aufruf über den PIA-MCP um, wenn die gewählte Instanzform und Einfügestelle unterstützt werden. Lies Instanz, Beschaltung und Texte zurück. Prüfe den Signalpfad von `ConError` und übersetze die betroffene PLC-Software offline. Melde Fehler, Warnungen und offene Prüfpunkte. Speichere nur nach ausdrücklicher Zustimmung.

## Benötigte Funktionen

| Aufruf | Herkunft / Quellpfad | Zweck und Bedingung | Status |
| --- | --- | --- | --- |
| `GetProjectKnowledge`, `GetProjectStructure`, `CheckLibraryUsage` | `PIA-Custom/Server/` | IAS-Begriffe auflösen, Zielstelle finden sowie Version und vorhandene Aufrufe prüfen. | implementiert |
| `GetPlcTags`, `GetPlcBlockInterface`, `GetPlcCallConnections`, `GetCrossReferences`, `DescribeBlockLogic` | PIA-Custom und registrierte Upstream-MCP-Aufrufe | CPU-Flag, DB-Strukturen, Quittiersignal, Pinbeschaltung und Wirkung von `ConError` prüfen. | verfügbar |
| `PlanProjectLibraryBlock`, `ApplyProjectLibraryBlock` | `PIA-Custom/Server/ProjectLibraryBlockTool.cs` | Versionierte PLC-Bausteine, UDTs und DB-Kopiervorlagen aus der gewählten Bibliothek vorschauen, nach Freigabe übernehmen und zurücklesen. | implementiert |
| `PlanPlcFbdAppend`, `ApplyPlcFbdAppend`, `PlanPlcSclAppend`, `ApplyPlcSclAppend`, `GetPlcBlockSource` | `PIA-Custom/Server/PlcFbdTools.cs`, `PIA-Custom/Server/PlcSourceTools.cs` | Aufruf und Deklarationen vorschauen, nach Freigabe einfügen und zurücklesen. | Eignung für Zielstelle und Instanzform prüfen |
| `CompilePlcSoftware`, `SaveProject` | `PIA-Custom/Server/PlcCompileTool.cs`, Upstream-MCP | Offline übersetzen und nach Zustimmung speichern. | verfügbar |

## Prüffall

- **Ausgangszustand** – Die ausgewählte PLC enthält die bestätigte Version von `FB_MqttRuntime`, ein konfiguriertes `FirstScan`-Flag, ein Quittiersignal und die globalen IAS-Runtime-DBs.
- **Eingabe** – „Instanziiere den IAS Kommunikationsbaustein im allgemeinen Projektbereich.“
- **Erwartetes Ergebnis** – Die Vorschau zeigt die Instanz und alle geprüften Symbolpfade. `ConError` bleibt auf Diagnose oder Anzeige beschränkt. Nach Freigabe stimmen der zurückgelesene Aufruf und seine Beschaltung mit der Vorschau überein. Die Offline-Übersetzung meldet Fehler und Warnungen.
- **Zusätzlicher Prüffall** – Führt eine vorhandene Meldelogik bei `ConError` zum Entzug einer Maschinenfreigabe, wird diese Beschaltung verworfen und eine reine Diagnosezuordnung vorgeschlagen.
