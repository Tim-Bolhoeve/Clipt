# Clipt — instructies voor Claude Code

Clipt is een lichte clip-tool voor Windows (à la ShadowPlay): Alt+Z slaat de laatste 60 s op, daarna knippen/bijsnijden/exporteren. C# / .NET 11, WPF, twee processen (`Clipt.Recorder.exe` altijd aan, `Clipt.exe` editor/bibliotheek).

## Lees eerst
- **`PLAN.md`** — architectuur, beslissingen, status per fase. Werk dit bij als je iets bouwt of besluit.
- **`BRAND.md`** — huisstijl. Bron van waarheid voor álle UI: kleuren, letters, componenten, logo, schrijfstijl. Bij elke UI-wijziging volgen.

## Huisstijl in het kort
- Logo-bestanden, lettertypes en generator staan in `assets/brand/`. Gebruik alleen deze bestanden; het oude icoon (`assets/clipt.ico`, `clipt.png`, `splash.png`, `make_icon.py`) is vervangen.
- Donker + licht thema (standaard: zoals Windows; zie `BRAND.md` §3b). Ink-tinten als achtergrond, **Volt** `#D4FF3A` = hoofdaccent, **Flare** `#FF4F7B` = opnemen/knippen/verwijderen/fout.
- Tekst op Volt of Flare is altijd donker (`#110E1C`), nooit wit.
- Geen hardcoded kleuren in code: altijd de brushes uit `Theme.xaml`.
- UI standaard Engels, Nederlands als keuze: elke tekst als `T("English", "Nederlands")` (`Clipt.Core/Lang.cs`). Kort, je/you, knoppen zijn werkwoorden.

## Openstaand
- Huisstijl ingevoerd (2026-12-13). Kan niet in WPF: letterspatiëring +8% voor H2 (TextBlock kent geen letter-spacing). Nog niet gedaan: de "clip opgeslagen"-puls (§5).

## Bouwen
- Lokaal draaien: `dev-run.cmd`. Release: `.\release.ps1 <versie> -Notes "..."`.
- Na UI-werk: screenshot maken van bibliotheek, editor en instellingen en controleren tegen `BRAND.md`.
