# Conteúdo das praias — o que falta preencher

Este documento é a lista de tarefas para terminar o conteúdo das telas **Praias** e
**Praia (detalhe)** do app. Ele é para quem escreve o conteúdo — a equipe do projeto
e os biólogos — e não exige saber programar.

O arquivo a editar é:

```
src/app/MergulhoVirtual/Assets/Resources/beaches_content.json
```

---

## Antes de começar — três regras

1. **Campo vazio é melhor do que campo inventado.** Se ninguém confirmou o horário
   do salva-vidas daquela praia, deixe `""`. A tela foi feita para esconder a
   informação que falta — ela nunca inventa um valor. Um horário de salva-vidas
   errado ou um nível de risco chutado são piores do que um espaço em branco.
2. **Não mude o campo `name`.** Ele é a chave que liga este arquivo ao mapa, aos
   tubarões em realidade aumentada e ao banco de dados de avistamentos. Mudar o
   `name` quebra as três coisas de uma vez. O nome que o usuário lê é o
   `displayName`, e ele fica no outro arquivo (`places.json`).
3. **Ao preencher um campo, apague o nome dele da lista `_todo`** daquela praia.
   A lista `_todo` é só um lembrete para humanos; o app a ignora.

### Como editar sem quebrar o arquivo

- Abra em um editor de texto simples (VS Code, Bloco de Notas, `gedit`) — **não** no Word.
- Texto sempre entre aspas duplas: `"riskLevel": "baixo"`.
- Acentos e `ç` podem ser digitados normalmente.
- Se o texto tiver aspas, escreva `\"` no lugar de `"`.
- Listas usam colchetes e vírgulas:
  `"tips": ["Primeira dica.", "Segunda dica.", "Terceira dica."]`
- Depois de editar, peça para alguém rodar `python3 -m json.tool` no arquivo — se
  ele reclamar, ficou uma vírgula ou uma aspa fora do lugar.

---

## Nomes a confirmar

O nome que aparece na tela vem do campo `displayName` de `places.json`
(`src/app/MergulhoVirtual/Assets/Resources/places.json`). Quatro praias tinham nome
em inglês no arquivo e ganharam agora um nome em português. **Confirmem estes três**,
que têm mais de uma forma em uso na ilha:

| Chave interna (não mudar) | Nome exibido hoje | Confirmar |
|---|---|---|
| `Atalaia Beach` | Praia do Atalaia | "do Atalaia" ou "da Atalaia"? |
| `Praia do Porto de Santo Antônio Noronha` | Praia do Porto de Santo Antônio | ou só "Praia do Porto"? |
| `Sharks Cove` | Enseada dos Tubarões | confere? |

Os outros ficaram: `Boldró Beach` → **Praia do Boldró**, `Sueste Beach` → **Baía do
Sueste**. As demais praias já estavam em português e o nome exibido é igual à chave.

---

## O que cada campo faz na tela

