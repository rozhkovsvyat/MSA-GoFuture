# План миграции данных

| Владелец | Источник AS-IS | Целевое хранилище | Перенос | Cutover | Откат |
|---|---|---|---|---|---|
| Geography | geo tables + Elasticsearch | Geography DB + local index | snapshot + CDC, контроль checksum | регион за регионом | вернуть ACL к legacy read |
| Driver | driver/location tables | Driver DB + location stream | backfill профилей, location только через outbox | dual-read 24 h | остановить consumer, продолжить legacy |
| Booking | trips, stops | Booking DB | snapshot, CDC, immutable event history | tenant/region flag | routing обратно к ACL |
| Pricing | tariffs, surge rules | Pricing DB + feature cache | versioned backfill, recalculation | quoteVersion gate | оставить старую tariff version |
| Fraud | risk decisions | Fraud DB + feature store | только нужные признаки, TTL и hash | decision source flag | fallback на legacy rule |
| Payments | ledger и authorizations | Payments ledger | append-only snapshot + CDC, reconciliation | paymentId ownership lock | freeze new writes, replay outbox |
| Payouts | payout rows | Payouts DB | snapshot + bank reference reconciliation | partner cohort | manual hold payouts |
| Notification | templates, delivery history | Notification DB | templates first, history archive | channel flag | legacy Celery worker |
| Analytics | ClickHouse tables | regional data pipeline | historical backfill from immutable exports | watermark checkpoint | повторить batch from checkpoint |

## Общие правила

1. Перед backfill фиксируется watermark и checksum исходных строк.
2. CDC идёт в Kafka с `sourceVersion` и `migrationRunId`.
3. Dual-write выполняется через outbox, прямой SQL dual-write запрещён.
4. Cutover требует нулевого необработанного lag, совпадения контрольных сумм и 24 часов shadow-read.
5. Окно простоя для критического пути — 0 минут. Допускается короткое read-only окно для административных справочников.
6. Откат означает возврат маршрута, сохранение новых событий и последующий replay. Двойная запись внешнего банковского эффекта запрещается idempotency key.
