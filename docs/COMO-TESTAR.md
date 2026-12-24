# Como testar

Serve para conferir se o filtro funciona bem no seu PC e escolher ajustes com os seus dados. As ferramentas só leem os arquivos; nenhuma mexe no osu! ou no OpenTabletDriver.

**Precisa de:** .NET SDK 8 ou mais novo (`StabLab`) e Python 3.10 ou mais novo (`timing.py` e `aspect.py`, sem instalar pacotes). Rode os comandos no PowerShell, na pasta do projeto.

## 1. Gravar um log
1. No OpenTabletDriver, ligue **CSV logging** no filtro e aplique.
2. Jogue de 20 a 40 minutos, com OBS aberto se costuma jogar assim.
3. Desligue o **CSV logging** e aplique.

```powershell
$LOG = (Get-ChildItem "$env:LOCALAPPDATA\OpenTabletDriver\PerfectFilterAdaptiveLogs\adaptive-*.csv" | Sort-Object LastWriteTime | Select-Object -Last 1).FullName
dotnet build -c Release tools\StabLab
$STAB = "tools\StabLab\bin\Release\net8.0\StabLab.exe"
```

O log guarda só as posições da caneta e o que o filtro mandou.

## 2. Tempo de entrega

```powershell
python -I tools\timing.py $LOG 300
```

Lê os primeiros 300 MB.
- **reports:** numa mesa de 1000 Hz, a mediana (p50) fica perto de 1 ms. Se passar de 1,5 ms em mais de 2 a 5% das vezes, o USB está entregando em rajadas.
- **report → saída:** p50 perto de 10 µs com Emit on report ligado.
- **ticks do timer:** a 1000 Hz, uns 1 ms é normal, porque o resto dos envios sai junto com os reports.

## 3. O filtro fez o que devia?
Calcule antes o `pxc`, que é quantos pixels vale um ponto da mesa:

`pxc = largura da tela ÷ (largura da área em mm × pontos por mm)`

A CTL-472 tem 100 pontos por mm. Com tela de 1920 e área de 34,4 mm: 1920 ÷ 3440 = 0,558.

```powershell
& $STAB verify "file=$LOG" skip=30 take=180 pxc=0.558 cpm=100 L=0 still=22 thr=3.8 hold=47 side=30 fade=6.8
```

Use os valores que estavam ligados quando você gravou. **`L` é a Latency:** se ela estiver errada aqui, a comparação sai errada.
- **Replay com zona, diferença para o real:** deve ficar bem abaixo de 1 px (RMS); num log de teste deu 0,13. Se der vários pixels, algum valor do comando não bate com o que estava ligado.
- **congelado:** quanto do tempo o cursor ficou imóvel com a caneta parada.

## 4. Comparar ajustes

```powershell
& $STAB eval "file=$LOG" skip=30 take=420 pxc=0.558 "cfg=@tools\StabLab\perfis.txt" compact=1
```

Edite o `perfis.txt` para testar os seus. Lá, a 100 pontos por mm, `r0=4.7` é Hold zone 47, `rlat=3` é Side zone 30 e `fade=0.68` é Zone fade speed 6,8. Compare sempre com a linha **sem zona** do mesmo log.

| Coluna | O que é | Melhor |
|---|---|---|
| hold px/50ms | quanto o cursor anda com a caneta parada | menor |
| land extra | vai e volta logo depois de parar | menor |
| fuzz | tremor de lado em movimento | menor |
| **fast 3** | ms para andar os 3 primeiros pontos numa arrancada | perto da linha sem zona |
| **slow 2** | ms para andar 2 pontos num começo lento | perto da linha sem zona |
| lag1-3, lag3-10 | atraso em movimento | perto de 0 |

**Não escolha só pelo cursor mais parado.** Mais firmeza costuma custar atraso em `fast 3` e `slow 2`, e é isso que se sente como cursor preso. Se dois ajustes empatarem, fique com o mais rápido.

Para ver o tremor da sua mão por frequência:

```powershell
& $STAB spectrum "file=$LOG" skip=30 take=420
```

## 5. Proporção e rotação da área

```powershell
python -I -X utf8 tools\aspect.py 2026-12-01
```

Troque a data pelo dia em que começou a usar a área atual. Ele lê os replays locais do osu! stable na pasta padrão (`%LOCALAPPDATA%\osu!`). A primeira vez indexa todos os mapas e pode levar vários minutos.

- **vertical/horizontal:** entre 0,995 e 1,005, não mexa. Se for diferente e o intervalo (IC95) não incluir 1, multiplique a altura da área por esse número.
- **rotação:** até uns 0,5° não precisa mexer.
- **Use bastante dado:** uns 50 mil saltos ou mais. Em poucos dias o número oscila com os mapas que você jogou (num teste, dez dias deram 1,015 e o mês inteiro, 1,004). Só mexa se as quinzenas, no fim da saída, concordarem.

## 6. Testar jogando
- Troque **uma** coisa por vez e jogue os mesmos mapas com cada ajuste.
- Alterne (A, B, A, B) em vez de jogar tudo de um e depois tudo do outro: aquecimento e cansaço enganam.
- Diferenças pequenas não aparecem em poucos mapas. Se não sentir nada, fique com o mais simples.