| Campo | O que aparece na tela | Formato | Exemplo do protótipo |
|---|---|---|---|
| `riskLevel` | Pílula colorida "Risco: Baixo" ao lado do nome da praia | uma palavra: `baixo`, `medio` ou `alto` | `"baixo"` |
| `environmentTags` | Pílulas escuras sobre a foto de capa | lista de textos curtos (2 a 3) | `["Ambiente recifal", "Área de berçário"]` |
| `bestSeason` | Valor de "Melhor Época" no card de números | texto curto, meses abreviados (cabe em meia linha do card) | `"Abr - Out"` |
| `idealTide` | Valor de "Maré Ideal" | uma palavra: `baixa`, `alta` ou `qualquer` | `"baixa"` — o app completa sozinho com o horário |
| `sightingPeak` | Card "Pico de avistamento" | texto curto | `"Jan-Mar manhã"` |
| `sightingCount` | Linha "Avistamentos" no card de números: "120 avistamentos registrados" | número inteiro **entre aspas** | `"120"` — vazio (`""`) esconde a linha; `"0"` mostra "Nenhum avistamento registrado" |
| `lifeguardHours` | Faixa amarela de aviso: "Salva-vidas: …" | texto curto: o horário, ou `"Posto do Corpo de Bombeiros"` quando há posto mas o horário não é conhecido, ou `"Não há"` | `"Das 09h às 17h"` |
| `advisories` | Linhas extras na faixa amarela — regras e restrições | lista de frases | `["É proibido pisar nos recifes."]` |
| `species` | Chips "Espécies comuns" + card da espécie | lista de espécies (ver abaixo) | — |
| `species[].behaviour` | "Comportamento nessa praia: …" dentro do card | 1 a 3 frases | `"Utilizam as águas rasas como berçário…"` |
| `species[].tag` | Pílula sobre a foto da espécie (opcional) | texto muito curto | `"Área de berçário"` |
| `tips` | Seção "Dicas de convivência" | lista de 1 a 3 frases curtas | `["Mantenha distância…", "…", "…"]` |

> **Pistas do protótipo (a confirmar, não preenchidas).** O designer deixou
> exemplos nas telas que podem ser um bom ponto de partida — mas são só exemplos,
> então **ninguém preencheu nada a partir deles**. Na tela de detalhe da **Baía do
> Sueste** ele escreveu as pílulas "Mar de fora" e "Área do parque"; na tela de
> lista, "Ambiente recifal" e "Área de berçário". Se a equipe confirmar que
> valem para aquela praia, é só escrever em `environmentTags`.

> **Sobre `tips`:** as dicas são numeradas 1-2-3 pelo próprio app (não escreva o
> número na frase). Já estão preenchidas para todas as praias, a partir da coluna
> **RECOMENDAÇÕES** de `tabelas_praias.xlsx` — cada frase da planilha virou uma dica.
> Para mudar, edite as frases da lista; para tirar a seção de uma praia, deixe `[]`.

> **Sobre `sightingCount`:** a coluna **N. DE AVISTAMENTOS** da planilha está vazia,
> então nenhuma praia tem o número ainda e a linha "Avistamentos" não aparece. É só
> escrever o número (entre aspas) para ela aparecer. O contador do servidor é da ilha
> inteira, não por praia, por isso o app não o usa aqui.

---

## Espécies que podem ser usadas hoje

O campo `species` usa uma **chave**, não o nome escrito. Só estas cinco existem no
app (um arquivo `.asset` em `Assets/Resources/Animals/` para cada):

| Chave a escrever | Espécie |
|---|---|
| `hammerhead` | Tubarão Martelo |
| `lemon_shark` | Tubarão Limão |
| `nurse_shark` | Tubarão Lixa |
| `reef_shark` | Tubarão Bico-Fino |
| `tiger_shark` | Tubarão Tigre |

Para acrescentar uma espécie (raias, barracudas, tartaruga-verde…) é preciso primeiro
cadastrá-la no app — peça ao desenvolvedor. **Não invente uma chave nova aqui**: o
app não vai encontrá-la e o chip fica em branco.

Formato de cada espécie dentro de `species`:

```json
{ "key": "lemon_shark", "tag": "Área de berçário", "behaviour": "Comportamento nessa praia: …" }
```

A ordem da lista é a ordem dos chips na tela, e o primeiro já vem selecionado.

---

## Praia por praia

Para achar uma praia no arquivo, procure pela linha `"name": "<chave>"`. O caminho
entre colchetes (ex.: `beaches[0].riskLevel`) é a referência exata para o desenvolvedor.

### 1. Praia do Sancho

- Chave no arquivo: `"name": "Praia do Sancho"`  ·  caminho: `beaches[0]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[0].advisories` = “O acesso é feito por uma escada vertical instalada nas rochas.”
  - origem: places.json > description
