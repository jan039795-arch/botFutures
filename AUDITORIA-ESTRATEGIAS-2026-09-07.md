# Auditoría de estrategias PAPER — 7 de septiembre de 2026

Corte de estados: aproximadamente 17:00 UTC (11:00 CDMX). Revisión de código, estados, historiales, configuración de los runtimes y logs. No se modificaron procesos, balances, reglas ni configuración. Tres procesos activos, uno por cartera; escáner Ready con último resultado 0. BASE ya terminó.

## Resultados observados

| Cartera | Balance virtual | PnL realizado desde inicio | Cerradas / ganadas | Win rate | Profit factor neto |
|---|---:|---:|---:|---:|---:|
| BASE | $3,539.03 | +$39.03 (+1.12%) | 6 / 3 | 50.0% | 1.94 |
| V2 | $3,518.72 | +$18.72 (+0.53%) | 3 / 2 | 66.7% | 2.06 |
| DINÁMICA | $3,429.96 | −$70.04 (−2.00%) | 41 / 15 | 36.6% | 0.84 |
| TEMPRANA | $3,431.73 | −$68.27 (−1.95%) | 37 / 12 | 32.4% | 0.69 |

PF = suma de ganancias netas / valor absoluto de pérdidas netas. Los balances excluyen PnL flotante. DINÁMICA tiene un long KAS; V2 y TEMPRANA no tienen posiciones. No se consultó una cotización nueva para valorar KAS.

No son ventanas equivalentes: BASE inició 29/08 04:10 UTC y terminó 05/09 04:10; V2 inició 02/09 00:11; DINÁMICA 02/09 14:01; TEMPRANA 05/09 03:49. Desde la referencia comparativa de BASE ($3,544.72 el 02/09), su cambio fue −$5.69, no +$39.03. Ni la diferencia de fechas ni las tres operaciones de V2 permiten declarar un ganador.

## Hallazgos confirmados y prioridad

### 1. Precio cero por fallo de red contamina el drawdown (P0)

`Exchange/BinanceService.cs:102` devuelve 0 cuando falla GetPriceAsync. `Services/TradingBot.cs:649` lo utiliza para calcular PnL sin validar. El log `v2-runtime/logs/futuros-20260906.log`, alrededor de las líneas 97–113, muestra fallo DNS seguido de SOL a 0.0000 y pérdida flotante ficticia de $2,392.80. Ahí se fija el DD de 67.66%.

Propuesta: resultado de cotización con éxito/error, timestamp y frescura; excluir snapshots incompletos de equity/DD y mostrarlos como no disponibles. Restaurar la métrica solo tras reconstrucción auditable y respaldo. El 0.51% calculado antes a partir del balance/pico es caída actual, NO prueba del máximo drawdown histórico. Las otras carteras omiten precios inválidos y suman el resto: también deben marcar el snapshot incompleto en vez de asumir PnL cero para la posición sin precio.

### 2. Simulación de salidas y recuperación puede sesgar la evaluación (P0)

V2 (`TradingBot.cs:365` en adelante) procesa solo la última vela cerrada al volver de una desconexión. Puede omitir un SL/TP anterior. También utiliza extremos de toda la vela de entrada, aunque parte de ella ocurrió antes de entrar. Por ello el TP de SOL contabilizado al reiniciar el 06/09 necesita replay; no se concluye aquí que haya sido incorrecto.

TEMPRANA y DINÁMICA excluyen los extremos de una vela parcialmente mantenida, pero usan su cierre para detectar cruce y luego contabilizan el nivel fijo de SL/TP. Ejemplo: entrar a 100, stop 99.4, ver el cierre a 98 y contabilizar 99.4 no prueba ejecución a ese precio. Con OHLC no se conoce el orden de los extremos. Un gap puede atravesar el nivel sin posibilidad de ejecución exacta.

Propuesta: motor común que reconstruya cronológicamente datos posteriores a la entrada, use velas 1m o trades para resolver salidas, y registre bid/ask, timestamp, deslizamiento y ambigüedad. Para stops cruzados por gaps, fill al primer precio ejecutable, no garantía del nivel. Separar hora simulada y hora de registro. Mantener las convenciones visibles en los informes y utilizar el mismo motor en backtest y forward.

### 3. Costos consumen la ventaja observada (P1)

| Cartera | PnL antes de costos/funding | Comisiones + deslizamiento simulados | Funding | Neto |
|---|---:|---:|---:|---:|
| DINÁMICA | +$34.70 | −$106.42 | +$1.67 | −$70.04 |
| TEMPRANA | −$7.34 | −$60.88 | −$0.06 | −$68.27 |

Cálculos derivados de PnlAbsolute / NetPnlPercent para recuperar margen de cada operación. Son costos modelados, no facturas reales de Binance. El modelo configura 0.04% de comisión y 0.03% de slippage por lado; con 10x, son 1.4% sobre margen por ida y vuelta. No se deben bajar artificialmente para fabricar rentabilidad.

TEMPRANA: SL 6% y TP 12% son sobre margen apalancado. A 10x equivalen a movimientos de precio de 0.6% y 1.2%. Después de costos quedan aproximadamente −7.4% y +10.6% sobre margen: relación neta 1.43, umbral teórico de acierto 41.1% antes de funding. Acierto actual 32.4%.

