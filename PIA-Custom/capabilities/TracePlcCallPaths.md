# Trace PLC call paths

**Beispiele im Chat** – „Wer ruft `FB_Conveyor` direkt oder indirekt auf?“ · „Über welche Bausteine erreicht `OB1` die Funktion `FC_CheckPart`?“

## Prompt

Ermittle die PLC und den vollständigen Pfad des Startbausteins. Frage bei mehreren Treffern nach dem gemeinten Baustein. Wähle aus dem Auftrag die Suchrichtung. Verwende `callers` für die Suche nach Aufrufern und `callees` für die Suche nach aufgerufenen Bausteinen. Gib einen konkreten Zielbaustein oder Zielordner als Abbruchpunkt an, wenn sich der Auftrag darauf bezieht.

Zeige belegte Pfade in Aufrufrichtung vom Aufrufer bis zum aufgerufenen Baustein. Nenne die Zwischenbausteine und die verfügbaren Fundstellen. Führe reine Instanzdeklarationen separat auf. Kennzeichne unaufgelöste Referenzen und erreichte Suchgrenzen als unvollständig. Ordne die Pfade anhand der Projektstruktur ein, wenn der Auftrag eine Zuordnung zu Stationen, Modulen oder anderen Projektbereichen verlangt.

## Benötigte Funktionen

| Aufruf | Herkunft / Quellpfad | Zweck und Bedingung | Status |
| --- | --- | --- | --- |
| `GetProjectStructure` | `PIA-Custom/Server/ProjectStructureTool.cs` | PLC sowie Start- und Zielpfade ermitteln, soweit sie noch fehlen. | implementiert |
| `GetPlcCallPaths` | `PIA-Custom/Server/PlcCallPathsTool.cs` | Aufrufpfade in der gewählten Richtung ermitteln. Die Suchtiefe und optionale Zielbausteine oder Zielordner begrenzen die Prüfung. | implementiert |
| `GetExport` | Upstream-MCP, im PIA-Custom-Server registriert | Bei paginierten Ergebnissen alle relevanten Seiten lesen. | registriert |

## Prüffall

- **Ausgangszustand** – `OB1` ruft `FB_Line` auf. `FB_Line` ruft `FC_CheckPart` auf.
- **Erwartetes Ergebnis** – Die Vorwärtssuche ab `OB1` und die Rückwärtssuche ab `FC_CheckPart` finden dieselbe Kette `OB1 → FB_Line → FC_CheckPart`. Mit `FB_Line` als Ziel endet die Vorwärtssuche dort. Eine reine Instanzdeklaration erscheint separat. Nicht auflösbare Verweise bleiben offen.
