# Clipt — plan (tijdelijke naam)

Status (2026-12-27): **uitgebracht en in gebruik**, nieuwste release 0.9.0. Repo (openbaar): https://github.com/Tim-Bolhoeve/Clipt. Secties 8b–8f beschrijven hoe elke fase toen is opgeleverd; bij verschil gelden sectie 6 en de nieuwste sectie. Resultaten fase 0: `spikes/SPIKES.md`.
Doel: lichte clip-software à la ShadowPlay / SteelSeries Moments voor Windows, voor gebruik tussen vrienden.
Druk op een hotkey → de afgelopen *x* seconden worden een clip → bewerken in de eigen editor → exporteren als MP4 (origineel of gegarandeerd onder de groottelimiet, standaard 20 MB).

## Open beslissingen
- **Definitieve naam** — "Clipt" is tijdelijk.
- **Klein, ouder punt:** na een herstart van de opname (instelling gewijzigd) lukt het geluid van een app soms pas na een paar seconden (`cannot capture … Initialize`, elke 2 s opnieuw geprobeerd). Nog uitzoeken.

## Scope versie 1
**Niet in v1** (bewust uitgesteld, scheelt veel testen/debuggen):
- ~~**Apps uitsluiten van audio**~~ — ✅ gebouwd (3.2).
- **Delen naar Discord via webhook** (5.4) — later. In v1 deel je via klembord (`Ctrl+V`) of het opgeslagen bestand.

**Besloten:** clip-hotkey = `Alt+Z` (zie 3.4).
**Wél in v1:** automatische update via GitHub Releases met popup (zie 10).

---

## 1. Taal en stack — keuze: **C# / .NET 11**

**Waarom:**
- Het RAM-gebruik op de achtergrond wordt bepaald door de **architectuur**, niet door de taal: de opnamelus draait op de GPU (capture + hardware-encoder), de buffer staat op schijf en de editor is een apart proces dat alleen draait als je hem open hebt. Dan scheelt C# t.o.v. Rust/C++ hooguit ~10–20 MB.
- De .NET 11 SDK staat al portable op `D:\dotnet`. Rust zou rustup + MSVC Build Tools + LLVM (voor de FFmpeg-bindings) vragen: enkele GB, deels verplicht op C:.
- Met WPF bouw je een editor (tijdlijn, crop-kader, sliders) veel sneller en netter dan met egui/ImGui.
- Alle zware dingen zijn native: DXGI/D3D11, WASAPI, FFmpeg, NVENC. C# doet alleen de regie, zonder allocaties per frame, dus de GC speelt geen rol.

**Afgevallen:** Python (te traag/zwaar voor 60 fps), Electron/Tauri (webview = 100+ MB), C++ (kan, maar meer crashrisico en trager bouwen), Rust (kan, maar zie toolchain hierboven).

