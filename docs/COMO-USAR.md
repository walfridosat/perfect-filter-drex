# Como usar

## O que precisa
- Windows 10 ou 11 e **OpenTabletDriver 0.6.7**.
- Uma mesa que o OpenTabletDriver reconheça. O filtro foi feito e testado só na Wacom CTL-472.
- No osu! stable, **Raw Input ligado**: o modo de saída só ajuda quem lê raw input.

## Instalar
1. Feche o OpenTabletDriver, também no ícone perto do relógio.
2. Crie a pasta `%LOCALAPPDATA%\OpenTabletDriver\Plugins\Perfect Filter Drex Ver 2\` e copie `dll\PerfectFilterDrexVer2.dll` para ela.
3. Abra o OpenTabletDriver. Em **Filters**, ligue **Perfect Filter Drex Ver 2** e desligue os outros filtros. Não empilhe filtros.
4. Em **Output**, escolha **Drex v2 Absolute Mode (sem espera do DWM)**. A área e a rotação continuam as mesmas; confira antes de aplicar.
5. Aplique e salve.

## Ajustar para a sua área
Hold zone e Side zone são medidas na mesa. Para ter o mesmo efeito na tela, ajuste pela largura da sua área:

- Hold zone = 47 × largura (mm) ÷ 34,4
- Side zone = 30 × largura (mm) ÷ 34,4

Exemplo: numa área de 68,8 mm de largura, comece com 94 e 60.

## Perfis

| Opção | Mais solto | Padrão |
|---|---:|---:|
| Still smoothing | 20 Hz | 22 Hz |
| Motion smoothing | 60 Hz | 60 Hz |
| Motion threshold | 4 | 3,8 |
| Hold zone | 0 | 47 µm |
| Side zone | 30 µm | 30 µm |
| Zone fade speed | 6,8 mm/s | 6,8 mm/s |

O **mais solto** responde antes nos movimentos pequenos, mas o cursor parado treme mais. O **padrão** segura melhor o cursor em cima da nota.

## O que mexer quando algo incomoda

| O que você sente | O que fazer |
|---|---|
| Cursor preso no começo de movimentos pequenos | Baixe a Hold zone uns 10 a 15% por vez, ou zere |
| Cursor tremendo parado | Suba a Hold zone uns 5 a 10% por vez |
| Traço com tremor de lado | Suba um pouco a Side zone |
| Quer mais firmeza e aceita atraso | Latency em 1 ou 2 ms. Acima de 3 quase não ajuda |

Mude uma coisa por vez e jogue alguns mapas antes de mudar de novo. Para decidir com números, veja [COMO-TESTAR.md](COMO-TESTAR.md).

## Outras opções
- **Output rate, Emit on report e Boost threads:** deixe no padrão.
- **CPU affinity:** deixe vazio, a menos que saiba quais núcleos travam no seu PC.
- **CSV logging:** só para testar. Gasta perto de 1 GB por hora de caneta na mesa.

## Voltar atrás
Em Output, escolha **Absolute Mode**. Em Filters, desligue o Drex e ligue o filtro que usava. Aplique e salve. Para remover, feche o OpenTabletDriver e apague a pasta do plugin.

## OBS com osu! stable (placa NVIDIA)
Se o cursor engasga quando o OBS captura o jogo:
1. No Painel de Controle da NVIDIA, em "Configurações do programa", adicione o `osu!.exe`.
2. Mude **Método de apresentação Vulkan/OpenGL** para **Preferir em camadas na cadeia de troca DXGI**.
3. Feche e abra o osu!.

Efeito colateral: em tela cheia, o Alt+Tab pode voltar com a tela preta. Aperte Alt+Enter duas vezes ou jogue em janela sem borda.

## O que o filtro não faz
Não tira a oscilação da própria mão durante o movimento (6 a 12 Hz) e não corrige a mira. Os números medidos são de um PC e uma mesa só.
