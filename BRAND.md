# Clipt — huisstijl-draaiboek

> Voor Claude Code: dit bestand is de bron van waarheid voor hoe Clipt eruitziet. Volg het bij elke UI-wijziging. De oude stijl (grijs thema, rode stip `#E5484D`, hoekjes-icoon, "● Clipt") vervalt volledig.

## 1. Het idee

Clipt pakt een stuk uit de tijd die net voorbij is. Het merk vertelt precies dat:

- **Het logo** is een ring (de klok / de buffer van 60 seconden) waar een stuk uit is geknipt. De ring vormt tegelijk een **C**. Het losgeknipte stuk is 10 van de 60 seconden (12 tot 2 uur) en springt naar buiten.
- **Volt** (fel limegroen) = de tijd, de buffer, alles wat "klaar en goed" is. Hoofdaccent.
- **Flare** (koraalroze) = het moment, de clip, de knip, opnemen. Spaarzaam gebruiken: het moet opvallen.
- **Ink** (diep violet-zwart) = alles daaromheen. Donker is het hart van het merk; sinds 0.5.3 is er ook een lichte variant (zie §3b) die standaard de Windows-instelling volgt.

Toon: snel, speels, voor vrienden. Geen zakelijke taal, geen uitroeptekens-spam. Nederlands, je/jij, kort.

## 2. Logo-bestanden (`assets/brand/`)

| Bestand | Gebruik |
|---|---|
| `clipt-icon.svg` | Master van het app-icoon (tegel + mark). Vector, bron voor alles. |
| `clipt.ico` | Exe's, venster, taakbalk, tray, installer (16–256 px, alle formaten erin). |
| `clipt-<n>.png` | Losse PNG's 16–1024 px (release-pagina, README, Setup-splash). |
| `clipt-glyph.svg` / `clipt-glyph-<n>.png` | Alleen de mark, zonder tegel. Voor in de app (zijbalk, lege staten, splash). Alleen op Ink-achtergrond. |
| `clipt-mono.svg` | Eenkleurige mark (`fill="currentColor"`). Voor plekken met één kleur (bv. watermerk). |
| `splash.png` | Splash van de installer (256 px). |
| `fonts/` | Space Grotesk SemiBold + Bold en de licentie (zie §4). |
| `make_icon.py` | Genereert alles opnieuw: `python assets/brand/make_icon.py assets/brand` (vereist `cairocffi` en `pillow`). Pas de geometrie alleen hier aan. |

Regels voor het logo:
- Niet draaien, spiegelen, uitrekken of hertekenen. Het losse stuk staat altijd rechtsboven.
- Kleuren nooit omwisselen (ring = Volt, stuk = Flare). Uitzondering: `clipt-mono.svg`.
- De mark staat nooit op een lichte of drukke achtergrond; dan de versie mét tegel gebruiken.
- Vrije ruimte rondom: minstens ¼ van de breedte van de mark.
- Minimale grootte: 16 px met tegel, 20 px zonder tegel.
- Geen gloed, schaduw of 3D-effecten toevoegen.

**Woordmerk:** mark (glyph) + het woord `Clipt` rechts ervan, in de titelletter (zie §4), Bold, kleur Mist. Standaardmaat: mark 22 px naast tekst 20 px, 8 px tussenruimte, verticaal gecentreerd (bij andere maten dezelfde verhouding aanhouden). Het woord altijd met hoofdletter C en verder kleine letters; nooit "CLIPT" of "clipt" in de UI.

## 3. Kleuren

### Kernpalet

| Token | Hex | Rol |
|---|---|---|
| `Ink950` | `#110E1C` | Achtergrond venster |
| `Ink900` | `#18142A` | Zijbalk, panelen |
| `Ink800` | `#221C3A` | Kaarten, knoppen, invoervelden, actieve nav |
| `Ink700` | `#2F2850` | Randen, scheidingslijnen, tijdlijn-raster |
| `Ink600` | `#433A6B` | Hover-rand, inactieve schakelaar |
| `Mist` | `#F2F0FA` | Hoofdtekst |
| `Dim` | `#A39DBA` | Secundaire tekst, labels, metadata |
| `Faint` | `#6E6888` | Alleen uitgeschakelde tekst / placeholders (contrast 3,6:1 — nooit voor belangrijke info) |
| `Volt` | `#D4FF3A` | Hoofdaccent |
| `VoltHover` | `#E1FF6B` | Hover van Volt |
| `Flare` | `#FF4F7B` | Opnemen, knippen, verwijderen, waarschuwingen |
| `FlareHover` | `#FF6E92` | Hover van Flare |
| `Tide` | `#5CE1E6` | Alleen voor audio: golfvormen/niveaus in de editor |

