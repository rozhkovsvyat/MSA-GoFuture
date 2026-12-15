# Мониторинг мультитенантной среды

Метрики имеют `regionId`, `tenantIdHash`, `service`, `tier` и `operation`. Сырые tenant names и PII в общие панели не попадают.

| Группа | Метрики | Алерт |
|---|---|---|
| SLO | request rate/error/latency per tenant | error > 1%, p95 выше tier SLO |
| Quotas | CPU, storage, Kafka bytes, DB connections | > 80% за 10 мин |
| Noisy neighbor | доля partitions, queue lag, throttles | один tenant > 25% cell capacity |
| Security | denied policy, break-glass, unusual export | любой break-glass page, spike deny |
| Onboarding | step duration, failed provision, smoke result | failure > 0 в production |
| Data | RLS violation test, cross-tenant query deny | любой violation page |
| Cost | cost per tenant/tier, forecast | budget > 90% |

Alertmanager маршрутизирует сигнал владельцу tenant и SRE. Dashboards используют row-level access, чтобы оператор видел только разрешённые tenants.
