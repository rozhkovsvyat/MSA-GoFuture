# Сквозной data pipeline

1. Booking, Driver, Pricing, Fraud, Payments, Payouts, Geography и Notification записывают доменное событие в outbox.
2. Региональный relay публикует событие в Kafka с `schemaVersion`, `regionId`, `tenantIdHash` и `traceId`.
3. Schema Registry проверяет совместимость. Quarantine topic принимает события, которые не прошли quality gate.
4. Flink строит окна спроса, availability водителей, surge и risk features. State хранится в checkpointed state и региональном Feature Store.
5. Spark выполняет исторический backfill и обучение моделей. Dataset получает `datasetVersion`, `sourceWatermark` и lineage.
6. Model Registry публикует candidate. Shadow traffic сравнивает candidate с active model. Rollout выполняется по региону и tenant cohort.
7. Curated aggregates пишутся в ClickHouse. DataLens читает только витрины с row-level фильтром региона и tenant.
8. Global exchange получает только сводные показатели, которые прошли PII classifier.
