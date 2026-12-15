# Verification receipt

## Scope

Проверен архитектурный пакет без запуска прикладного кода. Цель проверки — доказать полноту сдаваемых файлов, связность локальных ссылок, рендер диаграмм и ключевые архитектурные ограничения.

## Commands

```text
python3 tools/verify.py .
PLANTUML_JAR=/tmp/plantuml.jar python3 tools/render.py .
```

Результат `verify.py`:

```text
OK: 34 required artifacts, 8 diagrams with PNG/SVG, local links, ADR sections and 7 invariants
```

Рендер PlantUML построил 8 PNG и 8 SVG. Визуально просмотрены C2 To-Be, C4 failover и C2 IAM/onboarding. Подписи читаются, красная легенда присутствует на диаграммах Task3.

## Проверенные инварианты

- Payments не имеет прямой связи с внешним банком в C2. Только Bank Integration Service вызывает внешний REST/SOAP/API.
- Kafka choreography, local Payments state machine, partition key и RF=3 присутствуют в ADR и топологии.
- Task3 содержит geo-routing, replication, failover, security C2 и таблицу RTO/RPO.
- Task4 содержит Flink/Spark pipeline, schema validation, quarantine и freshness controls.
- Task5 содержит RLS/tiered isolation, SSO, onboarding и tenant-scoped access matrix.
- В каждом ADR есть контекст, требования, решение, альтернативы и компромиссы.

## Ограничения проверки

Репозиторий содержит архитектурные артефакты, как требует курс. Runtime Kafka, нагрузочный прогон и юридическое согласование политики регионов в учебное задание не входят. Перед production нужны capacity test, game day и legal approval.
