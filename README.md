# Futuros Bot 2.0

Bot de consola **paper-only** para investigación, backtesting y simulación en tiempo real con datos públicos de Binance Futures. Esta versión mantiene `Futuros` como base e incorpora la infraestructura de validación más útil de `BinanceGeminiBot`: simulación realista, ranking multivariable, barrido de parámetros y walk-forward.

> Ningún resultado histórico garantiza rendimiento futuro. Este binario no contiene rutas para enviar órdenes ni transferir fondos reales.

## Mejoras de la versión 2.0

- Tamaño de posición basado en riesgo y límite de margen.
- Comisión y slippage por cada lado del trade.
- Curva de capital mark-to-market y drawdown intratrade.
- Sharpe, Sortino, Calmar, expectancy, exposición y rachas de pérdidas.
- Sweep paralelo sobre variantes interpretables de cada estrategia.
- Walk-forward con selección en train y evaluación posterior fuera de muestra.
- Exportación JSON y CSV de resultados, sin incluir secretos.
- PAPER ONLY impuesto en código, aunque la configuración intente desactivarlo.
- Datos y señales en tiempo real usando únicamente endpoints públicos de Binance.
- Forward test paper alineado con el backtester: velas cerradas, orden conservador
  SL/TP, comisión, slippage, funding y tamaño por riesgo.
- Duración configurable y cierre automático con reporte final.
- Telegram con prueba de token/chat, cola asíncrona, reintentos y heartbeat.
- `test` y `realtime-check` son diagnósticos de solo lectura.
- Lectura cuantitativa de velas: cuerpo, mechas, volumen relativo, ATR, ADX,
  régimen EMA y pronóstico probabilístico mediante analogías históricas.
- Portafolio paper por símbolo con abstención explícita (`off`) cuando una
  estrategia no supera validación reciente y walk-forward.
- Barrido de riesgo descendente a nivel cartera, con margen compartido,
  concurrencia observada y drawdown agregado.

## Requisitos

- .NET SDK 10
- Token y chat de Telegram mediante `TELEGRAM_BOT_TOKEN` y `TELEGRAM_CHAT_ID`.
- No se requieren claves de Binance.

Parte de `src/Futuros.Bot/appsettings.template.json` para crear tu configuración local. `appsettings.json` está ignorado por Git.

El template inicia con estas barreras:

```json
{
  "Binance": {
    "UseTestnet": false
  },
  "PaperTrading": {
    "Enabled": true
  },
  "Safety": {
    "PaperOnly": true
  },
  "Telegram": {
    "Enabled": true,
    "Required": true,
    "BotToken": "",
    "ChatId": "",
    "HeartbeatMinutes": 60
  }
}
```

Las variables de entorno tienen prioridad sobre el JSON. También puede indicarse un `Telegram:CredentialsFile` local; ese archivo debe permanecer fuera de Git. Si Telegram es requerido y su prueba falla, el paper trading en tiempo real no inicia.

`UseTestnet=false` solo selecciona los datos públicos del mercado principal. No habilita trading porque el cliente no tiene credenciales y no existen llamadas mutables de Binance.

## Comandos

Ejecuta desde la raíz del repositorio:

```powershell
dotnet run --project src/Futuros.Bot -- backtest-all
dotnet run --project src/Futuros.Bot -- backtest 1
dotnet run --project src/Futuros.Bot -- backtest 6 BTCUSDT 180
dotnet run --project src/Futuros.Bot -- backtest-multi
dotnet run --project src/Futuros.Bot -- portfolio-backtest 180
dotnet run --project src/Futuros.Bot -- risk-sweep 180
dotnet run --project src/Futuros.Bot -- risk-sweep 540
dotnet run --project src/Futuros.Bot -- sweep all
dotnet run --project src/Futuros.Bot -- sweep supertrend
dotnet run --project src/Futuros.Bot -- walk-forward all 3
dotnet run --project src/Futuros.Bot -- walk-forward triple 3 SOLUSDT 180
dotnet run --project src/Futuros.Bot -- walk-forward donchian-20-10 3 SOLUSDT 540
dotnet run --project src/Futuros.Bot -- walk-forward active-9-34 3 SOLUSDT 180 defensive
dotnet run --project src/Futuros.Bot -- self-test
dotnet run --project src/Futuros.Bot -- test
dotnet run --project src/Futuros.Bot -- telegram-test
dotnet run --project src/Futuros.Bot -- realtime-check
dotnet run --project src/Futuros.Bot -- market-read
dotnet run --project src/Futuros.Bot -- paper-realtime 1
dotnet run --project src/Futuros.Bot -- paper-portfolio
dotnet run --project src/Futuros.Bot -- early-momentum-scan-v2
dotnet run --project src/Futuros.Bot -- early-momentum-paper-v2
dotnet run --project src/Futuros.Bot -- early-momentum-self-test
```