### Gebruik

- **Tekst op Volt en op Flare is altijd `Ink950`**, nooit wit (wit op Flare haalt maar 3,1:1). Volt-knop = Volt-achtergrond + Ink950-tekst, SemiBold.
- Volt: primaire knop (één per scherm, bv. "Exporteer 20 MB"), actieve schakelaars, geselecteerd stuk in de tijdlijn, focusrand, voortgangsbalken, logo-accent "Clipt" in de zijbalk mag Mist blijven.
- Flare: de opname-indicator, de knip-actie (`S`), weggeknipte stukken in de tijdlijn (gearceerd Flare op 35% dekking), "Verwijderen" (als rand/tekst, alleen bij bevestigen als vlak), schijfruimte boven de limiet, foutmeldingen.
- Nooit Volt en Flare als twee grote vlakken naast elkaar; ze werken als accenten op Ink.
- Afspeelkop in de tijdlijn: Mist, 2 px.
- Getoetste contrasten (WCAG): Mist/Ink950 16,9 · Dim/Ink950 7,3 · Dim/Ink800 6,3 · Volt/Ink950 16,5 · Flare/Ink950 6,0.

### 3b. Lichte variant (sinds 0.5.3)

Keuze in Instellingen → Uiterlijk: **Zoals Windows** (standaard), Donker of Licht. De tokens houden hun rol: Ink = vlakken (950 = venster), Mist = hoofdtekst.

| Token | Donker | Licht |
|---|---|---|
| `Ink950` (venster) | `#110E1C` | `#F4F2FA` |
| `Ink900` (zijbalk, panelen) | `#18142A` | `#FFFFFF` |
| `Ink800` (knoppen, velden) | `#221C3A` | `#ECE9F6` |
| `Ink700` (lijnen) | `#2F2850` | `#DCD7EB` |
| `Ink600` (hover-rand) | `#433A6B` | `#C3BCD9` |
| `Mist` (tekst) | `#F2F0FA` | `#18142A` |
| `Dim` | `#A39DBA` | `#5C5677` |
| `Faint` | `#6E6888` | `#8C86A3` |
| `Volt` (vlak primaire knop) | `#D4FF3A` | `#D4FF3A` |
| `AccentStroke` (Volt als lijn/tekst) | `#D4FF3A` | `#5B7800` |
| `Flare` | `#FF4F7B` | `#C81E55` |
| `OnFlare` (tekst op Flare-vlak) | `#110E1C` | `#FFFFFF` |
| `Tide` | `#5CE1E6` | `#0A8F9B` |

- Volt blijft het vlak van de primaire knop en de schakelaar (met Ink950-tekst `#110E1C`). Als lijn of tekst (focusrand, zijbalkstreep, tijdlijnselectie, actieve knop, favoriet) altijd `AccentStroke`: Volt haalt op wit geen contrast.
- Logo in licht: de versie **mét tegel** (`clipt-<n>.png`), nooit de losse glyph.
- Code: palet in `Palette.Dark.xaml` / `Palette.Light.xaml`, stijlen in `Theme.xaml`; wisselen herstart het venster.

### WPF (`src/Clipt/Theme.xaml`)

Vervang de bestaande kleuren. Houd de oude sleutelnamen (zodat bestaande code blijft werken) en voeg de nieuwe toe:

