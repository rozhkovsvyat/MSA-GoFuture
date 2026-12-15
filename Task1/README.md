# Task1. Проектируем домены

## Результат

- [ADR и ограничения](ADR-001-domains.md)
- [Нефункциональные требования](nfr.md)
- [Карта сервисов](service-map.md)
- [Порядок выделения](extraction-order.md)
- [Обратная совместимость](backward-compatibility.md)
- [План миграции данных](migration-plan.md)
- [Дорожная карта на год](roadmap.md)
- [C2 To-Be](c2-to-be.puml)

C2 показывает доменные сервисы, локальную Kafka-шину и Bank Integration Service. Банковский API вызывается только шлюзом после Kafka-команды от Payments.

![C2 To-Be](c2-to-be.png)