**Stack:**
| Onderdeel | Keuze |
|---|---|
| Runtime | .NET 11, self-contained publish (vrienden hoeven niets te installeren) |
| Graphics/capture | Vortice.Windows (D3D11, DXGI) |
| Encode/decode/mux | FFmpeg (shared DLL's) via FFmpeg.AutoGen: h264_nvenc / h264_amf / h264_qsv / libx264 |
| Audio | NAudio (WASAPI) + eigen interop voor *process loopback* en audiosessies |
| Tray/hotkeys (recorder) | CsWin32 (pure Win32, géén WPF/WinForms geladen) |
| UI (editor/instellingen) | WPF |

---

## 2. Architectuur: twee processen

```
Clipt.Recorder.exe   — altijd aan, ~80 MB in Taakbeheer (gemeten fase 1; ~65 MB is NVIDIA-driver/NVENC), ~0,5% CPU
  ├─ tray-icoon + globale hotkeys (RegisterHotKey; muisknoppen via Raw Input)
  ├─ video: DXGI Desktop Duplication → D3D11 VideoProcessor (schalen + BGRA→NV12, op GPU)
  │         → hardware-encoder (NVENC/AMF/QSV, fallback x264)
  ├─ audio: desktop (alles behalve Discord) + Discord + mic → elk een eigen AAC-spoor
  ├─ ringbuffer: segmenten van ~2 s op schijf, oudste worden weggegooid
  └─ hotkey → (evt. "seconden na" wachten) → segmenten remuxen (geen her-encode) → clip.mp4 in < 1 s

Clipt.exe            — alleen actief als je hem opent; sluiten = 0 MB
  ├─ bibliotheek (clips met thumbnails, per game)
  ├─ editor (preview, tijdlijn, cut, crop, audiosporen met sliders)
  ├─ export (origineel / 10 MB) → opslaan-dialoog + klembord
  └─ instellingen
        ↕ named pipe: "instellingen gewijzigd", "clip opgeslagen", "open clip X"
```

Voordeel: crasht de editor, dan blijft de opname gewoon doorlopen.

---

## 3. Opname

### 3.1 Video
- **Capture: DXGI Desktop Duplication** van het gekozen scherm (standaard: hoofdscherm).
  - Werkt op bureaublad én in games (borderless en vrijwel alle fullscreen-games; Windows zet "exclusive fullscreen" tegenwoordig meestal om naar flip-model).
  - **Geen injectie in games** (zoals OBS Game Capture doet) → geen risico met anti-cheat (Vanguard, EAC, BattlEye). Zelfde soort capture als Discord-screenshare.
  - Waarom niet Windows.Graphics.Capture: op Windows 10 tekent die altijd een **gele rand** om het scherm (uitzetten kan pas vanaf Windows 11). WGC alleen als fallback op Win11.
  - `DXGI_ERROR_ACCESS_LOST` (resolutiewissel, UAC-scherm, fullscreen-switch) netjes opvangen en duplicatie opnieuw opzetten.
- **Constante framerate:** Desktop Duplication levert alleen frames als er iets verandert → laatste frame herhalen zodat het altijd exact 60 fps is.
- **Schalen en verhouding** op de GPU (VideoProcessorBlt). Afwijkende schermverhouding (bv. 21:9 → 16:9): standaard zwarte balken (er valt niets weg; bijsnijden kan later in de editor), optie "bijsnijden (midden)". Nooit opschalen boven de bronresolutie.
- **Muiscursor** zelf over het frame tekenen (Desktop Duplication levert de cursor los aan).
- **Encoder:** automatisch NVENC → AMF → QSV → x264 (CPU). Keyframe elke 1 s, zodat clips en trims precies kunnen beginnen.
  - NVENC altijd met `surfaces=4`, `bf=0`: standaardinstellingen verdubbelen het RAM-gebruik (fase 0).
- **Bitrate "Auto"** (≈ 0,16 bit per pixel per frame bij H.264):

| Resolutie | 30 fps | 60 fps |
|---|---|---|
| 720p | 5 Mbps | 9 Mbps |
| **1080p** | 10 Mbps | **20 Mbps** (standaard) |
| 1440p | 18 Mbps | 35 Mbps |
| 2160p | 40 Mbps | 80 Mbps |

  HEVC/AV1: ×0,7. 20 Mbps = ~150 MB per minuut, ziet er bij snelle games goed uit.

### 3.1b Statistieken in de clip (sinds 0.9.0)
- Eén blok in een hoek met fps en/of CPU %, GPU % + temperatuur, RAM % + GB. **Alleen in de clip**, niet live op het scherm.
- **Uit = geen extra kosten** (eis van Tim): er bestaat dan geen `StatsOverlay`, dus geen telling, geen timer, geen meting, geen tekenwerk. Gemeten: geheugen en CPU gelijk aan 0.8.0 (85 MB). Aan: CPU-verschil binnen de ruis, ± 20 MB geheugen erbij voor de hardwarewaarden.
- Schakelen gaat live (`VideoPipeline.Apply`); de buffer loopt door.
- `StatsOverlay`: de videothread telt alleen (`AccumulatedFrames`); meten en tekst tekenen (GDI) gebeurt 1× per seconde op een timerthread. `HardwareStats`: bronnen, zie `spikes/SPIKES.md`. Een fout zet alleen het blok uit, nooit de opname.
- `Canvas`: één kopie van het beeld waar blok én muiscursor op getekend worden; bestaat alleen als er iets te tekenen kan zijn. Het blok is in elke clip even groot, welke resolutie ook.
- Grenzen: fps telt alles wat op het opgenomen scherm beweegt, tot de Hz van dat scherm. CPU-temperatuur kan niet zonder driver. Waarden die een pc niet geeft, worden weggelaten.
- Niet getest: echte game naast diens eigen teller, exclusive fullscreen, AMD/Intel-videokaart (de Windows-teller die daarvoor geldt is wel getest, op NVIDIA met `CLIPT_NO_NVML=1`).

### 3.2 Audio — kanalen (sinds 0.8.0; vervangt de drie vaste sporen hieronder)
- **Kanalen:** Game, Chat, Media, Aux, Microfoon (`Clipt.Core/Audio/Channels.cs`), elk een eigen spoor. Een kanaal zonder geluid in de clip komt niet in het bestand (Game altijd, zodat er minstens één spoor is).
- **Pagina "Audio"** in de zijbalk (`Views/AudioView.cs`, idee van Tim naar SteelSeries GG): apps als blokjes naar een ander kanaal slepen (of rechtsklik / "+"), volume 0–200 % en aan/uit per kanaal, microfoonkeuze. **"Niet opgenomen"** = de app blijft uit de clips (dit was 3.3).
- **Standaard:** chat-apps → Chat; browsers, muziek- en videospelers → Media; de rest → Game. Alleen eigen keuzes staan in `Settings.Apps` (op exe-naam). WebView2/steamwebhelper telt als het programma erboven.
- **Volumes gelden alleen voor de clip**, niet voor wat je hoort, en worden bij het opnemen toegepast.
- **Live:** kanaal, volume en microfoon wijzigen zonder herstart; de buffer blijft (`AudioEngine.Apply`).
- **Verdeling** (`ProcessTree.Plan`): één opname pakt altijd een hele procesboom. Zit er onder een programma iets uit een ander kanaal, dan worden de onderdelen los opgenomen en valt het geluid van dat bovenste programma zelf weg.
- **Video-editor:** clip = één stuk met al het geluid; rechtsklik → "Geluid splitsen in kanalen" geeft per kanaal een spoor (`ProjectItem.Sound`), en weer samenvoegen kan ook.
- **Gemeten (2026-12-27, 1080p60, 6 bronnen):** 0,44 % CPU, 83–89 MB.
- Dev-check: `--test-channels <map> <clip>`; `CLIPT_BUFFER=<map>` laat een test-recorder naast de gewone draaien.

### 3.2b Oude opzet (t/m 0.7.0)
| Spoor | Bron | Standaard |
|---|---|---|
| 1. Desktop/game | Alles wat geluid maakt **behalve Discord** (process loopback, exclude-modus op de Discord-procesboom) | aan |
| 2. Discord | Alleen de Discord-procesboom (process loopback, include-modus) | aan |
| 3. Microfoon | Gekozen mic, standaard de Windows-standaardmic | aan |

- **Discord:** Windows maakt niet per app een kanaal, maar *loopback* van het uitvoerapparaat neemt alles op wat erdoor speelt, dus ook Discord. Wij vangen Discord apart op met **process loopback** (Windows 10 2004+, Tim zit op 22H2) → eigen spoor en eigen slider.
- Je **eigen stem** zit niet in de Discord-audio (je hoort jezelf niet), die komt van het mic-spoor.
- ~~v1 houdt het simpel: één exclude op Discord.~~ **Fase 0 liet zien dat dat niet genoeg is:** audio-routers zoals SteelSeries Sonar, NVIDIA Broadcast en Voicemeeter maken een virtuele mic door je mic *af te spelen* naar een virtueel apparaat; "alles behalve Discord" neemt je eigen stem dan dubbel op (gemeten bij Tim, zie `spikes/SPIKES.md`).
- **Daarom in v1 al:** desktopspoor per app opbouwen (include-capture per proces met een audiosessie, gemixt), zonder Discord en zonder een ingebouwde lijst audio-routers (`SteelSeriesSonar`, `NVIDIA Broadcast`, `voicemeeter*`, `audiodg`). Alleen de instellingen-UI voor eigen uitsluitingen (3.3) blijft voor later.
- Clipt's eigen meldingsgeluid: in v1 speelt dat pas ná het eindpunt van de clip (bij "seconden na" > 0 zit het er wél in → geluid dan pas afspelen na het opslaan).
- **Later (apps uitsluiten, 3.3):** omdat exclude-modus maar één boom aankan, moet het desktop-spoor dan per app worden opgebouwd: voor elke app met een actieve audiosessie (`IAudioSessionManager2`) die níet is uitgesloten een include-capture openen en mixen; nieuwe apps oppikken via `IAudioSessionNotification`.
- Fallback als process loopback niet werkt: één loopback-spoor van het standaard-uitvoerapparaat (Discord zit dan in de mix → melding in instellingen).
- Alles timestampen op dezelfde klok (QPC); drift tussen apparaten wegwerken met resampling; stilte opvullen als loopback even geen data levert (anders loopt het uit sync).

### 3.3 Apps uitsluiten — ✅ gebouwd als "Niet opgenomen" op de Audio-pagina (zie 3.2); hieronder het oude idee
- Clipt sluit **standaard niets uit**. De gebruiker zet het zelf aan per app met een **iPhone-achtig schuifje** (toggle switch).
- **Standaardlijst** (alle schuifjes uit):
  Spotify · Apple Music / iTunes · Google Chrome · Microsoft Edge · Firefox · Opera GX · Brave · WhatsApp · Telegram · Microsoft Teams · Steam (meldingsgeluiden)
- Discord staat níet in deze lijst: dat heeft een eigen spoor met eigen schuifje "Discord opnemen".
- **"+ Custom"**: venster met de apps die nu draaien/geluid maken (met icoon), of "Bladeren…" naar een `.exe`. Toegevoegde apps krijgen ook een schuifje en een verwijderknop.
- Herkenning op exe-naam (bv. `Spotify.exe`), zodat het blijft werken na updates. De hele procesboom telt mee (browsers hebben veel subprocessen).

### 3.4 Hotkeys
- **Clip-hotkey: `Alt+Z`** (besloten). Alt-combinaties komen weinig voor in games.
  - Let op: `Alt+Z` is ook de standaardtoets van de **NVIDIA-overlay** (NVIDIA App / GeForce Experience). Wie die aan heeft, krijgt een conflict. Bij registreren controleren; lukt het niet of is NVIDIA's overlay actief → duidelijke melding met de keuze: andere toets kiezen, of de NVIDIA-overlay-sneltoets uitzetten.
  - Bij handmatig instellen waarschuwen voor: `Alt+F4` (sluit venster!), `Alt+Tab`, `Alt+Enter` (fullscreen), `Alt+Shift` (taal wisselen), `Alt+F1` / `Alt+F9` / `Alt+F10` (NVIDIA), `Alt+R` (AMD-overlay), `Win+Alt+…` (Xbox Game Bar).
- **Aanpasbaar** in de instellingen: veld "klik en druk je combinatie in", ook muis-zijknoppen. Lukt registreren niet → melding "deze combinatie wordt al door een ander programma gebruikt".
- **Seconden na de hotkey:** instelling 0–10 s, standaard 0. Na de druk loopt de opname nog zoveel seconden door voordat de clip wordt opgeslagen (je drukt vaak net te vroeg).

### 3.5 Ringbuffer en clip opslaan
- Buffer op **schijf** (standaard): segmenten van ~2 s, `seconden terug + marge` bewaard. 60 s @ 20 Mbps ≈ 150 MB schijf, bijna geen RAM. Optie "buffer in RAM" voor wie dat wil.
- Hotkey → juiste segmenten pakken (vanaf keyframe ≤ nu − 60 s) → remuxen naar MP4 (stream copy).
- Ruwe clip bevat: spoor 1 = **mix** (direct afspeelbaar/deelbaar overal), sporen 2–4 = losse bronnen (voor de editor).
- **Eén hoofdmap**, instelbaar (standaard `C:\Clipt`):
  ```
  C:\Clipt\
    clips\
      VALORANT\VALORANT 2026-12-10 21-33-05.mp4   (+ .json met bewerkingen)
      Bureaublad\Bureaublad 2026-12-10 21-40-12.mp4
    buffer\                                        (tijdelijke segmenten)
  ```
- Game-herkenning via het voorgrondproces (productnaam uit de exe, anders venstertitel); geen game op de voorgrond → `Bureaublad`.
- Feedback: kort geluidje + kleine overlay (overlay werkt boven borderless, niet boven echt exclusive fullscreen; het geluid altijd).

---

## 4. Editor (Clipt.exe)

- **Bibliotheek:** grid met thumbnails, filter per game, favoriet (ster), zoeken, totale schijfruimte.
- **Preview:** FFmpeg-decode (hardware) → geschaald naar venstergrootte → WPF-bitmap. Audio-preview met eigen mixer, zodat de sliders live hoorbaar zijn.
- **Tijdlijn:**
  - start- en eindgreep (trim), playhead, thumbnails-strip;
  - **cut-tool:** splitsen op de playhead (`S`), stuk selecteren en weg (`Del`); meerdere cuts mogelijk;
  - per audiospoor: golfvorm, **volume-slider 0–200 %**, mute, solo.
- **Crop-tool:** kader over de preview, vrij of met presets 16:9 / 9:16 (TikTok/Shorts) / 1:1 / 4:3.
- **Live indicator voor de kleine export** tijdens het trimmen ("720p30 — knip 20 s weg voor 720p60").
- **Sneltoetsen:** spatie = play/pauze, `I`/`O` = in/uit-punt, `←`/`→` = frame, `Ctrl+Z`/`Ctrl+Y`.
- **Niet-destructief:** bewerkingen in `clip.mp4.json` naast de clip; het origineel blijft altijd intact.

## 5. Export (MP4: H.264 + AAC, één gemixt audiospoor)

Eén gemixt spoor omdat Discord, browsers en telefoons alleen het eerste spoor afspelen. Optie "losse sporen behouden" voor wie verder wil in DaVinci/Premiere.

### 5.1 Exportflow
1. Gebruiker kiest **Origineel** of de **kleine versie** (groottelimiet, standaard 20 MB) en klikt Exporteren.
2. **Elke export opent een "Opslaan als"-venster**: de gebruiker kiest map en naam. Voorstel: `<clipnaam>.mp4` / `<clipnaam> (20MB).mp4`, startmap = laatst gebruikte map (eerste keer `<hoofdmap>\Clipt exports`).
3. Bestand wordt opgeslagen op die plek **én** op het klembord gezet (als bestand), zodat je in Discord direct `Ctrl+V` doet. Klembord is een instelling (standaard aan).
4. Afsluitend: melding "Opgeslagen + op klembord" met knop *Map openen*.

### 5.2 Origineel
Zelfde resolutie (of crop-formaat), bitrate = opnamebitrate, hardware-encoder (60 s duurt een paar seconden). Geen bewerkingen → bestand gewoon kopiëren.

### 5.3 Kleine export — gegarandeerd ≤ limiet − 0,05 MB (standaard 20 → 19,95 MB)
```
LIMIT        = limiet × 1_000_000 − 50_000 bytes   // MB, dus ook onder dezelfde waarde in MiB: veilig voor Discord
onbewerkt en past al → kopie zonder hercoderen
d            = duur na cuts (s)
audio_kbps   = d ≤ 60 → 128 | d ≤ 180 → 96 | anders 64      (AAC stereo)
budget_bits  = LIMIT × 8 × 0,96                              // 4% marge voor container/afwijking
video_kbps   = budget_bits / d / 1000 − audio_kbps            // nooit meer dan de bitrate van de "origineel"-export
te weinig (< 150 kbps) → weigeren: "clip te lang voor N MB, max ±N s"

resolutie-trap (nooit boven bron/crop): 1080p60 → 720p60 → 720p30 → 540p30 → 480p30 → 360p30
kies de hoogste trap met ≥ 0,04 bit per pixel per frame

encode: libx264 2-pass, preset slow (beste kwaliteit per bit, grootte binnen ±2%)
controle: bestand > LIMIT → video_kbps × (LIMIT/werkelijk) × 0,97, opnieuw (max. 6 pogingen),
          vanaf de derde ook een trap lager. Nooit stilletjes een te groot bestand opleveren.
```
Uitkomst bij 20 MB: tot ± 30 s 1080p60, tot ± 65 s 720p60, daarboven 720p30 en lager.

### 5.4 Delen naar Discord (via webhook, niet via de bot) — ⏸ LATER, niet in v1
- **Probleem met de bot:** die draait alleen op Tims pc. Staat die uit, dan kan niemand delen, en vrienden zouden hun bestand eerst naar Tims pc moeten sturen (poorten openzetten e.d.). Niet geschikt.
- **Oplossing: Discord-webhook.** Een webhook is een URL die bij één kanaal hoort (Serverinstellingen → Integraties → Webhooks). Clipt uploadt de export daarmee **rechtstreeks naar Discord**, vanaf elke pc, zonder dat er een bot of server hoeft te draaien.
  - Bericht verschijnt met de naam van de vriend (instelling "Weergavenaam"), plus optioneel tekst en de gamenaam.
  - Uploadlimiet = die van de server (zonder boosts; waarde checken bij het bouwen) → delen gebruikt automatisch de kleine export; per doel instelbaar hoger als de server geboost is. Actuele limieten checken bij het bouwen.
  - Meerdere doelen mogelijk (instelling: naam + webhook-URL).
- **Veiligheid:** wie de URL heeft, kan in dat kanaal posten. Dus nooit in de code of de (toekomstige) repo zetten, maar in de instellingen plakken (of als los configbestand naar vrienden sturen). Gelekt → webhook verwijderen en nieuwe maken.
- **Rol van Tims bot (optioneel, later):** als hij aan staat kan hij er iets extra's mee doen in `#clips` (reacties, clips tellen, "clip van de week"), maar delen werkt ook zonder.

---

## 6. Instellingen en standaardwaarden

| Instelling | Standaard | Opties |
|---|---|---|
| Scherm | Hoofdscherm | elk aangesloten scherm |
| Resolutie | 1080p | 720p, 1080p, 1440p, 2160p, native |
| Beeldverhouding | 16:9 | native, 16:9, 21:9, 4:3, 1:1, 9:16 |
| Bij afwijkende verhouding | zwarte balken | bijsnijden (midden) |
| Framerate | 60 | 30, 60, 120, 144 |
| Bitrate | Auto (20 Mbps @ 1080p60) | handmatig 2–100 Mbps |
| Codec (opname) | H.264 | HEVC, AV1 (als de GPU het kan) |
| Encoder | Auto | NVENC, AMF, QSV, x264 |
| Seconden terug | 60 | 10–600 |
| Seconden na hotkey | 0 | 0–10 |
| Hotkey clip | `Alt+Z` | vrij instelbaar, ook muisknoppen; conflict-melding (o.a. NVIDIA-overlay) |
| Muiscursor opnemen | aan | |
| Fps opnemen (`ShowFps`) | uit | met (!)-waarschuwing: kan meer van de pc vragen |
| Hardwarestatistieken opnemen (`ShowHardware`) | uit | zelfde waarschuwing |
| Plek in de clip (`StatsCorner`) | linksboven | rechtsboven, linksonder, rechtsonder |
| Desktop-audio | standaard-uitvoerapparaat (volgt Windows) | elk apparaat |
| Discord opnemen (apart spoor) | aan | uit |
| Microfoon | standaard-mic (volgt Windows) | elke mic, of uit |
| Mic-volume | 100 % | 0–200 % |
| Hoofdmap | Video's van de gebruiker (clips in `Clipt`, exports in `Clipt exports`) | elke map |
| Buffer | schijf (`%LOCALAPPDATA%\Clipt\buffer`) | — |
| Export: na opslaan naar klembord | aan | uit |
| Standaard-export | Origineel | klein (groottelimiet) |
| Groottelimiet | 20 MB (19,95; Discord zonder Nitro sinds aug. 2026) | vrij in te vullen, 1–1000 MB; de exportknoppen volgen deze waarde. Oude standaard 10 wordt eenmalig 20 (`Settings.Migrate`) |
| Melding bij clip | geluid + overlay | alleen geluid, niets |
| Opstarten met Windows | aan (in tray) | uit |
| Pauzeren bij vergrendeld scherm | aan | uit |
| Max. opslag clips | 50 GB (waarschuwing) | auto-opruimen van de oudste clips; favorieten en clips in het video-project blijven |

Instellingen in `%APPDATA%\Clipt\settings.json`.

Later toe te voegen (niet in v1): *Apps uitsluiten* (schuifjes per app + "Custom", standaard niets uit), *Discord-delen* (naam + webhook-URL, meerdere), *Weergavenaam bij delen* (standaard Windows-gebruikersnaam).

Ideeën van Tim voor later (2026-12-23, nog niet uitgewerkt):
- ~~**Meer audiokanalen**~~ ✅ gebouwd, zie 3.2.
- **Equalizer per kanaal**, in te stellen voor de headset van de gebruiker.
- **Nagebootst surroundgeluid**, zoals in SteelSeries GG (Sonar).
- ~~**"Capture fps" en "Capture hardware statistics"**~~ ✅ gebouwd (2026-12-27), zie 3.1b.
- Uitzoeken: aparte kanalen passen bij de huidige opname per app. Equalizer en surround veranderen wat je live hoort; daarvoor moet het geluid waarschijnlijk via een virtueel audioapparaat (driver) lopen. Eerst onderzoeken of dat gratis kan en de recorder licht blijft.

---

## 7. Extra ideeën — status

**In v1:**
1. Klembord na export — plus altijd opslaan via "Opslaan als" (zie 5.1).
2. Live kwaliteitsindicator voor de kleine export in de editor (zie 4).
3. Game-herkenning, alles onder één hoofdmap `<hoofdmap>\Clipt\<Game|Bureaublad>` (zie 3.5).
4. Seconden na de hotkey (standaard 0) + aanpasbare hotkey, standaard `Alt+Z` (zie 3.4).
5. Auto-update via GitHub Releases met popup "Nieuwe versie beschikbaar" (zie 10).

**Akkoord, maar later (na v1):**
- ~~Apps uitsluiten van audio~~ ✅ (zie 3.2).
- Delen naar Discord via webhook i.p.v. Tims bot (zie 5.4).

**Nog niet besproken:**
- Tweede hotkey "lange clip" (bv. laatste 5 min) en een marker-hotkey.
- Volg actieve game: automatisch het scherm opnemen waar de fullscreen-game op draait.
- Mic-ruisonderdrukking (RNNoise) en mic-mute-hotkey.
- Slow-motion-stuk, tekst/caption-overlay, HDR → SDR tonemapping.

---

## 8. Fasering

| Fase | Inhoud | Klaar als |
|---|---|---|
| 0. Spikes | Desktop Duplication → NVENC → segmentbestanden; process loopback: Discord apart (include) + desktop zonder Discord (exclude); testen in 2–3 games (borderless, fullscreen, met anti-cheat); RAM/CPU meten | grootste risico's bewezen of afgeschoten |
| 1. Recorder-MVP | tray, hotkey, ringbuffer, clip opslaan in hoofdmap met alle sporen + mix; instellingen via json | hotkey levert een goede clip in < 1 s |
| 2. UI basis | instellingenscherm (incl. hotkey-veld met conflict-check), bibliotheek, editor met preview + trim + audio-sliders, export origineel + 10 MB met opslaan-dialoog + klembord | complete flow werkt |
| 3. Editor compleet | cut, crop + presets, undo/redo, sneltoetsen, live 10 MB-indicator | gebouwd 2026-12-10 (zie 8d) |
| 4. Extra's | game-herkenning, seconden na, opruimen | gebouwd 2026-12-10 (zie 8e) |
| 5. Distributie v1 | GitHub-repo (openbaar), Velopack-installer + auto-update met popup, release-script, testen bij vrienden op AMD/Intel | gebouwd 2026-12-10 (zie 8f); klaar als: vriend installeert zonder hulp én krijgt een testupdate binnen → **v1 klaar** |
| Na v1 | apps uitsluiten, Discord-webhook-delen | |

## 8b. Stand fase 1 (2026-12-10)

Gebouwd in `src/Clipt.Recorder` (starten: `dev-run.cmd`):
- Tray-icoon (rode stip) met menu: Clip opslaan, Clipmap openen, Instellingen (json in Kladblok), Afsluiten.
- `Alt+Z` (instelbaar via `Hotkey` in settings.json); melding als de toets bezet is.
- Video: Desktop Duplication → GPU-schaling → NVENC (AMF als fallback), 1 s keyframes, muiscursor erin getekend.
- Audio: Desktop (per app, zonder Discord/Sonar/Broadcast/Voicemeeter/Clipt zelf), Discord (procesboom), Mic (Windows-standaard); elke 2 s opnieuw gescand.
- Ringbuffer: één doorlopende MPEG-TS-stream, per keyframe een nieuw bestand (1 s) in `<hoofdmap>\buffer`.
- Clip: segmenten aan elkaar → ffmpeg: video kopie + Mix-spoor (eerst, standaard) + Desktop/Discord/Microfoon apart, in ±0,4 s.
  Opslag: `<hoofdmap>\clips\<Game|Bureaublad>\<naam> jjjj-mm-dd uu-mm-ss.mp4`. Game = fullscreen-venster op de voorgrond.
- Geluidje + Windows-melding na opslaan. Log: `%APPDATA%\Clipt\recorder.log`.

Test Tim (2026-12-10): game in beeld, eigen stem goed hoorbaar, Clipt bleef draaien (tray-icoon zat in het ^-overloopvak).
**Besluit:** games in vensterstand worden níet bijgesneden; Clipt neemt altijd het hele scherm op (zoals ShadowPlay).

Nog niet in fase 1 (bewust): x264/QSV-fallback (alleen NVENC/AMF), HDR, instellingen-UI, automatisch opstarten met Windows (komt met de installer), clip in-process remuxen (nu via ffmpeg.exe).
Clip-lengte: begint op een keyframe, dus 0–1 s langer dan "seconden terug".

## 8c. Stand fase 2 (2026-12-10)

Nieuw project `src/Clipt` (WPF-venster, `Clipt.dll`) + gedeelde bibliotheek `src/Clipt.Core` (instellingen, log, FFmpeg, WASAPI).
Build-uitvoer staat in `build\`; `dev-run.cmd` bouwt beide, kopieert naar `run\` en start de recorder vanuit daar.

- **Venster** openen: dubbelklik op het tray-icoon, menu "Clipt openen", of klik op de melding na een clip (opent die clip in de editor). Eén venster tegelijk (tweede start geeft de clip door aan het open venster).
- **Clips**: kaarten met thumbnail, duur, game, datum, grootte; filter per game; rechtsklik = bewerken / tonen in Verkenner / naar prullenbak (met bevestiging). Ververst vanzelf bij nieuwe clips.
- **Editor**: preview (software-decode, max 720p, audio = klok), tijdlijn met thumbnails + golfvorm per spoor, start/eind-handvatten slepen, scrubben, per spoor aan/uit + volume 0–200 % (rechtsklik = 100 %). Toetsen: spatie, I/O, ←/→ (frame), Shift+←/→ (1 s), Home/End. Bewerkingen bewaard naast de clip in `<clip>.mp4.json` (niet-destructief).
- **Export origineel**: onbewerkt → kopie zonder hercodering (video + Mix); anders hercoderen met NVENC → AMF → QSV → x264 op de bitrate van de bron, sporen gemixt (volume → amix zonder niveauverlies → limiter).
- **Export 10 MB** (of ingestelde limiet): x264 2-pass slow, ladder 1080p60 → 720p60 → 720p30 → 540p30 → 480p30 → 360p30 (≥ 0,04 bit/pixel/frame), controle op grootte met max. 6 pogingen; nooit groter dan limiet − 0,05 MB. Editor laat vooraf zien welke stap het wordt, of dat de clip te lang is.
- Altijd "Opslaan als" (start in laatst gebruikte map, anders `<hoofdmap>\exports`), daarna op klembord (instelbaar) + knop "Map openen".
- **Instellingen**: alle opties uit sectie 6 met dropdowns en iPhone-schakelaars, sneltoets opnemen door te drukken; wordt direct opgeslagen en de recorder past zich vanzelf aan (opname herstart alleen als dat nodig is).
- Log venster: `%APPDATA%\Clipt\clipt.log`.

Getest door Claude: exports op een 11 s-testclip (origineel ongewijzigd 0,2 s; getrimd + gemixt via NVENC 2,6 s; 10 MB-versie 1080p60 = 9.886.027 bytes in 3,5 s), venster off-screen geladen/afgespeeld en gerenderd.
Nog niet getest: echte bediening met muis/toetsen, geluid in de preview, opslaan-dialoog + klembord, openen vanuit de tray, lange clips (60 s+) en de 10 MB-ladder bij lange clips.

Feedback Tim ronde 1 (2026-12-10), verwerkt:
- Clips verwijderen: prullenbakknop op elke kaart (bij hover), knop "Verwijderen" in de editor, plus rechtsklikmenu. Gaat naar de prullenbak.
- "Clips weg na Instellingen": oorzaak was een gewijzigde hoofdmap (oude clips bleven in de oude map). Nu vraagt Clipt bij het wijzigen van de hoofdmap of bestaande clips mee moeten verhuizen.
- Fullscreen browser/mediaspeler → map heet naar de app ("Firefox", "Chrome", "VLC"…) in plaats van de paginatitel.
- App-icoon (`assets/clipt.ico`, gemaakt met `assets/make_icon.py`): exe's, venster, taakbalk (eigen AppUserModelID) en tray.
- Tijdlijn/schuifjes haperden: tijdlijn nu in 3 lagen (basis met gecachte golfvormen / trim / afspeelkop), bewerkingen 400 ms na de laatste wijziging opgeslagen.
- **Besluit:** Clipt omzeilt geen DRM. Beschermde video (Netflix, Prime, Disney+ enz.) wordt zwart opgenomen; dat is Windows/GPU-beveiliging en blijft zo.

## 8d. Stand fase 3 (2026-12-10)

- **Knippen:** `S` knipt op de afspeelkop; klik een stuk aan in de tijdlijn (geel kader) en `Del` haalt het eruit of zet het terug (gearceerd rood = weg). Afspelen springt over weggeknipte stukken; export plakt de stukken aan elkaar (video `trim`+`concat`, audio eerst gemixt en dan op dezelfde plekken geknipt).
- **Bijsnijden:** `C` of knop "Bijsnijden" → kader over de preview (verplaatsen, hoeken slepen; bij "Vrij" ook de randen). Presets: Niet bijsnijden, Vrij, 16:9, 9:16 (Shorts/TikTok), 1:1, 4:3. Buiten het kader wordt donker getoond. Export in de bronpixels (9:16 uit 1080p = 608×1080, geen opschaling); bitrate van "origineel" schaalt mee met het oppervlak.
- **Solo** per spoor (knop S), naast aan/uit en volume.
- **Ongedaan maken / opnieuw:** `Ctrl+Z`, `Ctrl+Y` / `Ctrl+Shift+Z` en knoppen. Eén stap per actie; een sleepbeweging of schuifje = één stap (vastgelegd 400 ms na de laatste wijziging). "Herstel alles" is zelf ook ongedaan te maken.
- **10 MB-hint:** "Knip nog ± X s weg voor 720p60" als een betere stap binnen bereik is.
- Bewerkingen blijven in `<clip>.mp4.json` (nieuw: Splits, Removed, Solo, Crop, CropPreset).

Getest door Claude: exports met 2 stukken + 9:16 (7,01 s, 608×1080, origineel via NVENC 0,9 s, 10 MB-versie 1,3 s); in het venster knippen → stuk weg → 9:16 → undo (geen crop) → redo (crop terug).
Nog niet getest: bediening met muis (kader slepen, stuk aanklikken), geluid bij het overslaan van stukken, lange clips.

## 8e. Stand fase 4 (2026-12-10)

- Game-herkenning en "seconden na" zaten al in fase 1 (browser/mediaspeler → app-naam, zie feedback ronde 1).
- **Favorieten:** ster op de clipkaart (bij hover, blijft zichtbaar als favoriet), filter "★ Favorieten". Opgeslagen in `<clips>\.clipt\favorites.json` (relatieve paden; verhuist mee met de hoofdmap).
- **Zoeken** in de bibliotheek (op game/mapnaam en bestandsnaam, meerdere woorden = allemaal).
- **Schijfgebruik** onder de titel: "N clips · X GB van 50 GB", rood boven de limiet.
- **Max. opslag** (instelling, standaard 50 GB, ook Onbeperkt). Na elke clip controleert de recorder: boven de limiet → melding (max. 1× per dag), of bij **automatisch opruimen** (standaard uit, met bevestiging bij aanzetten): oudste niet-favorieten definitief verwijderen tot 90 % van de limiet; de nieuwste clip blijft altijd.

Getest door Claude: opruimen op een testmap (6 nepclips, 1 favoriet, limiet 3,5 MB → 3 oudste niet-favorieten weg, favoriet bleef), bibliotheek gerenderd.
Nog niet getest: ster/zoeken met de muis, de melding van de recorder bij een volle map.

## 8f. Stand fase 5 (2026-12-10) — klaar om te releasen

- **Versie** staat op één plek (`src/Directory.Build.props`, nu 0.5.0); `release.ps1` overschrijft hem.
- **Velopack 1.2.161** (NuGet in Clipt.Core, `vpk` als lokale dotnet-tool in `dotnet-tools.json`). Hoofd-exe = `Clipt.Recorder.exe`; snelkoppelingen "Clipt" op bureaublad + startmenu. Installatie per gebruiker in `%LOCALAPPDATA%\Clipt` (geen UAC).
- **Zelfstandig** (self-contained .NET 11 + FFmpeg 9 shared in `ffmpeg\` naast de app): vrienden hoeven niets te installeren. Grootte: map 372 MB, **installer 165 MB**, update-pakket 158 MB (delta-updates daarna veel kleiner).
- **Eerste start** na installeren → venster opent. **Snelkoppeling** aanklikken terwijl Clipt al draait → venster opent. **Start met Windows** (HKCU Run met `--autostart`, stil in het systeemvak; instelling "Clipt starten met Windows", standaard aan; wordt bij verwijderen opgeruimd).
- **Update-check** (alleen geïnstalleerd): 20 s na start en daarna elke 24 u tegen GitHub Releases (repo is openbaar, geen token nodig). Nieuwe versie → wacht tot er geen fullscreen-game/-app draait (`SHQueryUserNotificationState` + fullscreen-check) en er geen clip wordt opgeslagen → popup "Nieuwe versie beschikbaar" met release-notes en **Update / Later / ×**. Later of × = volgende start weer. Update → downloaden met voortgang → recorder netjes stoppen (named event) → Velopack vervangt de bestanden en start Clipt opnieuw → melding "Clipt bijgewerkt". Tijdens een export: eerst wachten.
- Instellingen → **Over Clipt**: versie + "Controleren op updates".
- **Release maken:** `.\release.ps1 0.5.0 -Notes "…"` → bouwt, pakt in en publiceert release `v0.5.0` op GitHub (token uit `GITHUB_TOKEN`, `gh` of de opgeslagen Git-login). Proefbouw zonder upload: `-NoUpload` (naar `releases-test\`).
- `README.md` met installatie-uitleg voor vrienden.

Getest door Claude: gepubliceerde (self-contained) app draait zonder PATH met de meegeleverde FFmpeg (alle exports + recorder-clip), proefinstaller gebouwd. **Niet** getest: installeren, de update-popup en de update zelf — daarvoor zijn echte releases nodig (0.5.0 installeren, daarna 0.5.1 uitbrengen).
Open: installer is niet ondertekend (SmartScreen-waarschuwing bij vrienden, alleen bij de eerste installatie; besluit 2026-12-13: blijft ongetekend — Clipt moet volledig gratis blijven, dus geen betaald certificaat of signing-dienst); FFmpeg-bundel is groot (full build, ~235 MB aan DLL's) — kleiner kan met een eigen/lichtere FFmpeg-build.

**Na v0.5.0 (2026-12-13):** de ringbuffer staat niet meer in `<hoofdmap>\buffer` maar in `%LOCALAPPDATA%\Clipt\buffer` (verborgen, lokaal, voor alle gebruikers); de recorder ruimt de oude map bij het starten op (alleen eigen `seg_*.ts`/`clip_*.ts`, daarna de map als die leeg is). Bij verwijderen van Clipt gaat de buffer mee weg.

**Voor 0.5.2 (2026-12-13):**
- Clips staan in `<hoofdmap>\Clipt` (was `clips`, kon botsen met een eigen map van de gebruiker); exports starten in `<hoofdmap>\Clipt exports`; standaard-hoofdmap = Video's van de gebruiker (was `C:\Clipt`). De recorder verhuist bij het starten oude clips uit `<hoofdmap>\clips`: alleen gamemappen met uitsluitend Clipt-bestandsnamen (+ favorieten), eigen bestanden blijven staan.
- Update-popup: het venster (Clipt.exe) riep `VelopackApp.Build().Run()` niet aan, waardoor de check daar stil faalde (0.5.0/0.5.1 kunnen zichzelf dus niet bijwerken → eenmalig handmatig installeren). De popup komt nu alléén als iemand het venster opent; de recorder checkt niet meer op de achtergrond.
- Huisstijl uit `BRAND.md` ingevoerd: Ink/Volt/Flare/Tide in `Theme.xaml` + `Brand.cs` (tokens voor code), Space Grotesk ingesloten, woordmerk in de zijbalk, nieuw icoon (`assets/brand/`) voor exe's, tray, installer en README. Oude icoonbestanden weg.
- Verwijderen: `Uninstall.exe` (project `Clipt.Uninstall`) in de installatiemap + knop in Instellingen → Over Clipt; beide stoppen de recorder en starten `Update.exe uninstall` van Velopack. Clips en instellingen blijven staan.

**0.5.3 (2026-12-13):** licht thema naast donker (Instellingen → Uiterlijk; standaard zoals Windows, `AppsUseLightTheme`); palet per thema in `Palette.Dark/Light.xaml`, wisselen herstart het venster. Scheidingslijn boven "Clipt verwijderen". `--smoke` gebruikt een eigen mutex (praat nooit met een open Clipt-venster); `CLIPT_THEME=light|dark` forceert het thema voor dev-renders. Taal: standaard Engels, Nederlands te kiezen (Instellingen → Appearance); alle teksten als `T("en", "nl")` via `Clipt.Core.Lang` (global using static); recorder past de taal live toe bij een wijziging in settings.json. Microfoonspoor heet in nieuwe clips "Microphone" (oude "Microfoon" wordt vertaald getoond); clips buiten een game gaan naar "Desktop" (NL: "Bureaublad"). `CLIPT_LANG=en|nl` voor dev-renders.

## 9. Risico's / te verifiëren in fase 0
- ~~Process loopback op Win10 22H2~~ ✅ werkt, en vangt apps ongeacht hun uitvoerapparaat (fase 0).
- `Alt+Z` vs. NVIDIA-overlay: wie wint als beide actief zijn, en is het conflict betrouwbaar te detecteren?
- Echt exclusive-fullscreen games: blijft Desktop Duplication werken bij alt-tab/resolutiewissel?
- Laptops met twee GPU's (vrienden): capture-GPU ≠ encode-GPU → kopie tussen adapters.
- HDR-schermen: Desktop Duplication levert FP16 → tonemapping nodig (anders flets beeld).
- Vrienden zonder hardware-encoder → x264 kost FPS; dan lagere standaardwaarden.
- Niet-ondertekende exe → SmartScreen-waarschuwing ("Toch uitvoeren"); RegisterHotKey/Raw Input i.p.v. keyboard-hook om virusscanners niet te triggeren.
- Beschermde content (Netflix e.d.) wordt zwart: verwacht gedrag.
- FFmpeg + x264 = GPL; geen probleem voor gebruik tussen vrienden, wel bij een openbare release.
- Updates: virusscanner die het nieuwe bestand even vasthoudt tijdens vervangen → Velopack wacht/probeert opnieuw; testen met Windows Defender aan.

---

## 10. Auto-update (in v1)

**Doel:** Tim zet een nieuwe release op GitHub → bij de volgende start krijgen vrienden een popup → één klik en Clipt werkt zichzelf bij en start opnieuw. Nooit meer handmatig downloaden.

**Techniek: [Velopack](https://velopack.io)** (open-source .NET-bibliotheek, gemaakt voor precies dit):
- maakt ook de installer (`Clipt-Setup.exe`) → vervangt Inno Setup;
- installeert **per gebruiker** in `%LOCALAPPDATA%\Clipt` → updaten kan zonder admin/UAC-venster;
- leest GitHub Releases direct uit, downloadt alleen het verschil (delta-updates, kleiner);
- vervangt de bestanden terwijl Clipt dicht is en start daarna zelf opnieuw; mislukt het, dan blijft de oude versie staan.
- Eigen updater bouwen kan ook, maar dat is precies het foutgevoelige stuk (bestanden in gebruik, half-geüpdatete installaties) dat Velopack al oplost.

**Flow:**
1. Alleen als iemand het venster bewust opent: check op GitHub of er een nieuwere release is. De recorder checkt niet op de achtergrond (sinds 0.5.2).
2. Geen internet / GitHub onbereikbaar → stil overslaan, nooit een foutmelding.
3. Nieuwe versie → **popup**: "Nieuwe versie beschikbaar — Clipt 1.2.0 (je hebt 1.1.0)" met korte release-notes en de knoppen **Update** / **Later** en het **kruisje**. Niet tijdens een lopende export.
   - Versies overgeslagen? Dan staan de notes van alle gemiste versies onder elkaar, nieuwste bovenaan (`AppUpdate.NotesAsync`, uit de GitHub-API, max. 4 s wachten; lukt dat niet, dan alleen de nieuwste). Werkt bij updates vanaf 0.9.0. Dev-check: `--test-notes <map>`.
4. **Later** of **kruisje** → niets doen; de volgende keer dat het venster opent komt de popup terug.
5. **Update** → recorder en editor sluiten → nieuwe versie wordt op de achtergrond gedownload en geïnstalleerd (klein voortgangsvenster) → Clipt start opnieuw en meldt "Bijgewerkt naar 1.2.0".
6. Instellingen (`%APPDATA%\Clipt`) en clips worden nooit aangeraakt door een update.

**Release maken (Tim):** één script (`release.ps1 1.2.0`) dat bouwt, met Velopack verpakt en de release met release-notes op GitHub zet (via `gh`). Daarna is het klaar; vrienden krijgen de popup bij hun volgende start.

---

## Video-editor (compilaties) — gebouwd 2026-12-22
Feature request van een vriend: van meerdere clips één video maken. Apart sidebar-item; de simpele editor per clip blijft zoals hij is. Moet "lite" blijven; de recorder is niet aangeraakt.
- **Model** (`Media/Project.cs`): videosporen (hoogste met beeld wint) + audiosporen (gemixt). Stukken op één spoor overlappen nooit: plaatsen overschrijft. Beeld en geluid van een clip zijn gekoppeld (`Link`). Eén project, automatisch bewaard in `%APPDATA%\Clipt\project.json`.
- **Preview** (`ProjectPlayer`): audioklok is leidend, max. 2 decoders open (huidige + volgende alvast klaar). Alles wordt vrijgegeven bij het verlaten van de pagina.
- **Export** (`ProjectExporter`): per zichtbaar stuk een eigen ffmpeg-invoer, op exact aantal frames geknipt → concat; audio via amix. Grootste bronresolutie, max. 60 fps. 40 stukken 1080p: ~1,1 GB RAM in ffmpeg tijdens de export.
- **Clips** komen er in hun geheel in (mix-spoor); knippen/bijsnijden uit de simpele editor telt niet mee.
- **Dev-checks:** `--smoke <clip> <png> studio` en `--test-project <map> <clips…>`.
- **Effecten** (gebouwd 2026-12-26, `Media/Effects.cs`, `Views/EffectsPanel.cs`): paneel rechts van de preview, werkt op alle geselecteerde stukken, bewust zonder keyframes. Basis (snelheid 0,25–4×, fade-in/out beeld naar zwart of wit, volume, fade-in/out geluid), Kleur (looks, helderheid, contrast, verzadiging, vignet, bioscoopbalken), Zoom (tot 400 %, verschuiven, spiegelen), Tekst. Fades ook te slepen met de stippen op een geselecteerd stuk.
  - Preview en export gebruiken dezelfde bron: kleur = één matrix (export: als LUT via `lut3d`), tekst/vignet/balken = één doorzichtige afbeelding (export: `overlay`). `--test-effects <map> <clip> [muziek]` vergelijkt beide per effect (beeld en geluid).
  - Snelheid schuift alles erna mee (`Project.SetSpeed`); toonhoogte verandert mee. Muziek komt op een audiospoor zonder bijbehorend videospoor, stopt bij het einde van de video met een fade-out en start op 50 %.
  - Kleurstappen maken van het beeld soms full range; daarom na elke stap `color_ranges=tv`.
  - **Overvloeien (crossfade)**, 0–3 s, hoort bij het tweede stuk (`ProjectItem.Cross`, `Project.SetCross`/`CrossOf`): de stukken overlappen echt. Het vorige stuk eindigt zoveel eerder, alles erna schuift naar links, en tijdens het overvloeien speelt het vorige door voorbij zijn einde. Terug naar 0 zet alles terug; een fade-out/fade-in op die las vervalt. Stukken uit elkaar halen haalt de crossfade weg.
- **Later:** beeld-in-beeld, toonhoogte behouden bij andere snelheid, tekst met eigen begin/eind, meerdere projecten.
- **Opruimen:** automatisch opruimen slaat clips over die in `project.json` staan; is het project onleesbaar, dan wordt er niets verwijderd (`ClipStorage.ProjectClips`).
- **Let op in filtergrafen:** nooit een oneindige bron (`apad`, `anullsrc`, `color`) alleen met `trim` afkappen: onder belasting stopte ffmpeg dan soms nooit. Altijd een eigen einde geven (`whole_dur`, `d=`) en `-t` op de uitvoer.
