# Fase 0 — proeven (spikes)

Weggooicode om de grootste risico's te testen vóór de echte bouw. Niet bedoeld als basis voor de app.
Gemeten op Tims pc: Windows 10 22H2 (19045), RTX 4080 SUPER, 7800X3D. Hoofdscherm 2560×1440, tweede scherm 1920×1080.

Bouwen: `D:\dotnet\dotnet.exe build spikes\<Project> -c Release` (met `DOTNET_CLI_HOME`/`NUGET_PACKAGES`/`TEMP` op D:, zie memory).
FFmpeg: de shared DLL's van FFmpeg 9.0.1 (Gyan, via winget) worden via PATH gevonden. FFmpeg.AutoGen 9.0.1.1.

## 0.1 Schermopname → NVENC → ringbuffer (`CaptureEncode`) — ✅ werkt

DXGI Desktop Duplication → D3D11 VideoProcessor (2560×1440 → 1920×1080, BGRA → NV12, op de GPU) → `h264_nvenc` met D3D11-frames (geen kopie naar de CPU) → MPEG-TS-segmenten van 2 s → clip = segmenten remuxen naar MP4.

| Meting (bureaublad, 1080p60, 20 Mbps) | Resultaat |
|---|---|
| Frames | 600/600 in 10 s, 0 te laat |
| Werk per frame | 0,17 ms gemiddeld (async NVENC) |
| CPU | 0,2–0,3 % van de machine |
| Clip opslaan (remux, incl. start ffmpeg.exe) | 114 ms |
| Beeld | klopt: kleuren BT.709 tv-range, schaal goed |

**RAM (Taakbeheer = privé-werkset):**

| Stap | Taakbeheer | Werkset |
|---|---|---|
| .NET alleen | 4 MB | 24 MB |
| + FFmpeg geladen | 16 MB | 38 MB |
| + D3D11-device (NVIDIA-driver) | 24 MB | 62 MB |
| + NVENC open, standaard-instellingen | 56→**~200 MB** werkset | |
| + NVENC `surfaces=4:bf=0` (gekozen) | **65 MB** | 110 MB |
| + NVENC `surfaces=2:bf=0:delay=0` | 53 MB | 98 MB |

**Conclusies:**
- Het meeste geheugen is NVIDIA-driver + NVENC, niet .NET. Realistisch doel: **~65 MB in Taakbeheer** (plan zei < 50 MB).
- Standaard-NVENC-instellingen verdubbelen het RAM-gebruik → altijd `surfaces=4`, `bf=0`.
- `delay=0` scheelt nog ~10 MB, maar maakt encoderen synchroon (4,4 ms per frame i.p.v. 0,17 ms) → niet doen.
- Mogelijke besparing later: een kleinere eigen FFmpeg-build (nu de "full build", +12 MB).
- Nog niet gedaan: muiscursor tekenen (Desktop Duplication levert die los aan).

## 0.2 Audio (`AudioLoopback`) — ✅ werkt (Discord-met-stemmen nog testen)

Process loopback (`VAD\Process_Loopback`) werkt op Windows 10 19045. **Vereist de vlag `AUDCLNT_STREAMFLAGS_LOOPBACK`**, anders `AUDCLNT_E_INVALID_STREAM_FLAG`. Formaat 48 kHz stereo float via `AUTOCONVERTPCM` gaat goed.

Test met een 440 Hz-toon uit een hulpproces (−26 dBFS):

| Stroom | Dekking | 440 Hz | Betekenis |
|---|---|---|---|
| alles (endpoint loopback) | 100 % | −39 dB | toon zit erin |
| desktop zonder Discord | 100 % | −39 dB | toon zit erin, Discord niet |
| alleen Discord | 100 % | stil | geen call bezig → stilte |
| alleen toonproces | 100 % | −39,5 dB | **include werkt**: alleen de toon |
| alles behalve toonproces | 100 % | −62 dB | **exclude werkt**: toon 22 dB weg, rest blijft |
| mic | 100 % | — | werkt |

- Process loopback levert ook bij stilte continu data → geen gaten opvullen nodig.
- RAM: ~33 MB werkset voor 6 tegelijke streams.

## 0.3 Hotkey (`HotkeyCheck`) — ✅ registreren werkt

`RegisterHotKey(Alt+Z)` lukt. Bij Tim draait de NVIDIA-overlay niet (alleen `nvcontainer`/`NVDisplay.Container`), dus geen conflict.

## Resultaten tests door Tim (2026-12-10)

### Game (`test-game.cmd`, Topside, 30 s)
- 1781/1800 frames, 19 te laat; één hapering van 320 ms. Tijdens de test werd gewisseld tussen fullscreen (borderless) en windowed; opname bleef gewoon doorlopen (0× access-lost). De hapering valt vrijwel zeker op zo'n wissel.
- Game draaide op ~200 fps (5992 nieuwe desktopframes in 30 s); opname bleef 0,34 ms per frame, 0,5 % CPU, 68 MB in Taakbeheer.
- Beeld van de clip klopt (contactsheet bekeken). Nog niet getest: echte exclusive fullscreen en een game met anti-cheat.

