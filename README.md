# iPhone AI

Draai AI-modellen op je iPhone en gebruik ze vanaf je Windows-pc, via usb of wifi. Je vragen en antwoorden gaan alleen tussen je pc en je iPhone.

- `ios/` – de iPhone-app (Swift en llama.cpp)
- `windows/` – `iPhoneAI.exe` (venster) en `iphone-ai.exe` (console)
- `tests/` – test de Windows-client met een nagebootste iPhone

## 1. iPhone-app bouwen (gratis, zonder Mac)

1. Maak op [github.com/new](https://github.com/new) een lege repository. Een openbare heeft gratis bouwtijd; een privérepository heeft een maandlimiet.
2. Zet deze map erin, op de branch `main`. Het bouwen start vanzelf; anders via **Actions > iPhone-app > Run workflow**.
3. Open de voltooide build onder **Actions** en download het onderdeel **iPhoneAI**. Pak de zip uit: daarin zit `iPhoneAI.ipa`.

## 2. Installeren op de iPhone

1. Installeer iTunes en iCloud van apple.com, niet uit de Microsoft Store. Die versie levert ook de usb-verbinding.
2. Installeer [Sideloadly](https://sideloadly.io).
3. Sluit de iPhone aan, ontgrendel hem en kies **Vertrouw**.
4. Sleep `iPhoneAI.ipa` in Sideloadly, vul je Apple ID in en klik **Start**.
5. Zet op de iPhone **Instellingen > Privacy en beveiliging > Ontwikkelaarsmodus** aan en herstart.
6. Vertrouw je Apple ID bij **Instellingen > Algemeen > VPN- en apparaatbeheer**.

Met een gratis Apple ID werkt de app 7 dagen. Herhaal daarna stap 4, zonder de app eerst te verwijderen: dan blijven je modellen staan. Hiervoor is kort internet nodig.

## 3. Windows-client

Bouwen kan zonder iets te installeren:

```powershell
powershell -ExecutionPolicy Bypass -File windows\build.ps1
```

Start `windows\bin\iPhoneAI.exe`, vul de toegangscode uit de iPhone-app in en klik **Verbinden**. Op de console:

```
iphone-ai setup
iphone-ai "Leg uit wat een zwart gat is"
type verslag.txt | iphone-ai "Vat dit samen"
iphone-ai --help
```

### Andere programma's

De iPhone begrijpt het OpenAI-formaat voor tekstchat:

- Wifi: `http://<adres-van-iphone>:8080/v1`
- Usb: start `iphone-ai tunnel` en gebruik `http://127.0.0.1:8080/v1`

Gebruik de toegangscode als API-sleutel. Afbeeldingen, tools en `stop`-reeksen worden niet ondersteund.

## Goed om te weten

- **Houd de app open op het scherm.** iOS pauzeert apps op de achtergrond.
- **Modellen:** alleen GGUF, liefst tot ongeveer 2,5 GB. Sluit de app zich bij het laden, dan is het model te groot; kies een kleiner model of een kleinere context.
- **Zonder internet een model toevoegen:** gebruik **Stuur bestand** in het venster of `iphone-ai push`.
- **Heel nieuwe modellen** kunnen een chatopmaak hebben die de app niet kent. Dan zijn antwoorden rommelig. De modellen in de app zelf hebben een bekende opmaak.
- **Wifi is niet versleuteld**, wel beveiligd met de toegangscode. Gebruik op een openbaar netwerk usb.

## Testen

```powershell
powershell -ExecutionPolicy Bypass -File tests\run.ps1
```

GitHub test bij elke build ook de iPhone-app in de iOS-simulator, met een heel klein model.
