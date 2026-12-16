# TuxFan

Lüfter-, Leistungs- und GPU-Steuerung für Uniwill/TongFang-basierte TUXEDO-Laptops unter Windows
(getestet: InfinityBook Pro Gen7 MK1, SKU IBP1XI07MK1, Board PHxARX1_PHxAQF1).

## Funktionen
- Anzeige: CPU-Temperatur (mit Spitzenwert), CPU-Leistungsaufnahme (Paket, W) und System-Verbrauch im Akkubetrieb,
  beide Lüfter, Zustand der NVIDIA-GPU, Verlauf der letzten 10 Minuten (Fadenkreuz mit Werten unter der Maus),
  Tray-Icon mit der Temperatur
- Lüfter: **Automatik** (EC regelt), **Fest** (0–100 %), **Kurve** = eigene Lookup-Tabelle Temperatur → %,
  grafisch editierbar (Punkte ziehen, Doppelklick = neuer Punkt, Rechtsklick = löschen, Vorlagen Leise/Ausgewogen/Leistung),
  aktueller Arbeitspunkt live in der Kurve
- Sicherheit: ab einer einstellbaren CPU-Temperatur (Standard 95 °C) laufen die Lüfter in den manuellen Modi auf 100 %
- Leistung: EC-Leistungsprofil (Sparsam 0xA0 / Ausgewogen 0x00 / Leistung 0x10 in `0x0751`) und
  **CPU-Leistungslimit in Watt** (5–64 W, PL1 = PL2 über Intel RAPL, braucht den PawnIO-Treiber)
- NVIDIA-GPU aus- / einschalten (Gerät deaktivieren / aktivieren über `pnputil`); der Zustand
  (aktiv / schläft / aus) wird aus PnP gelesen, ohne die GPU aufzuwecken
- Beim Beenden, Abmelden, Herunterfahren oder Absturz: Lüfter zurück an den EC (Originaltabelle), Profil und
  Leistungslimit zurück auf die Werte vor dem Start
- Kommandozeile: `TuxFan status | auto | set PCT | dump [FROM TO] | bench | rapl | pltest W [--out DATEI]`
  (`pltest W`: 40 s Volllast, Limit W für 8 s, dann Original zurück)

## Wie es funktioniert
Zugriff auf das EC-RAM über die WMI-Methode des Herstellers (`AcpiTest_MULong.GetSetULong`, GUID
`ABBC0F6F-8EA1-11D1-00A0-C90629100000`, Methoden-ID 4) – direkt über `WmiExecuteMethodW` (advapi32, ~70 ms pro Aufruf),
sonst über den WMI-Dienst (~150 ms). Ein Lesezugriff liefert `addr` und `addr + 1`. Alle Zugriffe laufen unter dem
systemweiten Mutex `Global\TuxFan.EC` (gleichzeitige Aufrufe zweier Prozesse verfälschen Daten).
Register wie in TUXEDOs Linux-Treiber (tuxedo-drivers):

| Register | Bedeutung |
|---|---|
| `0x043E` | CPU-Temperatur (°C) |
| `0x1804` / `0x1809` | Ist-Drehzahl Lüfter 1 / 2 (0–200 = 0–100 %, 1 = aus) |
| `0x0751` | Leistungsprofil (Bits 0xA0 / 0x10) |
| `0x078E` Bit 6 | Gerät hat „Universal EC fan control“ |
| `0x07C5` Bit 7, `0x07C6` Bit 2 | eigene Lüftertabelle aktiv |
| `0x0F00..0x0F5F` | Lüftertabelle (CPU/GPU: Endtemp., Starttemp., Drehzahl je 16 Zeilen) |

Manuell = Tabellenzeile 0 deckt alle Temperaturen mit fester Drehzahl ab. Vor dem ersten Umschalten wird die
Originaltabelle nach `%APPDATA%\TuxFan\ec-fan-table-backup.txt` gesichert und bei „Automatik“ zurückgeschrieben.

**Watt-Limit über die CPU, nicht über den EC:** Die TDP-Register `0x0783`/`0x0784` des EC (laut tuxedo-drivers PL1/PL2)
lassen sich schreiben, wirken unter Windows aber nicht; `PROCFREQMAX` (Takt-Limit im Energieplan) wirkte ebenfalls nicht.
TuxFan schreibt daher direkt `MSR_PKG_POWER_LIMIT` (0x610) der CPU und misst die Leistung über die RAPL-Energiezähler
(0x611 Paket, 0x639 Kerne). Der MSR-Zugriff läuft über den signierten Treiber [PawnIO](https://pawnio.eu) (wird z. B. mit
FanControl / LibreHardwareMonitor installiert) und dessen Modul `IntelMSR` (`Resources\IntelMSR.bin`, aus
LibreHardwareMonitorLib). Gemessen auf dem i7-12700H: 5-W-Limit unter Volllast → Paket 4,9–5,0 W. Setzt Intel IPF/DTT
einen eigenen Wert zurück, schreibt TuxFan das Limit sofort neu.
Der System-Verbrauch kommt aus `root\WMI BatteryStatus.DischargeRate` und ist nur im Akkubetrieb verfügbar.

## Bauen
```powershell
dotnet publish -c Release -o publish
```
Ergebnis: `publish\TuxFan.exe` (braucht die .NET 8 Desktop Runtime, startet mit Adminrechten / UAC).

## Hinweise
- Nur eine Instanz; nicht gleichzeitig mit dem TUXEDO Control Center oder anderer Lüftersoftware verwenden.
- Einstellungen: `%APPDATA%\TuxFan\settings.json`.