- `beaches[0].species` = `tiger_shark`, `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Sancho"): TIGRE, LIMÃO
- `beaches[0].tips` = “Siga as orientações do ICMBio, pois o acesso é por escada estreita.”; “Entre só com mar calmo, evite se afastar da pedra e saia da água se avistar tubarão-tigre.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Sancho"), uma dica por frase
- `beaches[0].bestSeason` = “Abr - Out”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Sancho"): Abril a Outubro
- `beaches[0].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Sancho"): Maré baixa

**Falta preencher:**

- [ ] `beaches[0].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[0].environmentTags` — Pílulas sobre a foto de capa (Tela 1 e Tela 4), ex.: "Ambiente recifal", "Área de berçário". Vazio = a faixa de pilulas some.
- [ ] `beaches[0].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[0].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[0].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[0].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 2. Baía dos Porcos

- Chave no arquivo: `"name": "Baía dos Porcos"`  ·  caminho: `beaches[1]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[1].environmentTags` = “Área do parque”; “Piscina natural”
  - origem: places.json > description — “Faz parte do Parque Nacional Marinho e tem visitação controlada. / Na maré baixa surgem piscinas naturais de águas transparentes.”
- `beaches[1].advisories` = “Faz parte do Parque Nacional Marinho e tem visitação controlada.”
  - origem: places.json > description
- `beaches[1].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Baía dos Porcos"): LIMÃO
- `beaches[1].tips` = “Respeite as regras do Parque Nacional.”; “Na maré baixa, evite pisar nas pedras e nas piscinas naturais.”; “Se avistar tubarões, saia da água com calma.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Baía dos Porcos"), uma dica por frase
- `beaches[1].bestSeason` = “Abr - Set”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Baía dos Porcos"): Abril a Setembro
- `beaches[1].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Baía dos Porcos"): Maré baixa

**Falta preencher:**

- [ ] `beaches[1].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[1].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[1].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[1].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[1].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 3. Praia da Cacimba do Padre

- Chave no arquivo: `"name": "Praia da Cacimba do Padre"`  ·  caminho: `beaches[2]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[2].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia da Cacimba do Padre"): LIMÃO
- `beaches[2].tips` = “Praia exposta ao swell, com correntes fortes.”; “Entre só com mar calmo, não passe da arrebentação e evite entrar sozinho.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia da Cacimba do Padre"), uma dica por frase
- `beaches[2].bestSeason` = “Abr - Set”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia da Cacimba do Padre"): Abril a Setembro
- `beaches[2].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia da Cacimba do Padre"): Maré baixa — marcado "(A confirmar)" na planilha

**Falta preencher:**

- [ ] `beaches[2].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[2].environmentTags` — Pílulas sobre a foto de capa (Tela 1 e Tela 4), ex.: "Ambiente recifal", "Área de berçário". Vazio = a faixa de pilulas some.
- [ ] `beaches[2].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[2].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[2].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[2].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[2].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 4. Praia da Quixaba

- Chave no arquivo: `"name": "Praia da Quixaba"`  ·  caminho: `beaches[3]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[3].environmentTags` = “Mar de dentro”
  - origem: places.json > description — “um dos cenários mais reservados do Mar de Dentro.”
- `beaches[3].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia da Quixabinha"): LIMÃO
- `beaches[3].tips` = “Cuidado com pedras escorregadias e com a maré subindo.”; “Não se afaste da areia e evite entrar com ondas altas.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia da Quixabinha"), uma dica por frase
- `beaches[3].bestSeason` = “Abr - Set”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia da Quixabinha"): Abril a Setembro
- `beaches[3].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia da Quixabinha"): Maré baixa — marcado "(A confirmar)" na planilha

**Falta preencher:**

- [ ] `beaches[3].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[3].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[3].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[3].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[3].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[3].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 5. Praia do Bode

