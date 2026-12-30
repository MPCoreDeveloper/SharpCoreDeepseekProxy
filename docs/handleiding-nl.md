# SharpCore DeepSeek Proxy gebruiken

Deze handleiding helpt je om de proxy te starten en je AI-programma ermee te verbinden. Je hebt Docker Desktop, een DeepSeek API-sleutel en een AI-programma nodig dat een eigen API-adres kan gebruiken.

## Wat doet de proxy?

De proxy stuurt verzoeken van je AI-programma door naar DeepSeek. Bij gesprekken met tools bewaart de proxy bepaalde denkgegevens. Die gegevens kunnen nodig zijn voor een volgend verzoek. De proxy probeert ze dan terug te zetten als het programma ze niet meestuurt.

De proxy is geen chatprogramma en maakt geen DeepSeek-account of API-sleutel voor je. Je hebt zelf een geldige DeepSeek API-sleutel nodig. Je verzoeken gaan via internet naar `https://api.deepseek.com`.

De proxy ondersteunt twee soorten API-adressen:

- OpenAI-compatibel: `http://localhost:8787/v1`
- Anthropic-compatibel: `http://localhost:8787/anthropic`

Gebruik het adres dat past bij het protocol van je AI-programma. De proxy zet het ene protocol niet om naar het andere.

## 1. Start de proxy met Docker Compose

Open PowerShell in de map van de repository. Daar staat het bestand `compose.yaml`. Stel eerst je DeepSeek API-sleutel in. Vervang de voorbeeldtekst door je eigen sleutel:

```powershell
$env:DEEPSEEK_API_KEY = "plak-hier-je-deepseek-sleutel"
```

Deze omgevingsvariabele geldt alleen in dit PowerShell-venster. Plak je echte sleutel niet in een gedeeld document of bericht.

Je kunt de gepubliceerde Docker-image gebruiken:

```powershell
docker compose pull
docker compose up -d --no-build
```

Of bouw de image zelf vanuit de broncode:

```powershell
docker compose up --build -d
```

Gebruik maar een van deze twee manieren. De proxy luistert op poort `8787` van je eigen computer.

## 2. Controleer of de proxy werkt

Voer dit uit in PowerShell:

```powershell
Invoke-RestMethod http://localhost:8787/health
```

Je hoort een antwoord met `status` en `ok` te zien. Dit controleert of de proxy draait. Het controleert niet of je API-sleutel geldig is.

## 3. Stel je AI-programma in

Open de instellingen van je AI-programma en vul het API-adres in dat bij het protocol past:

- Gebruik `http://localhost:8787/v1` voor een OpenAI-compatibel programma.
- Gebruik `http://localhost:8787/anthropic` voor een Anthropic-compatibel programma.

Verander alleen het API-adres. Laat het protocol van je programma hetzelfde. De proxy vertaalt geen OpenAI-verzoeken naar Anthropic-verzoeken, of andersom.

Als je programma een API-sleutel vraagt, vul dan een tijdelijke tekst in, bijvoorbeeld `local-proxy`. Dit is niet je echte DeepSeek-sleutel. De proxy gebruikt de waarde uit `DEEPSEEK_API_KEY` en vervangt daarmee de sleutel van het programma voordat het verzoek naar DeepSeek gaat.

Vul ook een modelnaam in die beschikbaar is voor jouw DeepSeek-account. De proxy kiest het model niet voor je.

## 4. Stoppen en gegevens bewaren

Stop de Compose-versie met:

```powershell
docker compose down
```

De proxy bewaart denkgegevens in de Docker-volume `reasoning-cache`. Deze volume blijft bestaan als je `docker compose down` gebruikt. Gebruik `docker compose down -v` alleen als je de bewaarde gegevens ook wilt verwijderen.

De database is versleuteld. Zonder een eigen databasewachtwoord gebruikt de proxy een waarde die is afgeleid van je DeepSeek API-sleutel. Als je die sleutel vervangt, kan de proxy de oude database mogelijk niet meer openen. Stel `REASONING_DB_PASSWORD` in als de database ook na een wijziging van de API-sleutel leesbaar moet blijven.

## Problemen oplossen

- **De proxy start niet:** controleer of `DEEPSEEK_API_KEY` in hetzelfde PowerShell-venster is ingesteld. Bekijk daarna de logs met `docker compose logs --tail 50`.
- **De gezondheidscontrole werkt niet:** controleer met `docker compose ps` of de container draait. Controleer ook of poort `8787` niet al door een ander programma wordt gebruikt.
- **DeepSeek geeft een fout over de sleutel:** controleer of je echte sleutel geldig is en of je account het gekozen model mag gebruiken. De gezondheidscontrole test de sleutel niet.
- **Je krijgt nog steeds een HTTP 400-fout bij denken of een handtekening:** controleer eerst of je programma het juiste protocol en API-adres gebruikt en of het dezelfde conversatie blijft gebruiken. De proxy probeert denkgegevens te herstellen, maar niet elke fout kan daarmee worden opgelost. De oorzaak van een losse 400-fout is niet altijd duidelijk.

## Privacy en veiligheid

De proxy stuurt je API-verzoeken naar DeepSeek. Hij bewaart bepaalde denkgegevens en Anthropic-handtekeningen in een versleutelde database op je computer. Behandel de Docker-volume daarom als gevoelige gegevens.

De Compose-instelling koppelt poort `8787` alleen aan `localhost`. Andere computers op je netwerk horen de proxy daardoor niet te kunnen bereiken. De proxy heeft zelf geen login voor lokale programma's. Een programma op je eigen computer dat verbinding maakt met deze poort kan verzoeken versturen met jouw DeepSeek-sleutel. Gebruik de proxy daarom niet met software die je niet vertrouwt en stel de poort niet open voor het internet.
