# Copy PLC stations and objects

**Beispiele im Chat**

- „Kopiere die Station XY.“
- „Dupliziere den FB XY und benenne alle auf den Namen ZZ um.“
- „Kopiere den Datenbaustein XY mit seinen Strukturen und UDTs als ZZ.“
- „Kopiere die GRAPH-Schrittkette XY.“

## Prompt

Kopiere im geöffneten TIA-Portal-Projekt eine Station oder ausgewählte PLC-Objekte. Ermittle Quelle, Ziel-PLC, Zielordner und neuen Namen. Schlage bei fehlenden Angaben passende Werte anhand der Projektstruktur und des Namensschemas vor.

1. **Kopierumfang bestimmen.** Kläre bei mehrdeutigen Aufträgen, welche Objekte und Abhängigkeiten zur Kopie gehören.

   | Quelle | Was zu prüfen ist |
   | --- | --- |
   | Station | Erfasse den Ordner mit Unterordnern, Bausteinen und Instanz-DBs. Prüfe die zyklische Einbindung und die Verknüpfungen mit Nachbarstationen, gemeinsam genutzten Ressourcen und Hardware. |
   | FB | Ermittle die zugehörigen Instanz-DBs. Kläre, welche davon mitkopiert werden und ob ein neuer Aufruf gewünscht ist. |
   | DB | Erfasse Deklarationen, verschachtelte Strukturen, Arraygrenzen, Startwerte und referenzierte UDTs. Kläre, ob der gesamte DB oder ausgewählte Strukturen gemeint sind. Unterscheide bei einem Instanz-DB auch den zugehörigen FB. |
   | UDT | Erfasse die vollständige Typstruktur und weitere referenzierte UDTs. Kläre anhand ihrer Verwendung, welche Typen mitkopiert und welche wiederverwendet werden. |
   | GRAPH | Kläre, ob der gesamte GRAPH-FB oder eine ausgewählte Schrittkette gemeint ist. Erfasse die Initialschritte, Aktionen, Transitionen, Zweige und Sprünge sowie die dafür benötigten Operanden und Instanzen. |

2. **Namen und Referenzen planen.** Verwende den neuen Namen für das Hauptobjekt und leite eindeutige Namen für mitkopierte Objekte ab, zum Beispiel `XY_IDB` zu `ZZ_IDB`. Übernimm lokale Variablennamen, Strukturmember, Zylinderbezeichnungen und GRAPH-Schrittnamen entsprechend der Vorlage, soweit der Benutzer keine Änderungen vorgibt. Stelle symbolische Verweise zwischen mitkopierten Objekten auf die neuen Ziele um. Zeige externe Verknüpfungen und kläre ihre Zuordnung.

3. **Vorschau freigeben lassen.** Zeige Quell- und Zielpfade, Namenszuordnungen, mitkopierte Abhängigkeiten, externe Verknüpfungen und vorgesehene Aufrufstellen. Melde Namenskonflikte und Objekte, für die der MCP keinen geprüften Kopierweg hat. Warte auf die ausdrückliche Freigabe der konkreten Vorschau.

4. **Kopie erstellen und prüfen.** Übernimm den freigegebenen Plan in der benötigten Abhängigkeitsreihenfolge im gespeicherten Offlineprojekt. Prüfe die kopierten Objekte, Strukturen, Referenzen und Aufrufstellen beim Rücklesen. Setze bei Import- oder Rücklesefehlern die Änderungen des Auftrags zurück. Übersetze die betroffene PLC-Software offline und melde Fehler und Warnungen. Speichere nur nach ausdrücklicher Zustimmung.

## Benötigte Funktionen

| Aufruf | Herkunft | Zweck und Bedingung | Status |
| --- | --- | --- | --- |
| `GetProjectStructure`, `GetCrossReferences`, `GetPlcBlockInterface`, `GetPlcGraph`, `GetPlcTags` | PIA-Custom und Upstream-MCP | Quellobjekte, Strukturen, Schrittketten und Abhängigkeiten ermitteln. | verfügbar |
| PlanPlcCopy, ApplyPlcCopy | PIA-Custom/Server/PlcCopyTool.cs | Kopien in TIA Portal V21 mit Namens- und Referenzzuordnung vorschauen, nach Freigabe offline übernehmen und zurücklesen. | implementiert |
| `CompilePlcSoftware`, `SaveProject` | PIA-Custom und Upstream-MCP | Offline übersetzen und nach Zustimmung speichern. | verfügbar |

## Prüffälle

- **Station** – Die Vorschau zeigt neue Stationspräfixe, die Zylinderbezeichnungen der Vorlage und die externen Verknüpfungen.
- **FB** – Nach der Kopie von `XY` nach `ZZ` ist der mitkopierte `ZZ_IDB` dem kopierten FB zugeordnet.
- **DB und UDT** – Die Vorschau zeigt verschachtelte Strukturen und Typabhängigkeiten. Der Rücklesevergleich prüft Struktur, Startwerte und die Zuordnung zum ausgewählten Typ.
- **GRAPH** – Die Kopie enthält die ausgewählten Schritte und ihre Verbindungen. Verweise auf mitkopierte Operanden zeigen auf die neuen Ziele.