- Chave no arquivo: `"name": "Praia do Bode"`  ·  caminho: `beaches[4]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[4].environmentTags` = “Mar de dentro”; “Piscina natural”
  - origem: places.json > description — “Praia tranquila do Mar de Dentro, com piscinas naturais que se formam entre as pedras na maré baixa.”
- `beaches[4].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Bode"): LIMÃO
- `beaches[4].tips` = “Cuidado ao pisar nas pedras e nas piscinas naturais, que ficam escorregadias.”; “Observe a maré antes de entrar e saia antes da maré subir.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Bode"), uma dica por frase
- `beaches[4].bestSeason` = “Abr - Set”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Bode"): Abril a Setembro
- `beaches[4].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Bode"): Maré baixa

**Falta preencher:**

- [ ] `beaches[4].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[4].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[4].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[4].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[4].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[4].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 6. Praia do Americano

- Chave no arquivo: `"name": "Praia do Americano"`  ·  caminho: `beaches[5]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[5].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Americano"): LIMÃO
- `beaches[5].tips` = “Praia calma e deserta, sem apoio por perto.”; “Entre só acompanhado e não vá sozinho para a parte funda.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Americano"), uma dica por frase
- `beaches[5].bestSeason` = “Abr - Set”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Americano"): Abril a Setembro
- `beaches[5].idealTide` = “alta”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Americano"): Maré alta — marcado "(A confirmar)" na planilha

**Falta preencher:**

- [ ] `beaches[5].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[5].environmentTags` — Pílulas sobre a foto de capa (Tela 1 e Tela 4), ex.: "Ambiente recifal", "Área de berçário". Vazio = a faixa de pilulas some.
- [ ] `beaches[5].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[5].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[5].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[5].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[5].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 7. Praia do Boldró

- Chave no arquivo: `"name": "Boldró Beach"`  ·  caminho: `beaches[6]`
- Nome exibido na tela: **Praia do Boldró** (vem de `places.json` → `displayName`)

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[6].environmentTags` = “Ambiente recifal”
  - origem: places.json > description — “Na maré baixa, recifes de coral ficam expostos no canto esquerdo.”
- `beaches[6].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Boldró"): LIMÃO
- `beaches[6].tips` = “Há ondas fortes, então entre só com mar calmo.”; “Evite ir além da arrebentação e redobre a atenção com correntes de retorno.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Boldró"), uma dica por frase
- `beaches[6].bestSeason` = “Abr - Set”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Boldró"): Abril a Setembro
- `beaches[6].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Boldró"): Maré baixa — marcado "(A confirmar)" na planilha
- `beaches[6].lifeguardHours` = “Das 09h às 17h”
  - origem: tabelas_praias.xlsx > aba PRAIA > TEM SALVA-VIDAS E QUAL HORÁRIO? / DETALHES SALVA-VIDAS (linha "Praia do Boldró"): Sim, guarda-vidas civis contratados pela Administração da ilha, todos os dias, 9h às 17h.

**Falta preencher:**

- [ ] `beaches[6].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[6].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[6].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[6].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[6].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 8. Praia da Conceição

- Chave no arquivo: `"name": "Praia da Conceição"`  ·  caminho: `beaches[7]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[7].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia da Conceição"): LIMÃO
- `beaches[7].tips` = “Evite entrar com mar agitado, principalmente no swell de dezembro a março.”; “Mantenha-se na faixa rasa e não se afaste da areia.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia da Conceição"), uma dica por frase
- `beaches[7].bestSeason` = “Abr - Out”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia da Conceição"): Abril a Outubro
- `beaches[7].idealTide` = “alta”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia da Conceição"): Maré alta — marcado "(A confirmar)" na planilha
- `beaches[7].lifeguardHours` = “Posto do Corpo de Bombeiros”
  - origem: tabelas_praias.xlsx > aba PRAIA > TEM SALVA-VIDAS E QUAL HORÁRIO? / DETALHES SALVA-VIDAS (linha "Praia da Conceição"): Sim, posto fixo do Corpo de Bombeiros (CBMPE). Horário não divulgado (a confirmar).

