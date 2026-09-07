# PAPER R2 — mejoras y nuevo experimento

Desplegado y verificado el 7 de septiembre de 2026, aproximadamente 11:56 CDMX.
El usuario autorizó explícitamente reiniciar desde cero con 3500 virtuales por bot y logs nuevos.

## Estado confirmado

| Cartera | Tarea existente | PID verificado | Capital inicial | Riesgo por entrada | Máximo de posiciones |
|---|---|---:|---:|---:|---:|
| V2 | FuturosPaperPortfolioV2 | 20596 | 3500 | 0.50% | 5 |
| Dinámica | FuturosOpportunityPaper | 19148 | 3500 | 0.50% | 5, máximo 3 en la misma dirección |
| Temprana | FuturosEarlyMomentumPaper | 12116 | 3500 | 0.25% | 1 |

Una instancia por cartera, las tres Running. El escáner FuturosOpportunityScanner completó correctamente su primera ejecución (resultado 0) y quedó Ready para sus ejecuciones horarias. No es otra cartera. BASE permaneció terminada; no fue reactivada.

Inicio: 2026-09-07 17:54:22 UTC, aproximadamente 11:54 CDMX.
Fin configurado: 2026-09-14 17:54:18 UTC, aproximadamente 11:54 CDMX.
Los tres primeros estados confirman balance 3500, cero operaciones, cero posiciones y DD cero. Temprana ya registra vigilancia de PUMPUSDT, sin entrada al corte. No es una recomendación de compra.

Telegram obligatorio: las tres carteras superaron la prueba de token y envío al chat antes de comenzar el ciclo. No se muestran ni copian credenciales en este informe. Ningún error/warning encontrado en los nuevos logs al corte. La comprobación pública del SDK de precio y spread también fue exitosa.

## Cambios implantados

- Cotizaciones: errores, precios no positivos y timestamps obsoletos producen rechazo; no se contabiliza una equity parcial ni un precio cero como pérdida. Entradas V2/dinámica usan ask/bid público válido y rechazan spread superior a 0.10%. Temprana usa ask y verifica spread/frescura.
- Motor OHLC común para backtester y las tres carteras: stop conservador cuando ambos niveles se tocan, gaps adversos al precio de apertura, ninguna atribución de extremos previos a la entrada y trailing basado en el pico anterior, no retrospectivo. Una vela parcialmente mantenida solo puede usar el cierre observado después de entrar; ese cierre no se sustituye por un stop más favorable.
- V2 recupera todas las velas pendientes, rechaza huecos y registra hora simulada separada de la hora de contabilización. Funding obligatorio antes de confirmar un cierre. Se agregó lock de instancia, validación del ledger y rechazo de estados ilegibles/incompatibles en vez de reiniciar balance silenciosamente. Las entradas se persisten inmediatamente.
- El límite diario de V2 pausa entradas, no la gestión de posiciones. Se determina desde el ledger, por lo que un reinicio no elimina la pausa.
- Dinámica: tendencia de 12h alineada con el lado de la entrada, máximo tres posiciones del mismo lado, máximo 80% del balance en margen agregado, límite diario realizado del 2%, rechazo de informes/precios obsoletos y desviación de precio superior a 0.5% desde el escaneo. No se cambió a short-only.
- Temprana: comparación de cantidad de interés abierto, no valor USD, en puntos históricos contiguos de 15 minutos alineados con el cierre. Las observaciones faltantes, antiguas o separadas por un intervalo perdido no confirman compras.
- Temprana: stop = máximo entre el mínimo anterior (6% sobre margen) y 1 ATR de 15m multiplicado por el apalancamiento; objetivo = 2 veces esa distancia. El tamaño se reduce para mantener 0.25% de riesgo nominal incluyendo costos. Trailing se activa a 1R y deja 1R de distancia. Límite diario realizado del 1%; spread máximo 0.10%. Los gaps pueden superar el riesgo nominal.
- La posición temprana y el trade cerrado conservan ATR, spread, score, crecimiento de OI, motivo, niveles y versión. Los cierres de las tres carteras identifican versión de ejecución; dinámica conserva score/motivo.
- Cada cartera conserva `data/deployment-baseline-r2.json` y `data/equity-audit-r2.json` para comparar la nueva etapa y su drawdown muestreado con cotizaciones válidas.

