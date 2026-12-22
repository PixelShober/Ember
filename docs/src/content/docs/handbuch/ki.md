---
title: KI-Modul
description: Diesen Rechner für Wake-on-LAN freischalten, llama.cpp mit CUDA installieren, Modelle laden oder vom PC nehmen, llama-server starten und Pi anbinden.
---

![KI-Seite](../../../assets/screens/ai-de-light.png)

KI ist ein erweitertes Modul, genau wie Energie. Den Tab sieht nur, wer eine Rolle mit dem Modul `ai` hat (siehe [Berechtigungen](/Ember/handbuch/berechtigungen/)). <kbd>Strg</kbd> + <kbd>E</kbd> blendet ihn aus und wieder ein, Ember merkt sich das.

Die Freigabe ordnet nur die Oberfläche. Ember ist Open Source und läuft mit deinen Rechten, eine Sicherheitsgrenze ist das also nicht.

## Wake-on-LAN für diesen Rechner

Die erste Karte richtet diesen Rechner so ein, dass er sich aus dem ausgeschalteten Zustand (S5) wecken lässt. Andere Rechner weckt Ember nicht. Den Zielzustand hat Ember von einem Dell übernommen, auf dem das funktioniert: Dock mit Realtek-USB-Netzwerkkarte, dazu der Intel-I226-Anschluss im Gerät.

Für jeden kabelgebundenen Adapter prüft Ember:

| Einstellung | Ziel | Pflicht? |
|---|---|---|
| Bei Magic Packet aufwecken (`*WakeOnMagicPacket`) | an | ja |
| Wecken aus „Herunterfahren“ (`S5WakeOnLan` bei Realtek, `WakeOnMagicPacketFromS5` bei Intel, `EnablePME` bei älteren Intel-Treibern) | an | ja, falls der Treiber sie kennt |
| Gerät darf den Computer aktivieren (`powercfg /devicequery wake_armed`) | ja | ja |
| Bei Musterübereinstimmung aufwecken, Wake on link change | an | nein, Hinweis |
| WoL-Linkgeschwindigkeit | 10 Mbit/s zuerst | nein, Hinweis |

Dazu kommt der Windows-Schnellstart. Er muss aus sein, sonst fährt Windows nicht richtig herunter, und die Netzwerkkarte bekommt das Magic Packet nicht mit. Energiesparfunktionen wie EEE oder Green Ethernet lässt Ember in Ruhe, WOL braucht sie nicht.

„Zielzustand herstellen“ setzt alles mit einer einzigen Abfrage nach Adminrechten. Manche Treiber, etwa Realteks USB-Netzwerkkarten, führen `S5WakeOnLan` nur als Registry-Wert ohne Eintrag unter „Erweitert“. Den schreibt Ember dann direkt in den Registry-Schlüssel des Adapters, beim Zurücksetzen kommt dort der Wert von vorher hin. Die Netzwerkverbindung ist dabei ein paar Sekunden weg. „Auf Standard zurücksetzen“ stellt die Treiber-Standardwerte wieder her, schaltet den Schnellstart ein und nimmt die Weck-Erlaubnis nur dort zurück, wo Ember sie selbst erteilt hat.

Die MAC-Adresse jedes Adapters lässt sich kopieren, für das Werkzeug, mit dem du den Rechner später weckst. Bei einem Dock mit MAC-Pass-Through ist das die Adresse, die Windows beim Dock-Adapter anzeigt.

:::caution[BIOS-Änderungen]
Das BIOS prüft Ember nicht. Bei Dell:

- „Wake on LAN“ einschalten
- „Wake on Dell USB-C Dock“ einschalten
- „MAC Address Pass-Through“ einschalten, wenn du über das Dock weckst
- „Deep Sleep Control“ ausschalten
:::

## Grafikkarte

Ember zeigt, was `nvidia-smi` meldet: Modell, Treiber, CUDA-Version, Speicher, Leistungsaufnahme und Temperatur. Ändern kann Ember hier nichts, Leistungsgrenzen bleiben Sache des Treibers.

## llama.cpp