**Falta preencher:**

- [ ] `beaches[7].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[7].environmentTags` — Pílulas sobre a foto de capa (Tela 1 e Tela 4), ex.: "Ambiente recifal", "Área de berçário". Vazio = a faixa de pilulas some.
- [ ] `beaches[7].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[7].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[7].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[7].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 9. Praia do Meio

- Chave no arquivo: `"name": "Praia do Meio"`  ·  caminho: `beaches[8]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[8].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Meio"): LIMÃO
- `beaches[8].tips` = “Evite entrar sozinho.”; “Com ondas altas ou mar mexido, não entre na água.”; “Fique atento a pedras expostas na maré baixa.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Meio"), uma dica por frase
- `beaches[8].bestSeason` = “Abr - Set”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Meio"): Abril a Setembro
- `beaches[8].idealTide` = “alta”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Meio"): Maré alta — marcado "(A confirmar)" na planilha
- `beaches[8].lifeguardHours` = “Das 09h às 17h”
  - origem: tabelas_praias.xlsx > aba PRAIA > TEM SALVA-VIDAS E QUAL HORÁRIO? / DETALHES SALVA-VIDAS (linha "Praia do Meio"): Sim, guarda-vidas civis contratados pela Administração da ilha, todos os dias, 9h às 17h.

**Falta preencher:**

- [ ] `beaches[8].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[8].environmentTags` — Pílulas sobre a foto de capa (Tela 1 e Tela 4), ex.: "Ambiente recifal", "Área de berçário". Vazio = a faixa de pilulas some.
- [ ] `beaches[8].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[8].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[8].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[8].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 10. Praia do Cachorro

- Chave no arquivo: `"name": "Praia do Cachorro"`  ·  caminho: `beaches[9]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[9].environmentTags` = “Piscina natural”
  - origem: places.json > description — “Na maré baixa surge o Buraco do Galego, piscina natural circular.”
- `beaches[9].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Cachorro"): LIMÃO
- `beaches[9].tips` = “Antes de entrar na água, observe se há tubarões se alimentando.”; “Se sim, mantenha distância segura.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Cachorro"), uma dica por frase
- `beaches[9].bestSeason` = “Abr - Set”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Cachorro"): Abril a Setembro
- `beaches[9].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Cachorro"): Maré baixa — marcado "(A confirmar)" na planilha
- `beaches[9].lifeguardHours` = “Posto do Corpo de Bombeiros”
  - origem: tabelas_praias.xlsx > aba PRAIA > TEM SALVA-VIDAS E QUAL HORÁRIO? / DETALHES SALVA-VIDAS (linha "Praia do Cachorro"): Sim, posto fixo do Corpo de Bombeiros (CBMPE). Horário não divulgado (a confirmar).

**Falta preencher:**

- [ ] `beaches[9].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[9].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[9].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[9].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[9].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 11. Praia do Porto de Santo Antônio

- Chave no arquivo: `"name": "Praia do Porto de Santo Antônio Noronha"`  ·  caminho: `beaches[10]`
- Nome exibido na tela: **Praia do Porto de Santo Antônio** (vem de `places.json` → `displayName`)

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[10].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Porto de Santo Antônio"): LIMÃO, RAIAS — RAIAS fora: ainda não há essa espécie cadastrada no app
- `beaches[10].tips` = “Se houver baixa visibilidade, entre arrastando os pés, para evitar pisar nas raias.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Porto de Santo Antônio"), uma dica por frase
- `beaches[10].bestSeason` = “Abr - Out”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Porto de Santo Antônio"): Abril a Outubro
- `beaches[10].idealTide` = “alta”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Porto de Santo Antônio"): Maré alta
- `beaches[10].lifeguardHours` = “Posto do Corpo de Bombeiros”
  - origem: tabelas_praias.xlsx > aba PRAIA > TEM SALVA-VIDAS E QUAL HORÁRIO? / DETALHES SALVA-VIDAS (linha "Praia do Porto de Santo Antônio"): Sim, posto fixo do Corpo de Bombeiros (CBMPE). Horário não divulgado (a confirmar).