Se preservan comisiones 0.04% por lado y slippage modelado 0.03% por lado, y apalancamiento 10x. PAPER ONLY continúa fijado en código y configuración; no se incorporaron endpoints de órdenes ni claves de trading.

Los mensajes iniciales de Temprana aún muestran SL/TP fijos anteriores como valores de configuración: los niveles efectivos para las nuevas posiciones se calculan por ATR y quedan guardados en cada posición/trade. Los campos `Version` V1 de los estados designan el esquema JSON, no el binario desplegado.

## Validación

- Compilación Release net10.0: cero warnings, cero errores.
- `paper-safety-self-test`: 22 comprobaciones (precios cero, gaps long/short, extremos preentrada, trailing previo, OI, tamaño por ATR y límite diario).
- `opportunity-recovery-self-test`: 30 comprobaciones (replay, checkpoints/idempotencia, OHLC ambiguo, historia incompleta, profit lock con gap, entre otras).
- `early-momentum-self-test`: 12 comprobaciones.
- `self-test`: backtesting, sweep, walk-forward y analogías: correcto.
- `paper-market-check-v2`: lectura pública con el SDK de precio/ask: correcta.
- SHA256 del DLL idéntico en los cuatro runtimes: `5E78BCB440B1CC752E020878BB5667865071CBA8FA7A2F149952606331351799`.

Estos son tests de corrección y funcionamiento, no una nueva prueba histórica de rentabilidad.

## Respaldo y limpieza autorizada

- Respaldo anterior al mantenimiento: `upgrade-backups/20260907-112501` (runtimes, estados, configuraciones y definición de tareas).
- Historial/posiciones y logs retirados de las carpetas activas al reiniciar: `upgrade-backups/clean-start-20260907-115418`.
- Se movieron, no destruyeron: son recuperables. La posición PAPER KAS anterior quedó únicamente en el archivo histórico, fuera del experimento nuevo; no se envió ninguna operación al exchange.
- No restaurar estados antiguos encima de carteras activas. Para recuperación, detener primero la tarea afectada y revisar qué tramo de historial se desea conservar.

El seguimiento existente fue actualizado a estas tres carteras, incluye Temprana, excluye BASE, usa las nuevas referencias y fechas y revisa cada seis horas. No debe reiniciar tareas deshabilitadas por mantenimiento ni modificar estrategia o balance.

## Límites y evaluación pendiente

Esta versión sigue usando OHLC de 1h en V2/dinámica y 15m en Temprana, no ticks ni un replay de 1m. Sus fills y horas intrabar son aproximaciones conservadoras. El backtest comparte la función de salida, pero no simula toda la infraestructura de ejecución/OI/funding del forward; no son equivalentes perfectos.

No se reescribieron ni recalcularon resultados históricos. El DD antiguo contaminado de V2 quedó en el respaldo; el nuevo DD empieza desde el reinicio solicitado. Un DD muestreado no garantiza captar el peor movimiento entre consultas.

Quedan para investigación posterior: replay intrabar de 1m, reconciliación de operaciones antiguas, retesteo de rupturas, estimación de correlaciones (el límite por lado es solo una protección simple), MAE/MFE y evaluación fuera de muestra con costos estresados. No se probó que 1 ATR sea óptimo ni que esta configuración obtenga ganancias. Comparar resultados netos nuevos, costos, cantidad de operaciones y distribución por dirección/activo; no promover a dinero real por unos pocos trades.

Los endpoints de cantidad/valor de OI y cotizaciones se verificaron contra la [documentación oficial de mercado de Binance](https://developers.binance.com/en/docs/catalog/core-trading-derivatives-trading-usd-s-m-futures/api/rest-api/market-data) y mediante lecturas públicas sin órdenes.