```xml
<!-- Clipt huisstijl — zie BRAND.md -->
<Color x:Key="C.Ink950">#110E1C</Color>
<Color x:Key="C.Ink900">#18142A</Color>
<Color x:Key="C.Ink800">#221C3A</Color>
<Color x:Key="C.Ink700">#2F2850</Color>
<Color x:Key="C.Ink600">#433A6B</Color>
<Color x:Key="C.Mist">#F2F0FA</Color>
<Color x:Key="C.Dim">#A39DBA</Color>
<Color x:Key="C.Faint">#6E6888</Color>
<Color x:Key="C.Volt">#D4FF3A</Color>
<Color x:Key="C.VoltHover">#E1FF6B</Color>
<Color x:Key="C.Flare">#FF4F7B</Color>
<Color x:Key="C.FlareHover">#FF6E92</Color>
<Color x:Key="C.Tide">#5CE1E6</Color>

<SolidColorBrush x:Key="Bg"          Color="{StaticResource C.Ink950}" />
<SolidColorBrush x:Key="Panel"       Color="{StaticResource C.Ink900}" />
<SolidColorBrush x:Key="Panel2"      Color="{StaticResource C.Ink800}" />
<SolidColorBrush x:Key="Line"        Color="{StaticResource C.Ink700}" />
<SolidColorBrush x:Key="LineHover"   Color="{StaticResource C.Ink600}" />
<SolidColorBrush x:Key="Text"        Color="{StaticResource C.Mist}" />
<SolidColorBrush x:Key="Dim"         Color="{StaticResource C.Dim}" />
<SolidColorBrush x:Key="Faint"       Color="{StaticResource C.Faint}" />
<SolidColorBrush x:Key="Accent"      Color="{StaticResource C.Volt}" />
<SolidColorBrush x:Key="AccentHover" Color="{StaticResource C.VoltHover}" />
<SolidColorBrush x:Key="OnAccent"    Color="{StaticResource C.Ink950}" />
<SolidColorBrush x:Key="Flare"       Color="{StaticResource C.Flare}" />
<SolidColorBrush x:Key="FlareHover"  Color="{StaticResource C.FlareHover}" />
<SolidColorBrush x:Key="Tide"        Color="{StaticResource C.Tide}" />
```

Let op: `Accent` was rood en is nu Volt. Loop alle plekken na waar `Accent` gebruikt wordt; waar het om knippen/verwijderen/opnemen/"boven de limiet" gaat, moet het `Flare` worden. `AccentButton` krijgt `Foreground="{StaticResource OnAccent}"`. Zoek ook naar hardcoded kleuren (`Color.FromRgb`, `#E5484D`, `Brushes.Red`, `Colors.*`) in `Controls/`, `Views/` en `Recorder/` en zet ze om naar de tokens.

## 4. Typografie

| Rol | Letter | Gewicht | Grootte |
|---|---|---|---|
| Woordmerk, H1, grote getallen | **Space Grotesk** (Google Fonts, OFL) | Bold / SemiBold | H1 24, woordmerk 20 |
| UI-tekst | Segoe UI Variable Text (valt terug op Segoe UI) | Regular / SemiBold | 13 (basis), 12 (meta) |
| Sectiekop (H2) | Segoe UI Variable Text | SemiBold, HOOFDLETTERS, letterspatiëring +8% | 11, kleur Dim |
| Tijden, tijdcodes, bitrates | Cascadia Mono (valt terug op Consolas) | Regular | 12–13 |

- De lettertype-bestanden staan klaar in `assets/brand/fonts/`: `SpaceGrotesk-SemiBold.ttf` en `SpaceGrotesk-Bold.ttf` (vaste gewichten, want WPF kan slecht met variabele fonts), plus `OFL.txt` (licentie, meeleveren met de app).
- Insluiten: kopieer beide `.ttf` naar `src/Clipt/Fonts/`, zet `<Resource Include="Fonts\*.ttf" />` in `Clipt.csproj`, en definieer in `Theme.xaml`:
  `<FontFamily x:Key="Display">pack://application:,,,/Fonts/#Space Grotesk</FontFamily>` — gebruik met `FontWeight="SemiBold"` of `"Bold"`. Rendert SemiBold toch als Bold, gebruik dan `#Space Grotesk SemiBold` als familienaam voor dat gewicht.
- Space Grotesk alleen voor koppen, woordmerk en opvallende getallen (bv. "0:11.0" selectieduur, "9,8 MB"). Nooit voor lopende tekst of knoppen.
- Getallen: Nederlandse notatie (komma als decimaalteken, "1,2 GB"), tijden als `m:ss.f`.

## 5. Vorm en ruimte

- **Grid:** 4 px. Gebruikte afstanden: 4, 8, 12, 16, 24, 32.
- **Hoekradius:** knoppen en invoervelden 8, kaarten en panelen 12, thumbnails 8, schakelaar/pillen volledig rond. Het app-icoon is een superellips (squircle), niet nabootsen in de UI.
- **Randen:** 1 px `Line`; hover → `LineHover`. Focus (toetsenbord) → 2 px `Accent`.
- **Schaduwen:** geen. Diepte komt van de Ink-stappen (950 → 900 → 800).
- **Hover:** achtergrond één Ink-stap lichter, of bij accentknoppen de Hover-kleur. Niet de huidige "opacity 0.85"-truc gebruiken.
- **Uitgeschakeld:** dekking 40%.
- **Animatie:** kort en strak, 120–180 ms, ease-out. Geen bounce. Na "clip opgeslagen" mag één keer een kleine puls (schaal 1 → 1,06 → 1) op de mark/melding.