`backtest <n> [símbolo] [días]` y
`walk-forward <familia> <folds> [símbolo] [días] [perfil]` permite validar cada
activo sin editar la configuración. Los perfiles son `balanced`, `defensive`,
`trend` y `wide-volatility`.

`market-read` usa únicamente velas cerradas. Las figuras japonesas se tratan
como variables de contexto y nunca como una predicción determinista. El modelo
de analogías no abre operaciones por sí solo en el portafolio recomendado,
porque su primera prueba histórica no mostró una ventaja suficientemente estable.

`paper-portfolio` aplica la asignación de `PaperTrading:SymbolStrategies`. La
configuración experimental de cinco plazas usa BTC `triple`, ETH `ema-9-21`,
BNB `macd`, SOL `active-9-34` y XRP `rsi-7-25-75`. SOL es la candidata con la
validación individual más consistente; ETH, BNB y XRP permanecen estrictamente
en paper como exploración. Los identificadores aceptados son `triple`,
`ema-9-21`, `ema-13-34`, `ema-21-55`, `rsi-7-25-75`, `active-9-34`,
`active-13-34`, `active-13-55`,
`active-21-55`, `supertrend`, `ema`, `macd`, `triple-candle-gate`,
`supertrend-candle-gate` y `off`.

`RiskManagement:SymbolOverrides:<símbolo>` permite fijar SL, TP y trailing por
activo. El perfil paper actual de SOL usa salidas defensivas (SL 6%, TP 10.5%,
trailing 3% desde 5.6%) sin aumentar el riesgo de 1% por operación.

`paper-realtime 1` inicia el forward test de EMA 13/34. La configuración experimental
usa velas de 1h, BTC/ETH/BNB/SOL/XRP, riesgo de 0.5% por operación, cinco posiciones
máximas y una duración de siete días. El barrido 10%→0.25% seleccionó 0.5% al exigir
PF≥1 y drawdown de cartera ≤20% en 540 días. `PaperTrading:ForwardTestDays=0` lo deja activo hasta
que se cancele manualmente. Al vencer el plazo se cierran las posiciones virtuales,
se envía el resumen por Telegram y se escribe el reporte en `logs/`.

El forward test ignora señales antiguas al iniciar o reiniciar. Solo procesa una vez
cada vela cerrada y guarda balance, posiciones, última vela procesada e historial en
`data/bot_state.json`. El estado solo se restaura cuando estrategia, intervalo y lista
de símbolos coinciden.

Familias disponibles para `sweep` y `walk-forward`: `all`, `ema`, `rsi`,
`bollinger`, `macd`, `supertrend`, `triple`, `analog`, `candle-gate`,
`donchian`, `pullback` y `active-trend`.

`donchian` y `pullback` son familias experimentales. Deben superar walk-forward
en varias ventanas antes de incorporarse a `PaperTrading:SymbolStrategies`.
`active-trend` busca recuperaciones de precio o RSI dentro de una tendencia EMA
alineada; añade ADX, DMI, volumen, forma de vela y extensión ATR para evitar
convertir el aumento de frecuencia en entradas indiscriminadas.

Los reportes se guardan en `reports/` junto al ejecutable:

- `sweep-*.json`: ranking completo.
- `sweep-*-best-trades.csv`: operaciones de la mejor combinación.
- `walk-forward-*.json`: resultados train/test por fold.