**Falta preencher:**

- [ ] `beaches[10].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[10].environmentTags` — Pílulas sobre a foto de capa (Tela 1 e Tela 4), ex.: "Ambiente recifal", "Área de berçário". Vazio = a faixa de pilulas some.
- [ ] `beaches[10].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[10].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[10].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[10].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 12. Enseada dos Tubarões

- Chave no arquivo: `"name": "Sharks Cove"`  ·  caminho: `beaches[11]`
- Nome exibido na tela: **Enseada dos Tubarões** (vem de `places.json` → `displayName`)

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[11].environmentTags` = “Mar de fora”
  - origem: places.json > description — “Pequena enseada do Mar de Fora.”
- `beaches[11].species` = `lemon_shark`, `nurse_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Alagado/Enseada dos Tubarões"): LIMÃO, LIXA
- `beaches[11].tips` = “Área de concentração de tubarões: não entre na água e não alimente os animais.”; “Observe apenas com autorização e orientação do Parque.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Alagado/Enseada dos Tubarões"), uma dica por frase
- `beaches[11].bestSeason` = “Dez - Mar”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Alagado/Enseada dos Tubarões"): Dezembro a Março
- `beaches[11].idealTide` = “qualquer”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Alagado/Enseada dos Tubarões"): Qualquer maré
- `beaches[11].lifeguardHours` = “Não há”
  - origem: tabelas_praias.xlsx > aba PRAIA > TEM SALVA-VIDAS E QUAL HORÁRIO? / DETALHES SALVA-VIDAS (linha "Alagado/Enseada dos Tubarões"): NÃO

**Falta preencher:**

- [ ] `beaches[11].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[11].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[11].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[11].advisories` — Linhas extras na faixa amarela de aviso — regras e restrições da praia.
- [ ] `beaches[11].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 13. Buraco da Raquel

- Chave no arquivo: `"name": "Buraco da Raquel"`  ·  caminho: `beaches[12]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[12].environmentTags` = “Piscina natural”
  - origem: places.json > description — “Em torno, piscinas rasas se formam nas pedras.”
- `beaches[12].advisories` = “A descida é proibida — apenas a observação do alto é permitida.”
  - origem: places.json > description
- `beaches[12].species` = `lemon_shark`, `nurse_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Buraco da Raquel"): LIMÃO, LIXA
- `beaches[12].tips` = “Acesso restrito, com área de concentração de tubarões: não entre na água, não alimente os animais e siga as orientações do Parque Nacional.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Buraco da Raquel"), uma dica por frase
- `beaches[12].bestSeason` = “Dez - Mar”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Buraco da Raquel"): Dezembro a Março
- `beaches[12].idealTide` = “qualquer”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Buraco da Raquel"): Qualquer maré
- `beaches[12].lifeguardHours` = “Não há”
  - origem: tabelas_praias.xlsx > aba PRAIA > TEM SALVA-VIDAS E QUAL HORÁRIO? / DETALHES SALVA-VIDAS (linha "Buraco da Raquel"): NÃO

**Falta preencher:**

- [ ] `beaches[12].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[12].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[12].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[12].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 14. Enseada da Caieira

- Chave no arquivo: `"name": "Enseada da Caieira"`  ·  caminho: `beaches[13]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[13].environmentTags` = “Piscina natural”
  - origem: places.json > description — “duas piscinas naturais entre as rochas premiam o esforço.”
- `beaches[13].advisories` = “O acesso é por trilha de alta dificuldade, com guia credenciado obrigatório (cerca de 3,5 horas só de ida).”; “O uso de protetor solar é proibido antes do banho.”
  - origem: places.json > description
