<img src="assets/brand/clipt-128.png" width="96" alt="Clipt-logo">

# Clipt

**Clip het.**

Clips maken van je game of bureaublad, zoals ShadowPlay: druk op **Alt+Z** en de laatste 60 seconden (beeld + geluid) staan als clip op je pc. Daarna knippen, bijsnijden, geluid per spoor regelen en exporteren — origineel of als **10 MB-versie** voor Discord.

## Installeren

1. Download **`Clipt-win-Setup.exe`** bij de [nieuwste release](https://github.com/Tim-Bolhoeve/Clipt/releases/latest).
2. Start het bestand. Windows kan waarschuwen ("Windows heeft uw pc beschermd") omdat Clipt niet ondertekend is: klik **Meer info → Toch uitvoeren**.
3. Clipt installeert zich (zonder beheerdersrechten) en opent. Het Clipt-icoon staat in het systeemvak (rechtsonder, eventueel onder het pijltje ^).

Clipt start voortaan met Windows mee (uit te zetten in Instellingen) en werkt zichzelf bij: als je Clipt opent en er is een nieuwe versie, krijg je een melding met **Update** of **Later**.

**Verwijderen:** Instellingen → Over Clipt → **Clipt verwijderen**, of `Uninstall.exe` in de installatiemap (`%LOCALAPPDATA%\Clipt\current`), of via Windows-instellingen → Apps. Je clips blijven staan.

## Gebruiken

- **Alt+Z** — clip opslaan (laatste 60 s; instelbaar). Klik op de melding om hem te bewerken.
- **Dubbelklik op de rode stip** — Clipt openen: je clips, de editor en de instellingen.
- Clips staan in `C:\Clipt\clips\<game>`.
- Editor: spatie = afspelen, `I`/`O` = begin/einde, `S` = knippen, `Del` = stuk eruit, `C` = bijsnijden, `Ctrl+Z` = ongedaan maken.
- Exporteren vraagt waar het bestand moet komen en zet het meteen op je klembord (plakken in Discord met Ctrl+V).

## Goed om te weten

- Werkt met NVIDIA- en AMD-videokaarten (hardware-encoder), Windows 10 en 11.
- Beveiligde video (Netflix, Prime Video, Disney+ …) wordt zwart opgenomen; dat is bewust.
- Discord-gesprekken komen in een apart audiospoor, zodat je ze in de editor harder, zachter of uit kunt zetten.

---

Voor ontwikkeling: zie `PLAN.md`. Bouwen en lokaal draaien met `dev-run.cmd`; een release maken met `.\release.ps1 <versie> -Notes "..."`.
Clipt bevat [FFmpeg](https://ffmpeg.org) (GPL v3, build van gyan.dev).