## Cómo interpretar la optimización

El ranking no ordena únicamente por retorno. Combina profit factor, Sharpe, Sortino, Calmar, win rate y retorno; penaliza drawdown, rachas de pérdidas y muestras pequeñas.

Walk-forward vuelve a optimizar en cada ventana de entrenamiento y utiliza la configuración elegida en el periodo siguiente, que el optimizador todavía no ha visto. El veredicto global exige que al menos 60% de los folds sean robustos. Si el resultado dice sobreajuste, no debe promoverse a real.

## Estructura

```text
src/Futuros.Bot/
├── Backtesting/       Optimización, walk-forward, exportación y self-test
├── Exchange/          Cliente y barreras de seguridad de Binance
├── Models/            Velas, señales, opciones y resultados
├── Services/          Trading, backtesting, grid, arbitraje y persistencia
└── Strategies/        Estrategias intercambiables mediante IStrategy
```

## Verificación local

```powershell
dotnet build Futuros.slnx --no-restore
dotnet run --no-build --project src/Futuros.Bot -- self-test
```

El self-test usa velas sintéticas; no consulta Binance ni envía órdenes.

## Cuarta instancia: momentum temprano PAPER

`early-momentum-paper-v2` es una cartera aislada de una sola posición que busca
aceleración alcista antes de que el movimiento llegue a la zona extendida. Revisa
velas cerradas de 15 minutos cada cinco minutos y combina líderes por subida con
contratos de mayor liquidez. Una primera señal solo crea vigilancia; la entrada
virtual requiere una vela posterior que confirme ruptura y volumen, además de un
crecimiento mínimo del interés abierto.

Opera exclusivamente en PAPER con balance propio de $3,500, riesgo máximo de
0.25% por operación, margen máximo de 10%, SL 6%, TP 12%, trailing desde 5% y una
duración máxima de 12 horas. No contiene métodos para enviar órdenes a Binance.
El estado se guarda en `data/early_momentum_state.json` y usa un bloqueo exclusivo
para impedir dos escritores. La tarea programada debe ejecutar
`deploy/Run-EarlyMomentumPaper.ps1` contra `early-runtime`, separado de BASE, V2
y la cartera dinámica.

## Recuperación de la cartera dinámica PAPER

La tercera instancia recupera todas las velas cerradas pendientes, en orden, desde
el último checkpoint de cada posición. No reconstruye entradas que el escáner no
hizo durante una caída. Historia incompleta, funding no disponible o un estado
inconsistente bloquean la conciliación y las nuevas entradas.

Se conservan las reglas de salida: si una vela toca SL y TP se prioriza SL.
OHLC no permite conocer el orden ni la hora exacta intravela; se registra como
hora simulada de salida el cierre de esa vela, también para funding y cooldown.
`ExitCandleOpenTime`, `RecordedAt` y `BothLevelsTouched` permiten auditar esa
convención. El drawdown sigue siendo una estimación por snapshots, no una medición
continua de todos los extremos intravela durante una desconexión.

Antes de una conciliación manual, comprobar que `FuturosOpportunityPaper` está
detenida y respaldar `dynamic-runtime/data/opportunity_paper_state.json` y el
runtime. No compilar sobre los binarios activos de BASE o V2. Con el runtime
corregido instalado en `dynamic-runtime`, ejecutar:

```powershell
dotnet dynamic-runtime/Futuros.Bot.dll opportunity-recovery-self-test
dotnet dynamic-runtime/Futuros.Bot.dll opportunity-reconcile-v2
# Solo tras revisar la vista previa y el respaldo:
dotnet dynamic-runtime/Futuros.Bot.dll opportunity-reconcile-v2 --apply
Start-ScheduledTask -TaskName FuturosOpportunityPaper
```

La vista previa no modifica el estado. `--apply` concilia únicamente posiciones
existentes: no ejecuta el escáner ni abre entradas. Repetir la conciliación no
duplica velas/operaciones ya guardadas. El runtime mantiene un bloqueo exclusivo
del estado para impedir dos escritores simultáneos. Los parámetros de riesgo,
las estrategias y el balance inicial no cambian con la recuperación.
