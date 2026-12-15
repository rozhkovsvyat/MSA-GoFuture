# Качество данных

| Этап | Контроль | Реакция |
|---|---|---|
| Producer | schema registry, required envelope, enum validation | reject до публикации |
| Kafka | duplicate eventId, ordering key, lag | inbox dedupe, alert на lag |
| Flink | watermark, late-event window, null/range checks | side output в quarantine |
| Lake | checksum, partition completeness, lineage | batch blocked до исправления |
| Feature Store | freshness, drift, coverage, region scope | fallback на last-known-good feature |
| Model | offline metrics, shadow comparison, fairness by region | rollout stop и rollback |
| ClickHouse | reconciliation с source counts, freshness | витрина marked stale |
| DataLens | tenant/region row policy, dashboard freshness | скрыть stale panel и alert |

Минимальные SLO качества: 99,9% событий проходят schema validation, 99% features моложе 60 секунд в realtime, 100% payment aggregates сверяются с ledger, доля quarantine для критических topics равна 0.1% или ниже. Метрики публикуются по `regionId`, а `tenantId` в общих панелях хешируется.
