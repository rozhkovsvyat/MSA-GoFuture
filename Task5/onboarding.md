# Автоматизированный onboarding партнёра

| Шаг | Владелец | Событие/эффект |
|---:|---|---|
| 1 | Partner Portal | заявка `PartnerOnboardingRequested` |
| 2 | Identity Service | организация и SSO connection созданы |
| 3 | Tenant Registry | выбран region, tier, quotas, data policy |
| 4 | Provisioner | schema/cell, Kafka ACL и encryption key подготовлены |
| 5 | Policy Service | роли и API scopes опубликованы |
| 6 | Integration Service | локальные map/payment endpoints проверены |
| 7 | Smoke Runner | synthetic booking и tenant isolation test |
| 8 | Partner Portal | `PartnerReady` и credentials handoff |

Состояние onboarding хранится в Tenant Registry. Каждый шаг идемпотентен по `onboardingId`. Ошибка публикует `PartnerOnboardingFailed` и откатывает только созданные ресурсы. Человек подтверждает legal documents, технические шаги выполняются автоматически.
