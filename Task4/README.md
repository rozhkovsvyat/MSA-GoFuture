# Task4. Платформа данных для ML и BI

## Результат

- [ADR платформы данных](ADR-004-data-platform.md)
- [C4 pipeline](data-pipeline-c4.puml)
- [Описание потока](data-pipeline.md)
- [Качество данных](data-quality.md)

Платформа использует события из всех доменных сервисов, Flink для realtime features, Spark для batch training, ClickHouse для аналитических витрин и DataLens для BI. Raw PII остаётся в региональном контуре.

![Data pipeline C4](data-pipeline-c4.png)