„Neueste Version installieren“ holt das neueste Release von [ggml-org/llama.cpp](https://github.com/ggml-org/llama.cpp), das einen Windows-Build hat. Das „neueste“ Release von llama.cpp ist oft eines ohne Programmdateien, die Builds (`b12110` und so weiter) erscheinen als Vorabversionen. Ember sucht deshalb in den letzten 15 Releases. Die Variante:

- **CUDA**, wenn eine NVIDIA-Karte da ist. Ember nimmt den neuesten CUDA-Build innerhalb der Hauptversion, die dein Treiber kann: Ein Treiber mit CUDA 13.2 bekommt den 13.4-Build, ein Treiber mit CUDA 12.x den 12.4-Build. CUDA-13-Builds brauchen einen NVIDIA-Treiber ab Version 580.
- **Vulkan** für andere Grafikkarten.
- **CPU**, wenn es keine taugliche GPU gibt.

Bei CUDA lädt Ember zwei Zips, das Programm (`llama-bXXXXX-bin-win-cuda-13.x-x64.zip`) und die CUDA-Laufzeit (`cudart-llama-bin-win-cuda-13.x-x64.zip`). Beide prüft es gegen die SHA-256 von GitHub und entpackt sie in denselben Ordner. Danach läuft `llama-server --list-devices`: Bei CUDA muss dort `CUDA0` mit deiner Karte stehen, sonst bricht die Installation mit einem Hinweis zum Treiber ab.

Hast du schon einen llama.cpp-Ordner, der funktioniert (etwa `C:\llama` aus der Anleitung), nimmt „Vorhandenen Ordner verwenden“ ihn. Ember startet llama-server dann von dort.

Vor jedem Start fragt Ember `llama-server --list-devices` ab. Hat der Rechner eine NVIDIA-Karte und der Build sieht sie nicht, startet Ember gar nicht erst. Sonst liefe das Modell stumm auf der CPU, etwa mit einem Fünftel der Geschwindigkeit. Ins Log schreibt Ember dazu Ordner, CUDA-Dateien (`cudart64_*.dll`, `cublas64_*.dll`) und gefundene Geräte.

Du kannst die Variante auch fest einstellen. Jede Version landet in einem eigenen Ordner unter `C:\Ember\llama.cpp`. Die zwei neuesten bleiben liegen, zwischen ihnen schaltest du mit „Verwenden“ um.

### Quelle: offiziell oder mit PR #33682

Neben der Variante wählst du die Quelle:

- **offiziell (ggml-org)**: die Releases von llama.cpp, wie oben beschrieben.
- **mit PR #33682**: das offizielle Windows-Release desselben Builds, nur mit einem anderen CUDA-Backend (`ggml-cuda.dll`). Das stammt aus dem noch offenen Pull Request [ggml-org/llama.cpp#33682](https://github.com/ggml-org/llama.cpp/pull/33682). Er macht das Schreiben mit einem **q8_0-KV-Cache** bei langem Kontext deutlich schneller, laut PR bei rund 131K Kontext etwa 64 → 98 Token/s auf Ada/Ampere. Davon profitiert Qwen4, das Ember immer mit q8_0 startet. Bei kurzem Kontext merkst du kaum etwas, das Einlesen des Prompts beschleunigt der PR nicht.

Die PR-Builds baut der Workflow `llama.cpp mit PR #33682` in Embers GitHub Actions jeden Tag: Er nimmt das neueste offizielle Windows-Release mit CUDA 13.5, baut `ggml-cuda.dll` aus demselben Stand plus PR-Patch, mit denselben Einstellungen wie llama.cpp selbst, und veröffentlicht beides als Vorab-Release `llama-b…-pr33682` in Embers Repository. Ember installiert es in einen eigenen Ordner, etwa `C:\Ember\llama.cpp\b13041+pr33682-cuda`, und zeigt es mit dem Zeichen „PR #33682“. Es gibt sie nur für CUDA.

Builds beider Quellen bleiben nebeneinander liegen, je die zwei neuesten. Mit „Verwenden“ schaltest du zwischen offiziell und PR um, gleichzeitig laufen lassen geht nicht: Zwei Server mit je rund 20 GB Modell passen nicht in 24 GB VRAM. Wird der PR gemergt, baut der Workflow nichts mehr. Dann steckt die Änderung im offiziellen Build, und du stellst die Quelle zurück auf „offiziell“.

Ob es so weit ist, zeigt Ember unter der Quellenwahl. Dazu fragt es beim Öffnen der Seite bei GitHub nach, höchstens alle sechs Stunden:

- **PR #33682 offen**: weiter mit den PR-Builds.
- **PR #33682 gemergt**, noch ohne offiziellen Build: Die Änderung ist in llama.cpp, aber noch in keinem Windows-Release für deinen Rechner. Ember fragt dann stündlich nach.
- **PR #33682 gemergt** mit Build-Nummer: Der neueste offizielle Build enthält den Merge, das prüft Ember über den Merge-Commit. Mit „Auf ‚offiziell‘ wechseln“ stellst du die Quelle um und installierst dann den offiziellen Build.
- **PR #33682 geschlossen**: ohne Merge zu. Neue PR-Builds gibt es dann nicht mehr, die installierten laufen weiter.

Steht die Quelle auf „offiziell“, zeigt Ember die Zeile nur, wenn sich am PR etwas getan hat.

Der Knopf rechts zeigt den Stand: **grün** („Neueste Version installiert“), wenn die aktive Version die neueste für diesen Rechner ist, **orange** („Update auf b…“), wenn es eine neuere gibt. Welche die neueste ist, fragt Ember höchstens einmal pro Stunde bei GitHub nach, passend zu Variante und CUDA-Version. Ohne Netz bleibt der Knopf beim normalen „Neueste Version installieren“.

## Modelle

Eingebaut sind vier Modelle für 24 GB VRAM. Sie liegen nebeneinander in `C:\Ember\Models`, gewechselt wird unter llama-server (siehe unten).

- **Qwen3.8-27B** aus der Anleitung, als `Qwen3.8-27B-UD-Q4_K_XL.gguf` von Unsloth (etwa 17,6 GB). Es bringt Tool-Call-Parser für MCP mit und einen MTP-Kopf, der das Generieren beschleunigt.
- **Inkling 2 Mini** von Thinking Machines, als `Inkling-2-Mini-IQ4_NL.gguf` von [ggml-org](https://huggingface.co/ggml-org/Inkling-2-Mini-GGUF) (etwa 17,6 GB). Ein Mixture-of-Experts-Modell mit 26,4 Mrd. Parametern, davon 3,4 Mrd. aktiv pro Token, das seine Schichten mehrfach durchläuft. Es braucht llama.cpp ab `b12600`, also vor dem ersten Start „Neueste Version installieren“. Die GGUFs im Hauptordner von Unsloth laufen nur mit deren llama.cpp-Fork, deshalb nimmt Ember die von ggml-org.
- **Muse Glimmer 1.5** von Meta, als `Muse-Glimmer-1.5-30B-UD-Q4_K_XL.gguf` von [Unsloth](https://huggingface.co/unsloth/Muse-Glimmer-1.5-30B-GGUF) (15,7 GB). Ein dichtes 30B-Modell für Coding und Agenten, das auch Bilder liest. Die Datei enthält Metas eigene, für 4 Bit nachtrainierte Gewichte. Dazu lädt Ember den DFlash-2-Drafter (1,9 GB, siehe [llama-server](#llama-server)) und das Bild-Modell (1,7 GB). Es braucht einen offiziellen llama.cpp-Build ab `b13580`: Ältere kennen das Bild-Modell nicht oder brechen bei Tool-Aufrufen öfter ab. Die Builds „mit PR #33682“ sind dafür zu alt.

Zu Qwen gehört das Bild-Modell `mmproj-F16.gguf` (Vision-Projektor). Ember lädt es mit und legt es als `Qwen3.8-27B-UD-Q4_K_XL.mmproj-F16.gguf` daneben. llama-server startet dann mit `--mmproj`, und das Modell liest auch Screenshots und Bilder. Fehlt es bei einem schon geladenen Modell, holt „Bild-Modell laden“ es nach. Bei einer Datei vom PC nimmt Ember eine `mmproj*.gguf` aus demselben Ordner, die mit dem Namen des Modells oder mit `mmproj` anfängt. Den Projektor eines anderen Modells nimmt es nie. Für Inkling lädt Ember noch keinen Projektor. Legst du einen als `Inkling-2-Mini-IQ4_NL.mmproj-….gguf` daneben, liest Inkling auch Bilder.

Daneben ist **Qwen4-35B-A3B** eingebaut, ein Mixture-of-Experts-Modell: 35B Parameter, davon rund 3B aktiv pro Token. Ember nimmt Unsloths `UD-IQ4_XS`, das Unsloth für 24-GB-Karten empfiehlt. Es besteht aus zwei Dateien, zusammen etwa 32 GB:

| Datei | Größe | liegt |
|---|---|---|
| `Qwen4-35B-A3B-UD-IQ4_XS-00001-of-00002.gguf` | 20,5 GB | im VRAM (bei großem Kontext teils im RAM, siehe unten) |
| `Qwen4-35B-A3B-UD-IQ4_XS-00002-of-00002.gguf` | 11,5 GB | N-Gramm-Tabelle („Engram“), bleibt auf der CPU-Seite, llama.cpp liest sie bei Bedarf von der SSD |

Ember lädt beide nacheinander, prüft beide gegen die SHA-256 von Hugging Face und zählt das Modell erst als geladen, wenn beide da sind. Das Löschen nimmt beide. Gestartet wird mit der ersten Datei, die zweite findet llama.cpp daneben. Den MTP-Kopf hat das Modell eingebaut. Das Bild-Modell (`mmproj-F16.gguf`, 0,9 GB) läuft bei Qwen4 auf der CPU (`--no-mmproj-offload`), damit es dem Kontext keinen VRAM wegnimmt. Bilder lesen dauert dadurch etwas länger.

Ein Modell kommt auf zwei Wegen in die Liste:

- **Download**: eine direkte Adresse, meist von Hugging Face (`…/resolve/main/datei.gguf`). Ember lädt nach `C:\Ember\Models`, über px, und setzt nach einem Abbruch fort. Steht eine SHA-256 dabei, prüft Ember sie.
- **Datei auf dem PC**: „Datei auf dem PC wählen“ nimmt eine GGUF-Datei, die schon irgendwo liegt, auch auf einem Netzlaufwerk. Ember lädt nichts herunter und löscht die Datei nie. Das Kreuz nimmt sie nur aus der Liste.

Die Team-Konfiguration kann Modelle vorgeben, mit Download-Adresse oder mit Pfad (siehe [Team-Konfiguration](/Ember/handbuch/team-konfiguration/#models)).

## llama-server

Du wählst Modell, Kontext-Profil und Port, der Rest folgt der Anleitung. Die Profile heißen bei jedem Modell gleich, ihre Größen hängen vom Modell ab.

**Qwen3.8-27B** (voreingestellt: lang):

| Profil | Kontext | KV-Cache | MTP |
|---|---|---|---|
| standard | 96K (98.304 Token) | q8_0 | an |
| lang | 160K (163.840 Token) | q4_0 | an |
| max | 256K (262.144 Token) | q4_0 | aus |

**Qwen4-35B-A3B** (voreingestellt: standard):

| Profil | Kontext | KV-Cache | MTP | Speicher |
|---|---|---|---|---|
| standard | 128K (131.072 Token) | q8_0 | an | Cache etwa 1,7 bis 2,1 GB, Gewichte im VRAM |
| lang | 192K (196.608 Token) | q8_0 | an | Cache etwa 2,5 bis 3,1 GB, einige Experten wandern in den RAM |
| max | 256K (262.144 Token) | q8_0 | aus | Cache etwa 3,3 bis 4,2 GB, mehr Experten im RAM |

Qwen4 braucht pro Token wenig Cache: Nur 10 der 40 Schichten haben volle Attention, mit je zwei KV-Köpfen. Bei q8_0 sind das etwa 10,6 KiB pro Token, dazu ein kleiner Indexer- und MTP-Anteil. Die Werte in der Tabelle sind gerechnet, nicht gemessen: Was wirklich passt, zeigt die Prüfung nach dem Start. Ember nimmt bei Qwen4 immer q8_0. Die Qualität bleibt praktisch wie bei f16, und genau diesen Cache beschleunigt PR #33682. Mit 128K bleiben nach 100K Eingabe noch rund 28K für Denken und Antwort.

Qwen3.8 startet in jedem Profil mit `-ngl 99` (alle Schichten auf die GPU). Bei Qwen4 lässt Ember `-ngl` weg. Dann verteilt llama.cpp die Gewichte selbst (`--fit`, in llama.cpp voreingestellt): Es hält 1 GB VRAM frei und legt, wenn der Kontext nicht mehr daneben passt, die Experten einzelner Schichten in den RAM. Das kostet etwas Tempo, ist aber kontrolliert. Ohne `--fit` würde der Treiber stattdessen unbemerkt in den gemeinsamen GPU-Speicher von Windows auslagern, und das wäre viel langsamer. Bei 32 GB RAM ist dafür Platz, weil die N-Gramm-Tabelle dank `--load-mode mmap --lazy-mode on` von der SSD gelesen wird und nicht dauerhaft im RAM liegt. Wie viel wo liegt, zeigt die Prüfung unter „Gewichte“.

Dazu kommen in jedem Profil `-fa on`, `--jinja` und `--parallel 1` sowie der KV-Cache des Profils (`-ctk`, `-ctv`). Was das Modell selbst braucht, hängt Ember an. Bei Qwen3.8 sind das die Sampling-Werte (`--temp 1.0 --top-p 0.95 --top-k 20 --min-p 0.0`), `reasoning_effort` medium und, wo das Profil es erlaubt, MTP (`--spec-type draft-mtp --spec-draft-n-max 2`). Bei Qwen4 dieselben Sampling-Werte (Denk-Modus), dazu `--load-mode mmap --lazy-mode on` und `--no-mmproj-offload`. Unter „Weitere Argumente“ kommt dazu, was du sonst noch willst. Es steht am Ende und gewinnt deshalb.

**Inkling 2 Mini** (voreingestellt: lang):

| Profil | Kontext | KV-Cache | Batch (`-ub`) |
|---|---|---|---|
| standard | 32K (32.768 Token) | q8_0 | 512 |
| lang | 64K (65.536 Token) | q8_0 | 256 |
| max | 128K (131.072 Token) | q8_0 | 128 |

Inkling liegt wie Qwen3.8 ganz im VRAM (`-ngl 99`) und hat kein MTP. Ember hängt an: `--temp 1.0 --top-p 1.0 --top-k 0 --min-p 0.0` und `reasoning_effort` low. Warum:

- **Sampling**: Thinking Machines gibt nur `temperature` 1.0 vor, Unsloth ergänzt `top_p` 1.0, `top_k` 0 und `min_p` 0. Niedrigere Temperaturen machen die Antworten laut den Anleitungen schlechter.
- **reasoning_effort low**: Inkling denkt immer, auch bei `none`. Laut Modellkarte verrennt es sich gerade beim Debuggen gern in langen Gedankenschleifen. In Pi stellst du die Stufe selbst ein (siehe [Pi](#pi)), der Wert hier gilt für die Weboberfläche und andere Programme.
- **Weniger Kontext, kleinere Batches**: llama.cpp baut für Inklings relative Positionen eine Tabelle, die mit Kontext mal Batchgröße (`-ub`) wächst. Bei 128K und dem Standard-Batch von 512 wären das gut 12 GB zusätzlich. Die Profile tauschen deshalb Kontext gegen Batchgröße und landen alle bei etwa 20 GB. Kleinere Batches lesen lange Prompts langsamer ein, „standard“ ist also das schnellste Profil.
- **max ist ein Versuch**: Ältere llama.cpp-Builds brachen bei Prompts über etwa 80K Token ab. Bei Problemen erst llama.cpp aktualisieren, sonst „lang“ nehmen.
- Der KV-Cache bleibt bei q8_0: Inklings Speicher geht vor allem in die Tabelle, ein kleinerer Cache bringt wenig.

**Muse Glimmer 1.5** (voreingestellt: standard):

| Profil | Kontext | KV-Cache | DFlash-2-Drafter | VRAM etwa |
|---|---|---|---|---|
| standard | 128K (131.072 Token) | q8_0 | an | 21 GB |
| lang | 256K (262.144 Token) | q8_0 | an | 22 GB |
| max | 512K (524.288 Token) | q8_0 | aus | 22 GB |

Glimmer liegt ganz im VRAM (`-ngl 99`). Der Wert für „standard“ ist auf einer RTX 4090 gemessen, die anderen beiden sind daraus gerechnet. Ember hängt an: `--temp 1.0 --top-p 0.95 --top-k 64 --min-p 0.0` und `reasoning_effort` high. Warum:

- **Sampling**: `temperature`, `top_p` und `top_k` gibt Meta so vor.
- **reasoning_effort high**: Meta empfiehlt high oder xhigh für Coding und Agenten. Ohne Vorgabe nimmt das Modell xhigh und denkt deutlich länger. In Pi stellst du die Stufe selbst ein.
- **Drafter statt MTP**: Glimmer hat keinen MTP-Kopf. Meta liefert dafür ein kleines Zusatzmodell, das ganze Blöcke von Token vorschlägt (`--spec-draft-model … --spec-type draft-dflash2 --spec-draft-n-max 7`). Auf einer RTX 4090 stieg das Tempo damit von etwa 53 auf rund 100 Token/s.
- **q8_0**: Nur 13 der 52 Schichten sehen den ganzen Kontext, der Cache kostet deshalb nur rund 7 KiB pro Token. Kleinere Formate sparen hier kaum etwas.

:::caution[Drafter ist noch jung]
Mit dem Drafter gibt es offene Fehlerberichte: Abstürze unter Windows mit CUDA ([#35476](https://github.com/ggml-org/llama.cpp/issues/35476)) und vereinzelt kaputte Tool-Aufrufe auf dem Mac ([#35393](https://github.com/ggml-org/llama.cpp/issues/35393)). Andere Windows-Tests liefen sauber durch. Passiert dir so etwas, nimm „max“. Das läuft ohne Drafter, stabiler und etwa halb so schnell.
:::

**Zwischen Modellen wechseln**: Server stoppen, oben das andere Modell wählen, „Server starten“. Ein Modell von 17 bis 20 GB ist von der SSD in wenigen Sekunden geladen. Zwei zugleich passen nicht in 24 GB. Die Wahl gilt auch für Pi und das Startskript (llama.json).

Der Server lauscht nur auf `127.0.0.1`. Sobald das Modell geladen ist, zeigt Ember die Prüfung aus der Anleitung:

Unter „Letzte Fehlermeldung“ zeigt Ember nur Fehler. Warnungen wie `common_fit_params: failed to fit params to free device memory: n_gpu_layers already set by user to 99, abort` bleiben im Log: llama.cpp passt die Schichten nur selbst an, wenn niemand `-ngl` vorgibt, und Ember gibt `-ngl 99` vor. Der Server läuft trotzdem normal.

- **Grafikkarte**: welche GPU llama-server nutzt. Ember liest das aus dem Log und fragt zusätzlich `nvidia-smi`, ob `llama-server.exe` auf der NVIDIA rechnet. Neuere llama.cpp-Versionen schreiben die Gerätezeilen nicht mehr zuverlässig ins Log, `nvidia-smi` ist deshalb die eigentliche Antwort. Rechnet ein CUDA-Build trotzdem auf der CPU, oft weil die CUDA-Laufzeit fehlt, warnt Ember. Einen CUDA-Build ohne `cudart64_*.dll` und `cublas64_*.dll` startet Ember gar nicht erst. Er steht in der Liste mit dem Hinweis „unvollständig“ und dem Knopf „Neu installieren“. Ist „Server starten“ aus, steht der Grund daneben: kein llama.cpp, ein unvollständiger Build oder noch kein Modell.
- **Gewichte**: wie viel des Modells im VRAM liegt und wie viel im RAM, aus den Zeilen `… model buffer size` im Log. Bei Qwen4 sind im RAM-Wert immer die rund 11 GB der N-Gramm-Tabelle enthalten. Wächst er in einem größeren Profil, sind das Experten, die llama.cpp aus dem VRAM genommen hat.
- **Schichten auf der GPU**: steht im Log „offloaded X/Y layers to GPU“, zeigt Ember das an. Sind es nicht alle, rechnet ein Teil auf der CPU.
- **Tempo**: Token pro Sekunde beim Lesen des Prompts und beim Schreiben der Antwort, aus der letzten Anfrage.
- **Freier VRAM**: Mindestens 0,5 bis 1 GB sollten frei bleiben. Sonst ein kleineres Profil nehmen.

„Weboberfläche öffnen“ zeigt die eingebaute Chat-Seite von llama.cpp. Einen Server, den Ember selbst gestartet hat, stoppt Ember beim Beenden mit.

## llama-server ohne Ember starten

Wie bei px richtest du llama einmal in Ember ein und musst Ember danach nicht mehr öffnen. Modell und Profil, die du oben auswählst, gelten sofort, auch ohne „Server starten“. Ember schreibt sie zusammen mit dem llama.cpp-Build, dem Port und allen Argumenten nach `C:\Ember\llama.cpp\llama.json`. Daraus starten pi und das Startskript den Server genau so, wie Ember es tun würde.

**Über pi.** Nach „Mit llama-server verbinden“ in der Pi-Karte legt Ember die pi-Erweiterung `ember-llama.ts` in `%USERPROFILE%\.pi\agent\extensions` ab. Öffnest du pi mit dem lokalen Modell, passiert Folgendes:

1. Läuft llama-server schon, legt pi gleich los.
2. Sonst startet die Erweiterung ihn unsichtbar im Hintergrund. Unten in pi steht „llama lädt …“.
3. Schickst du vorher schon eine Nachricht, wartet pi, bis das Modell geladen ist.
4. Der Server läuft weiter, wenn du pi schließt. Der nächste Start geht dann sofort.

In pi gibt es dazu den Befehl `/llama`: ohne Zusatz zeigt er den Stand, `/llama start` startet den Server, `/llama stop` beendet ihn und gibt den Grafikspeicher frei. Das Log des Servers steht in `C:\Ember\Logs\llama-server.log`. Bricht der Start ab, zeigt pi die letzte Fehlerzeile daraus.

**Über das Startskript.** `C:\Ember\llama.cpp\llama-server starten.cmd` startet den Server in einem Konsolenfenster, zum Beispiel im Terminal von VS Code oder über das Startmenü unter „llama-server (Ember)“. Strg+C beendet ihn. Läuft schon einer, etwa von pi gestartet, sagt das Skript das und startet keinen zweiten.

Ember zeigt einen so gestarteten Server mit „außerhalb von Ember gestartet“ an. „Server stoppen“ beendet ihn auch dann.

## Pi

[Pi](https://www.npmjs.com/package/@earendil-works/pi-coding-agent) ist ein Coding-Agent, der den llama-server über die OpenAI-kompatible API anspricht.

- **Pi installieren** führt `npm install -g @earendil-works/pi-coding-agent` aus und danach `pi install npm:pi-mcp-adapter`, beides über px und mit den Firmenzertifikaten. Dafür braucht es Node.js, das du unter Software installierst.
- **Mit llama-server verbinden** trägt in `%USERPROFILE%\.pi\agent\models.json` den Provider `llama-cpp` ein: `http://127.0.0.1:<Port>/v1`, das Modell mit seinem Alias und `contextWindow` passend zum Profil. Andere Provider in der Datei bleiben, die alte Fassung liegt daneben als `models.json.bak`. Wechselst du danach Modell oder Profil, zieht Ember `models.json` selbst nach: Alias, `contextWindow` und Bilder passen dann zum neuen Modell. Pi startest du danach neu, mit dem neuen Alias (`--model inkling-2-mini` statt `--model qwen3.8-27b`).

**Reasoning in Pi.** Ember trägt das Modell mit `reasoning` ein. Die Denkstufe wählst du dann in Pi mit `/thinking` oder Shift+Tab, Strg+S in `/thinking` speichert sie als Startwert. Pi schickt sie bei jeder Anfrage als `chat_template_kwargs.reasoning_effort` mit, llama-server legt sie über seinen eigenen Wert. Der Server muss dafür nicht neu starten.

| Pi-Stufe | Qwen3.8-27B | Inkling 2 Mini | Muse Glimmer 1.5 |
|---|---|---|---|
| off | denkt nicht (`enable_thinking` false) | `none`, denkt trotzdem kurz | – (denkt immer) |
| low | low | low, höchstens 2.048 Token | low |
| medium | medium | medium, höchstens 8.192 Token | medium |
| high | xhigh | high, höchstens 15.360 Token | high |
| xhigh | – | xhigh, höchstens 15.360 Token | xhigh |

Qwens Vorlage kennt kein `high`, Pi schickt dafür `xhigh`. Bei Inkling setzt Pi zusätzlich ein Token-Budget fürs Denken (`thinking_budget_tokens`). Ist es aufgebraucht, beendet llama-server das Denken, und Inkling muss antworten. Das ist die Bremse gegen seine Gedankenschleifen. Pi startet mit medium. Für Inkling ist low ein guter Startwert, für knifflige Fehler medium.

Hat das Modell ein Bild-Modell, trägt Ember bei `input` auch `image` ein, Pi kann dann Bilder schicken.

Unter **Erweiterungen** stehen Pakete für Pi, jeweils mit installierter und neuester Version. „Installieren“ führt `pi install npm:…` über px aus, „Aktualisieren“ holt die neue Version. Pi selbst bekommt denselben Knopf, wenn npm eine neuere Version kennt.

| Erweiterung | Paket | Wofür |
|---|---|---|
| MCP | `pi-mcp-adapter` | MCP-Server aus der `.mcp.json` |
| Websuche | `pi-web-access` | Suchen und Seiten lesen, auch mit dem lokalen llama.cpp-Modell. Sucht ohne Schlüssel (Exa, DuckDuckGo); Ember trägt px als `proxy` in `~/.pi/agent/web-search.json` ein |
| Pretty | `@heyhuynhgiabuu/pi-pretty` | farbige Ausgabe mit Syntaxhervorhebung |
| Ponytail | `@dietrichgebert/ponytail` | schreibt nur den nötigen Code |
| Simplify | `pi-simplify` | prüft geänderten Code auf Einfachheit |
| Context Mode | `context-mode` | spart Kontext bei langen Ausgaben |
| Todo | `@juicesharp/rpiv-todo` | Aufgabenliste für das Modell |

Zur Websuche: `pi-web-access` ist ein Werkzeug, das das Modell aufruft. Deshalb sucht es auch mit dem lokalen Modell, anders als Pakete, die die Suche des Cloud-Anbieters nutzen. Ohne Schlüssel sucht es über Exa und DuckDuckGo, mit Schlüssel auch über Brave, Tavily und andere. Node schickt seine Anfragen nicht über `HTTPS_PROXY`, deshalb trägt Ember beim Installieren und bei „Mit llama-server verbinden“ px als `proxy` in `%USERPROFILE%\.pi\agent\web-search.json` ein. Ein eigener Proxy, der nicht auf `localhost` zeigt, bleibt stehen.

Gestartet wird im Projektordner mit `pi --provider llama-cpp --model qwen3.8-27b` (oder `inkling-2-mini`, `muse-glimmer-1.5`). Die MCP-Server liest Pi aus der `.mcp.json` des Repos und aus `%USERPROFILE%\.pi\agent\mcp.json`. Schalte nur die ein, die du gerade brauchst, jede Tool-Beschreibung kostet Kontext.
