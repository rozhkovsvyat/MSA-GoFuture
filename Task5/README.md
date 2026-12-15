# Task5. Мультитенантная платформа

## Результат

- [ADR модели изоляции](ADR-005-tenant-isolation.md)
- [C2/C3 IAM и onboarding](tenant-platform-c2.puml)
- [Поток onboarding](onboarding.md)
- [Матрица ролей](access-matrix.md)
- [Мониторинг tenants](tenant-monitoring.md)

Партнёр получает tenant в выбранной региональной ячейке. IAM выдаёт tenant-scoped claims, Kafka ACL и RLS ограничивают данные. Для регулируемых партнёров используется dedicated cell tier.

![IAM и onboarding](tenant-platform-c2.png)
