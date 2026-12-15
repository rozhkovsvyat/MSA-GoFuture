# Топология Kafka и партиционирование

## Кластеры и топики

Kafka разворачивается отдельно внутри каждой ячейки. Replication factor RF=3, репликация брокеров — минимум 3, `min.insync.replicas=2`, межкластерная передача ограничена обезличенными analytics-агрегатами.

| Topic | Назначение | Период хранения | Партиции на ячейку | Ключ |
|---|---|---:|---:|---|
| `booking.lifecycle.v1` | создание, подтверждение, отмена | 7 дней | 128 | region:tripId |
| `driver.location.v1` | координаты и availability | 24 часа | 512 | region:driverId |
| `pricing.decisions.v1` | quote и surge | 7 дней | 128 | region:tripId |
| `fraud.decisions.v1` | risk решения | 30 дней | 64 | region:tripId |
| `payments.lifecycle.v1` | ledger события | 365 дней | 64 | region:paymentId |
| `bank.commands.v1` | команды Bank Integration | 30 дней | 64 | region:paymentId |
| `bank.results.v1` | нормализованные ответы банка | 365 дней | 64 | region:paymentId |
| `notification.commands.v1` | уведомления | 7 дней | 32 | region:aggregateId |
| `analytics.sanitized.v1` | обезличенные агрегаты | 90 дней | 128 | region:window |
| `*.retry`, `*.dlq` | задержка и ручной replay | 30 дней | как основной | исходный ключ |

## Расчёт

Размер задаётся по пиковому потоку, а не по числу одновременных поездок. Для первой оценки принимается 500 тысяч активных поездок, обновление location раз в 5 секунд и коэффициент запаса 2. Это около 200 тысяч событий location в секунду, поэтому `driver.location` получает 512 партиций при целевой обработке до 500 событий/с на consumer task. Для lifecycle-потока принимается 20 тысяч событий/с, 128 партиций дают запас при 160 событиях/с на task. Значения проверяются load-test перед production и меняются только совместимым планом расширения.

Порядок внутри одной поездки сохраняется ключом `regionId:tripId`. Переезд поездки между регионами создаёт новый aggregate sequence и ссылку `handoffId`, а исходная ячейка публикует `TripRegionHandoffRequested`.