## 6. Componenten

| Component | Stijl |
|---|---|
| Zijbalk | `Panel`, 200 breed. Boven: woordmerk (glyph 22 px + "Clipt"). Actief item: `Panel2`-achtergrond + 3 px Volt-streep links. Elk item: icoon (Segoe MDL2 Assets 15, vaste breedte 26) vóór de tekst; Items staan in secties (`NavSection`): lijn (`Line`), kleine titel (H2), knoppen. Sectie "App" met Instellingen staat onderaan. |
| Primaire knop | Volt / OnAccent-tekst / SemiBold. Max. één per scherm. |
| Gewone knop | `Panel2`, rand `Line`, tekst Mist. |
| Gevaarknop ("Verwijderen") | Transparant, rand en tekst Flare; bij hover vlak Flare met Ink950-tekst. |
| Schakelaar | Aan: spoor Volt, bolletje Ink950. Uit: spoor `Ink600`, bolletje Mist. |
| Slider | Spoor `Ink700` 4 px; gevuld deel Volt; duim 14 px rond, Mist. Audio-sliders mogen Tide als vulling gebruiken. |
| Invoerveld / dropdown | `Panel2`, rand `Line`, radius 8, placeholder Faint. |
| Clipkaart (bibliotheek) | `Ink900`, radius 12, thumbnail boven (radius 8), titel Mist SemiBold, meta Dim. Duur-label: Ink950 op 80% dekking, Mist-tekst, Cascadia Mono. Hover: rand Volt 1 px. |
| Tijdlijn | Achtergrond `Ink900`; geselecteerd stuk: Volt-kader 2 px; weggeknipt: Flare 35% met diagonale arcering; afspeelkop Mist; tijdlabels Dim in Cascadia Mono; audiosporen in Tide. |
| Meldingen (Windows-toast) | Titel "Clip opgeslagen", tekst "<game> · 0:60 — klik om te bewerken". Icoon = `clipt.ico`. |
| Lege staat | Glyph 96 px op 30% dekking, eronder één zin in Dim ("Nog geen clips. Druk op Alt+Z in een game."). |
| Tray-icoon | `clipt.ico` (16/20/24/32 erin). Tooltip: "Clipt — Alt+Z om te clippen". |

## 7. Schrijfstijl

- **Taal:** de app is standaard Engels; Nederlands is te kiezen in Instellingen → Appearance → Language / Taal (sinds 0.5.3). Elke tekst staat in de code als `T("English", "Nederlands")`: schrijf altijd beide.
- Nederlands: je/jij, informeel maar duidelijk. Engels: you, net zo informeel. Korte zinnen.
- Knoppen zijn werkwoorden: "Export" / "Exporteer", "Cut" / "Knip", "Open folder" / "Open map". Niet "OK" als er een beter woord is.
- Merk-uitdrukking: **"Clip it."** / **"Clip het."** (mag op splash, installer, README; niet overal herhalen).
- Geen jargon in de UI waar het niet hoeft: "20 MB version for Discord" i.p.v. "bitrate limit".
- Foutmeldingen: zeg wat er mis is en wat je kunt doen. Geen "An error occurred".

## 8. Checklist bij invoeren van deze huisstijl

1. Map `assets/brand/` aanmaken met alle bestanden uit dit pakket; oude `assets/clipt.ico`, `clipt.png`, `make_icon.py` verwijderen en alle verwijzingen (csproj `ApplicationIcon`, `MainWindow` pack-URI, Recorder `Icons.Load()`, release/installer-script `release.ps1`) naar `assets/brand/clipt.ico` laten wijzen.
2. `Theme.xaml` vervangen volgens §3 en alle `Accent`-gebruik nalopen (rood-betekenis → `Flare`).
3. Hardcoded kleuren in `Controls/Timeline.cs`, `Controls/CropOverlay.cs`, `Views/*.cs` vervangen door tokens.
4. Zijbalk: "● Clipt"-tekst vervangen door het woordmerk (glyph-PNG + Space Grotesk).
5. Installer-splash: `assets/brand/splash.png` (256 px, het nieuwe icoon) staat klaar; laat `release.ps1` daarnaar wijzen i.p.v. `assets/splash.png`.
6. README: icoon (`clipt-128.png`) bovenaan.
7. Screenshot maken van bibliotheek, editor en instellingen en controleren tegen dit draaiboek.