### Discord (`test-discord.cmd`, 15 s in een call)
- `discord-only` had geluid (≈ −43 dB), `desktop-excl-discord` bevatte géén Discord (correlatie 0,01) → Discord apart opnemen werkt, ook al gaat Discord via SteelSeries Sonar (Chat-kanaal).
- `all-endpoint-loopback` (standaard-uitvoerapparaat) was digitaal stil terwijl Discord wél klonk → **process loopback vangt apps ongeacht hun uitvoerapparaat** (open vraag uit het plan: beantwoord).
- ⚠️ **Probleem: je eigen mic zat ook in het desktopspoor** (correlatie 0,95 met het mic-spoor, 1 ms vertraging).
  Oorzaak (via `AudioLoopback --sessions 1`): **SteelSeries Sonar** pakt de HyperX Quadcast, bewerkt het geluid en *speelt het af* naar het virtuele apparaat "Sonar - Microphone" (zo maakt Sonar een virtuele mic). Voor Windows is dat gewoon een app die geluid afspeelt, dus "alles behalve Discord" neemt het mee. Hetzelfde gebeurt bij NVIDIA Broadcast, Voicemeeter en VB-Cable-opstellingen.
  Gevolg: met de v1-aanpak (één exclude op Discord) staat bij Sonar-gebruikers hun eigen stem dubbel in elke clip.
  Oplossing: desktopspoor per app opbouwen (include per proces met een audiosessie), met een ingebouwde lijst "audio-routers" die nooit mee mogen: `SteelSeriesSonar`, `NVIDIA Broadcast`, `voicemeeter*`, `audiodg`, en Discord apart. Dat is de motor van "apps uitsluiten"; alleen de instellingen-UI blijft voor later.
- Audiosessies op Tims pc: standaard-uitvoer = "Sonar - Gaming", standaard-mic = "Sonar - Microphone"; de eindmix naar de Arctis Nova Pro loopt via `audiodg`.

### Hotkey (`test-hotkey.cmd`)
- ✅ Alt+Z kwam elke keer binnen, ook in de game; de game deed er zelf niets mee.

## Nog te testen door Tim (op de pc, met game/Discord)

| Script | Wat | Waar letten we op |
|---|---|---|
| `test-game.cmd` | 30 s opnemen terwijl je een game speelt (start na 10 s) | "skipped-late" moet ~0 zijn; `out\game\clip.mp4` bekijken: beeld goed, geen zwarte frames, geen haperingen; liefst één borderless én één fullscreen game, en een game met anti-cheat |
| `test-discord.cmd` | 15 s audio in een Discord-call waarin iemand praat | `discord-only` heeft geluid, `desktop-excl-discord` niet die stemmen; luister de WAV's in `out\discord\` |
| `test-hotkey.cmd` | Alt+Z indrukken in een game | ziet hij elke druk, en doet de game niets geks met Alt+Z |

Ook nog open (niet op Tims pc te testen): laptops met twee GPU's, HDR-schermen, AMD/Intel-encoders (bij vrienden).

## Fps-teller en hardwarestatistieken (2026-12-27, `HardwareStats`)
Draaien: `dotnet run -c Release -- 10` (alle waarden, 10 s) of `-- fps [second]` (klein testvakje op bekende snelheden). Alles als gewone gebruiker, zonder adminrechten.

**Fps** — schermopname (Desktop Duplication) telt zelf mee via `AccumulatedFrames`, die de recorder al binnenkrijgt. Geen extra kosten, niets aan de game.

| Getekend | 30 | 60 | 97 | 144 | 200 | 400 |
|---|---|---|---|---|---|---|
| Geteld (240 Hz-scherm, 78 beelden/s opgehaald) | 32 | 60 | 97 | 145 | 201 | 238 |

- Grens: nooit hoger dan de verversingssnelheid van het scherm. Alles wat op dat scherm beweegt telt mee (één totaal); bij een schermvullende game is dat de game. Nog niet getest met een echte game naast diens eigen teller, of in echte exclusive fullscreen.
- Echte game-fps erboven kan alleen met ETW (zoals PresentMon): "Toegang geweigerd" zonder admin of lidmaatschap van de groep "Performance Log Users" (eenmalig admin + opnieuw aanmelden).

**Hardware** — uitlezen kost ± 0,2 ms per keer.
- CPU %: `GetSystemTimes` ✅ · RAM % en GB: `GlobalMemoryStatusEx` ✅
- GPU-temperatuur: `D3DKMTQueryAdapterInfo` (type 62) ✅, niet merkgebonden; op de RTX 4080 SUPER gelijk aan NVML (40 °C). AMD/Intel niet getest.
- GPU %: NVIDIA via `nvml.dll` uit de driver ✅; anders de Windows-teller "GPU Engine" (zelfde bron als Taakbeheer; later in de recorder getest: 17 % waar NVML 12–15 % gaf). VRAM ook via NVML.
- **CPU-temperatuur ❌:** geen thermal-zone-teller en geen ACPI-waarde op Tims pc. Kan alleen met een kerneldriver: WinRing0 wordt door Defender gemarkeerd, PawnIO is door FACEIT geblokkeerd geweest. Niet doen: risico met anti-cheat, en admin nodig.

Valkuil: twee schermen tegelijk uitlezen vanuit één programma liep vast; één scherm (zoals de recorder) werkt.
