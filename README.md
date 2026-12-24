# Perfect Filter Drex Ver 2

Filtro anti-chatter para o [OpenTabletDriver](https://opentabletdriver.net) 0.6.7, no Windows, feito para osu!. Tira o tremor da caneta quase sem atraso e só usa as posições da própria caneta.

## Instalar
1. Feche o OpenTabletDriver.
2. Copie [`dll/PerfectFilterDrexVer2.dll`](dll/PerfectFilterDrexVer2.dll) para `%LOCALAPPDATA%\OpenTabletDriver\Plugins\Perfect Filter Drex Ver 2\` (crie a pasta).
3. Abra o OpenTabletDriver, ligue **Perfect Filter Drex Ver 2** em Filters e desligue os outros filtros.
4. Opcional: em Output, escolha **Drex v2 Absolute Mode**. No osu! stable, ligue o Raw Input.

## Guias
- [Como usar](docs/COMO-USAR.md): instalação completa, ajustes para a sua área, o que mexer quando algo incomoda e como voltar atrás.
- [Como testar](docs/COMO-TESTAR.md): gravar um log, conferir o filtro no seu PC, comparar ajustes e checar a proporção da área.

## Como funciona
- **Relógio:** a hora em que o report chega pelo USB varia. O filtro reconstrói o relógio da mesa e usa a hora certa de cada amostra (`SampleClock`).
- **Suavização:** Whittaker–Henderson de ordem 3 com dois regimes. Parado, filtra forte; quando o movimento muda, passa para o leve. A troca é um teste estatístico, não um limite de velocidade (`AdaptiveEstimator`, `KernelBank`).
- **Zona de estabilidade:** segura o cursor com a caneta quase parada e some com a velocidade. Em movimento, tira só o tremor de lado (`HoldZone`).
- **Saída:** thread própria a 2000 Hz, que também envia assim que chega um report. Não aloca memória por amostra.
- **Drex v2 Absolute Mode:** no Windows 10, o `SendInput` às vezes trava esperando o compositor. Este modo envia por várias threads, e uma chamada presa não segura a próxima posição.

## Opções

| Opção | Padrão | Para que serve |
|---|---:|---|
| Latency | 0 ms | Atraso extra em troca de mais firmeza |
| Still smoothing | 22 Hz | Corte com a caneta parada ou em movimento constante |
| Motion smoothing | 60 Hz | Corte quando o movimento muda |
| Motion threshold | 3,8 | Quanto o movimento precisa mudar para trocar de regime |
| Motion release | 40 ms | Tempo para voltar ao regime forte |
| Window | 100 ms | Histórico usado |
| Outlier threshold | 8 | Descarta leituras absurdas |
| Hold zone | 47 µm | Zona com a caneta quase parada; 0 desliga |
| Side zone | 30 µm | Zona só para os lados, em movimento; 0 desliga |
| Zone fade speed | 6,8 mm/s | Velocidade em que a Hold zone some |
| Output rate | 2000 Hz | Ritmo de envio do cursor |
| CSV logging | desligado | Grava entrada e saída para análise; os arquivos ficam grandes |

Os padrões foram ajustados numa Wacom CTL-472, a uns 100 pontos por mm, com área pequena. Em outra mesa, comece por Hold zone e Still smoothing.

## Compilar
Precisa do .NET SDK 8 ou mais novo:

```
dotnet build -c Release src/OTD2
```

## Créditos
O projeto começou como uma alternativa ao [ThePerfectFilter](https://github.com/Vestaia/ThePerfectFilter), do Vestaia. O código daqui foi reescrito do zero.
