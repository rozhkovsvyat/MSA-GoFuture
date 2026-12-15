# Сценарии отказа и переключения

| Сценарий | Обнаружение | Переключение | RTO | RPO | Ограничение |
|---|---|---|---:|---:|---|
| один API pod | readiness probe, 3 ошибки | балансировщик убирает pod | 30 с | 0 | autoscaling |
| AZ потеряна | node/AZ health | quorum сохраняется на двух AZ | 1 мин | 0 | резерв capacity 30% |
| Kafka broker | under-replicated metric | лидер выбирается автоматически | 2 мин | 0 | RF=3, min ISR=2 |
| Postgres primary | exporter + Patroni health | sync standby promoted | 3 мин | 0 | запись блокируется на election |
| полный cell ingress | global probe | GeoDNS выбирает standby | 5 мин | 0 same-cell | residency gate |
| полный регион | SRE incident + synthetic trip | ручное подтверждение policy и standby | 15 мин | 0 для ledger same-jurisdiction | PII cross-border запрещён без approval |
| банк недоступен | Bank Integration timeout | операция `UNKNOWN`, status query/retry | бизнес-политика | 0 effects via key | платеж не считается завершённым |
| WAF false positive | rejection dashboard | rollback policy version | 5 мин | 0 | security approval |

Failover считается завершённым после успешного synthetic booking, driver assignment и payment status query. Возврат трафика выполняется отдельно после стабилизации и сверки ledger.

## Различающая пара

В первом прогоне отключается один Kafka broker. RF=3 сохраняет критический путь, latency остаётся в SLO. Во втором прогоне отключается весь ingress primary cell. GeoDNS направляет новый запрос в standby только после health probe и residency policy. Старый cell не получает записи после fencing token. Это различает локальную отказоустойчивость и региональный failover.