- `beaches[13].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia da Caeira"): LIMÃO
- `beaches[13].tips` = “Costão rochoso sem banho indicado.”; “Não se aproxime da borda das pedras com mar agitado.”; “Evite entrar na água.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia da Caeira"), uma dica por frase
- `beaches[13].bestSeason` = “Dez - Mar”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia da Caeira"): Dezembro a Março
- `beaches[13].idealTide` = “qualquer”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia da Caeira"): Qualquer maré

**Falta preencher:**

- [ ] `beaches[13].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[13].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[13].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[13].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[13].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 15. Praia do Atalaia

- Chave no arquivo: `"name": "Atalaia Beach"`  ·  caminho: `beaches[14]`
- Nome exibido na tela: **Praia do Atalaia** (vem de `places.json` → `displayName`)

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[14].environmentTags` = “Área do parque”; “Ambiente recifal”; “Piscina natural”
  - origem: places.json > description — “Um dos atrativos mais procurados do Parque Nacional, é uma piscina natural rasa abrigada por recifes.”
- `beaches[14].advisories` = “O acesso é por trilha guiada com horário marcado e o banho dura 30 minutos.”; “O uso de dermocosméticos como protetor solar é proibido.”
  - origem: places.json > description
- `beaches[14].species` = `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia de Atalaia"): LIMÃO
- `beaches[14].tips` = “Visita só com agendamento e acompanhamento.”; “Não pise nos corais nem nos animais da piscina natural, e saia ao primeiro sinal de mar agitado ou maré subindo.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia de Atalaia"), uma dica por frase
- `beaches[14].bestSeason` = “Dez - Mar”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia de Atalaia"): Dezembro a Março
- `beaches[14].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia de Atalaia"): Maré baixa

**Falta preencher:**

- [ ] `beaches[14].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[14].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[14].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[14].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[14].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 16. Baía do Sueste

- Chave no arquivo: `"name": "Sueste Beach"`  ·  caminho: `beaches[15]`
- Nome exibido na tela: **Baía do Sueste** (vem de `places.json` → `displayName`)

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[15].environmentTags` = “Ambiente recifal”; “Manguezal”
  - origem: places.json > description — “Baía cercada por recifes e área de manguezal.”
- `beaches[15].advisories` = “O snorkeling é permitido apenas nas raias delimitadas.”; “É proibido pisar nos recifes ou tocar a fauna.”
  - origem: places.json > description
- `beaches[15].species` = `tiger_shark`, `lemon_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Sueste"): TIGRE, LIMÃO
- `beaches[15].tips` = “Banho e mergulho estão proibidos.”; “Respeite a sinalização e as orientações do ICMBio, e não entre na água mesmo em horários de maré calma.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Sueste"), uma dica por frase
- `beaches[15].bestSeason` = “Dez - Mar”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Sueste"): Dezembro a Março
- `beaches[15].idealTide` = “qualquer”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Sueste"): Qualquer maré

**Falta preencher:**