Las 37 entradas registradas tienen ATR superior a 0.6%; mediana de ATR redondeado en logs: 1.4%. Las 37 operaciones cerraron en menos de 30 minutos, 20 dentro de la vela de entrada. Es evidencia para investigar stops dentro de la fluctuación habitual; no demuestra por sí sola que ampliar stops mejorará resultados.

### 4. Interés abierto de TEMPRANA mezcla cantidad con precio (P1)

`EarlyMomentumScannerService.cs:68` calcula OI en USD = openInterest × markPrice. `EarlyMomentumPaperBot.cs:169` compara esos valores y exige +0.25%. Con cantidad constante y precio +1%, la condición puede pasar. No constituye confirmación independiente de crecimiento de contratos.

Propuesta: guardar cantidad de OI y valor USD por separado, comparar cantidad a intervalos fijos y alinear las observaciones con las velas. Rechazar confirmaciones obsoletas tras una desconexión. El crecimiento de OI tampoco identifica por sí solo compradores direccionales: cada contrato tiene contraparte.

Binance documenta `sumOpenInterest` y `sumOpenInterestValue` por separado; el endpoint histórico consultado ofrece el último mes. Un backtest de seis meses con ese filtro necesita archivo propio u otra fuente histórica: no sustituir OI antiguo por el actual.

### 5. DINÁMICA tiene asimetría por dirección (hipótesis, P1)

- Long: 28 operaciones, 8 ganadas (28.6%), PnL −$159.40.
- Short: 13 operaciones, 7 ganadas (53.8%), PnL +$89.36.

Conviene probar filtro de régimen y parámetros por dirección; no convertir el bot a short-only a partir de 13 operaciones. Se observan pérdidas simultáneas en ICP/IOST y ARB/MARSCOIN: investigar exposición correlacionada. No borrar símbolos por una o dos pérdidas; esa selección retrospectiva sobreajusta.

### 6. Trazabilidad insuficiente para optimizar con rigor (P1)

Al cerrar, el historial no conserva todas las variables de entrada que sí tenía la posición (score, motivo, ATR, OI, etc.). Los logs ayudan a reconstruir parte, pero no son un dataset completo. Deben persistirse features, precios y timestamps, versión de estrategia/configuración, costos, excursión favorable/adversa y motivos de rechazo.

Revisiones anteriores usaron por error `Sort-Object LastWriteTime-Descending`: falta un espacio y puede seleccionar logs antiguos. Revisar stderr vacío tampoco descarta fallos: hay errores DNS y reintentos Telegram en el log de aplicación. El seguimiento debe usar `Sort-Object -Property LastWriteTime -Descending` y validar timestamps dentro del contenido/checkpoints, especialmente en archivos abiertos.

## Plan de mejoras a validar

1. Corregir integridad de datos, recuperación y fills. Pruebas con precio cero, gaps, extrema anterior a entrada, vela que toca ambos niveles, reinicio tras varias velas e idempotencia. Guardar resultados corregidos separados del historial original.
2. Crear baseline reproducible con datos y costos congelados. Reconciliar los trades actuales con el motor corregido antes de usar su PF como criterio de selección.
3. Experimento A — stops por volatilidad: probar solo 1.0 y 1.5 ATR; TP inicial a 2 veces la distancia del stop. Recalcular tamaño para conservar el mismo riesgo monetario y los topes actuales. Filtrar por spread/costo frente al movimiento objetivo. No aumentar margen para compensar menor frecuencia.
4. Experimento B — calidad de entrada: OI por cantidad, tendencia 1h alineada con entrada 15m y ruptura con retesteo. Probar una modificación por vez para atribuir resultados; evaluar long y short por separado. La pauta de velas es una variable observable, no una predicción garantizada.
5. Medir riesgo agregado por posiciones correlacionadas y límite diario de pérdida en una variante de riesgo. Una pausa tras tres pérdidas es una hipótesis a contrastar; puede evitar pérdidas o saltarse la siguiente ganadora.
6. Validación temporal fuera de muestra, por régimen, dirección y día. Comparar PF neto, expectativa por trade, DD de equity validado, costos, tiempo expuesto y número de operaciones. Estresar costos a 1.5x y 2x y medir sensibilidad a pequeños cambios de parámetros.

No existe un umbral mágico de 50 operaciones. Es un punto de revisión, no certificación estadística. Candidata útil: resultados positivos fuera de muestra en varias ventanas, estabilidad ante costos y parámetros, sin depender de un solo activo/día. BASE y V2 tienen muy pocas operaciones; DINÁMICA y TEMPRANA todavía no muestran ventaja neta en esta ventana.

## Fuentes

- Estados locales: `src/Futuros.Bot/bin/Release/net10.0/data/bot_state.json`, `v2-runtime/data/bot_state.json`, `dynamic-runtime/data/opportunity_paper_state.json`, `early-runtime/data/early_momentum_state.json`.
- Código en `src/Futuros.Bot/Services/` y `src/Futuros.Bot/Exchange/`, configuraciones de los runtimes y logs de aplicación.
- [Binance USDⓈ-M: datos de mercado, OI histórico y libro de órdenes](https://developers.binance.com/en/docs/catalog/core-trading-derivatives-trading-usd-s-m-futures/api/rest-api/market-data), consultado el 07/09/2026.

Alcance: auditoría y propuesta. No se ejecutó un backtest nuevo ni se desplegó una estrategia nueva. No se ha demostrado que las propuestas eleven ganancias; ese es el objetivo de los experimentos.
