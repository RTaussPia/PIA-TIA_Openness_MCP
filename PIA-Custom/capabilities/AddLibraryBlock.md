# Add library block

**Beispiel im Chat** – „Füge `FC_MqttSendLog` aus der Projektbibliothek in den PLC-Ordner `Features/Logging` ein.“

**Beispiel im Chat** – „Füge `FB_MqttRuntime` aus der IAS-Bibliothek ein.“

## Prompt

Ermittle die Ziel-PLC, den Bibliothekseintrag und den Zielordner. Verwende die im Auftrag genannte Bibliothek. Fehlt die Angabe und ist der Eintrag sowohl in der Projektbibliothek als auch in einer geöffneten globalen Bibliothek verfügbar, zeige die passenden Quellen mit Eintragspfad und verfügbaren Versionen zur Auswahl. Warte auf die Entscheidung. Verwende bei genau einer passenden Quelle diese direkt für die Vorschau. Frage bei mehreren passenden globalen Bibliotheken ebenfalls nach.

Zeige in der Vorschau die gewählte Quelle, den Zielpfad und die benötigten Abhängigkeiten. Zeige bei versionierten Typen die Typ-ID und Versions-ID. Zeige bei Kopiervorlagen die zu übernehmenden Objekte. Melde fehlende Abhängigkeiten und Konflikte. Übernimm die freigegebene Vorschau im gespeicherten Offlineprojekt und prüfe das Ergebnis durch Rücklesen. Übersetze bei Bedarf offline und speichere nur nach Zustimmung.

Übernimm bei einer globalen Quelle die freigegebenen Bibliothekseinträge zuerst in die Projektbibliothek. Erzeuge die PLC-Objekte anschließend aus diesen Einträgen.

## Benötigte Funktionen

| Aufruf | Herkunft / Quellpfad | Zweck und Bedingung | Status |
| --- | --- | --- | --- |
| `CheckLibraryUsage`, `GetProjectStructure` | `PIA-Custom/Server/LibraryUsageTool.cs`, `PIA-Custom/Server/ProjectStructureTool.cs` | Typ und Versions-ID sowie den bestehenden PLC-Zielordner bestimmen. | implementiert |
| `PlanProjectLibraryBlock`, `ApplyProjectLibraryBlock` | `PIA-Custom/Server/ProjectLibraryBlockTool.cs` | Versionierte PLC-Bausteine, UDTs und DB-Kopiervorlagen aus der gewählten Bibliothek vorschauen, nach Freigabe übernehmen und zurücklesen. | implementiert |
| `CompilePlcSoftware`, `SaveProject` | `PIA-Custom/Server/PlcCompileTool.cs`, Upstream-MCP | Bei Bedarf offline übersetzen und nur nach Zustimmung speichern. | registriert |

## Prüffall

- **Ausgangszustand** – Der Bibliothekstyp ist freigegeben. Der PLC-Zielordner und die benötigten Abhängigkeiten sind vorhanden. Der Zielbaustein fehlt.
- **Eingabe** – Wähle PLC, Bibliothekspfad, Versions-ID und Zielordner und bestätige die Vorschau.
- **Erwartetes Ergebnis** – Am Zielpfad liegt ein Baustein mit der bestätigten Typ-ID und Versions-ID. Ein bereits vorhandener gleichnamiger Baustein oder eine abweichende installierte Version führt zum Halt.