- [ ] `beaches[15].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[15].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[15].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[15].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[15].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

### 17. Praia do Leão

- Chave no arquivo: `"name": "Praia do Leão"`  ·  caminho: `beaches[16]`

**Já preenchido** (confira se está correto e complete se faltar algo):

- `beaches[16].environmentTags` = “Ambiente recifal”
  - origem: places.json > description — “Tem fortes correntes e formações de recife.”
- `beaches[16].advisories` = “Não é permitido caminhar sobre os recifes nem nadar fora das áreas indicadas.”
  - origem: places.json > description
- `beaches[16].species` = `lemon_shark`, `tiger_shark`
  - origem: tabelas_praias.xlsx > aba PRAIA > ESPÉCIES + COMUNS (linha "Praia do Leão"): LIMÃO, TIGRE
- `beaches[16].tips` = “Mar aberto com ondas e correntes fortes: banho só com mar calmo, com extrema cautela.”; “Local de desova de tartarugas, então não use lanternas à noite e respeite as orientações do Parque.”
  - origem: tabelas_praias.xlsx > aba PRAIA > RECOMENDAÇÕES (linha "Praia do Leão"), uma dica por frase
- `beaches[16].bestSeason` = “Dez - Mar”
  - origem: tabelas_praias.xlsx > aba PRAIA > MELHOR ÉPOCA (linha "Praia do Leão"): Dezembro a Março
- `beaches[16].idealTide` = “baixa”
  - origem: tabelas_praias.xlsx > aba PRAIA > MARÉ IDEAL PARA BANHO (linha "Praia do Leão"): Maré baixa — marcado "(A confirmar)" na planilha

**Falta preencher:**

- [ ] `beaches[16].riskLevel` — Pílula colorida "Risco: …" no card de localização (Tela 1) e ao lado do nome da praia (Tela 4). Vazio = nenhuma pilula é desenhada.
- [ ] `beaches[16].sightingPeak` — Card "Pico de avistamento" na tela de Praias (Tela 1). Vazio = "—".
- [ ] `beaches[16].sightingCount` — Linha "Avistamentos" no card de estatísticas (Tela 4): número entre aspas, ex.: "120". Vazio = a linha some.
- [ ] `beaches[16].lifeguardHours` — Faixa amarela de aviso (Tela 4): "Salva-vidas: <valor>". Vazio = a faixa não aparece (ou mostra o primeiro item de 'advisories').
- [ ] `beaches[16].species[].behaviour` — Texto "Comportamento nessa praia: …" dentro do card da espécie (Tela 4).

---

## O que NÃO se preenche aqui

Dois blocos da tela de detalhe vêm do servidor, não deste arquivo, e por enquanto
aparecem vazios ou com `—`:

- **"120 avistamentos registrados"** — o app hoje só sabe o total da ilha inteira,
  não o de cada praia. Precisa de uma mudança no servidor.
- **"Galeria de avistamentos"** — as fotos enviadas pelos usuários são privadas e
  ainda não têm um endereço público. Precisa de uma decisão sobre privacidade e
  autorização de uso de imagem antes de existir.

A **maré do momento** ("Maré agora") também não é conteúdo: o app calcula sozinho a
partir da tábua de marés da Marinha. O campo `idealTide` é outra coisa — é a maré
*recomendada* para visitar a praia.

---

## Notas para quem for programar a tela

- O arquivo é lido com `JsonUtility`, que **não aceita um array no nível de cima** —
  por isso tudo está dentro do objeto `beaches`, no mesmo padrão que
  `ReverseGeocoding` usa para `places.json`. Monte um `Dictionary<string, …>` por
  `name` uma vez no carregamento.
- **Todo campo pode faltar.** `JsonUtility` devolve `null` para texto e lista
  ausentes; trate `null` e `""` do mesmo jeito e esconda a seção.
- `_comment`, `_todo` e `_sources` não têm campo correspondente em C# e são ignorados
  pelo `JsonUtility` — são documentação para quem edita o arquivo à mão.
- `riskLevel` e `idealTide` guardam um **token** (`baixo` / `baixa`), não o texto da
  tela. Quem monta a tela escreve "Risco: Baixo" e "Baixa (até 14h)" — o horário
  sai do `TideService`, não daqui.
- O card de espécie do protótipo mostra o **nome científico** ("Negaprion
  brevirostris") e o `AnimalDef` ainda não tem esse campo. O nome científico é
  igual em qualquer praia, então o lugar certo dele é um campo novo em
  `AnimalDef`, não aqui.
- Os chips do protótipo dizem "Tubarão-limão" (com hífen) e o `AnimalDef` diz
  "Tubarão Limão". Vale uniformizar nos `AnimalDef` antes de a tela ir ao ar.
