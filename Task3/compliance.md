# Стратегия комплаенса и резидентности

Документ задаёт технические меры. Юридическая команда утверждает применимость норм, основания обработки, сроки хранения и трансграничные механизмы до запуска страны.

| Юрисдикция | Источник для legal register | Техническая политика |
|---|---|---|
| Сингапур | Personal Data Protection Act, PDPC | tenant/region tag, локальное хранение PII, audit access, retention/deletion workflow |
| Индонезия | Закон №27/2022 о защите персональных данных | отдельная SEA-ID cell, ключи шифрования в локальном KMS, локальный DSAR queue |
| Бразилия | LGPD, Lei nº 13.709/2018 | LATAM-BR cell, purpose/consent registry, data subject request и incident audit |
| Россия | локальная политика персональных данных и legal register | RU-1 cell, отдельный key hierarchy, export только обезличенных агрегатов |

## Контроли

1. `regionId` и `jurisdiction` назначаются при регистрации субъекта и проверяются на каждом command.
2. PII хранится в региональной PostgreSQL и объектном хранилище с envelope encryption. Ключи разделены по ячейкам.
3. Kafka global topic принимает только агрегаты с токенизированным `tenantIdHash`. Schema Registry отклоняет restricted fields.
4. IAM использует least privilege, SSO и MFA. Доступ к PII записывается в immutable audit stream.
5. Retention policy удаляет или анонимизирует данные по классу и юридическому основанию. Удаление распространяется через локальные сервисы и проверяется отчетом.
6. DSAR, breach и legal hold имеют отдельные workflow. Экспорт данных проходит approval и журналируется.
7. Bank Integration хранит только минимальный reference внешней операции. Карточные реквизиты остаются у платёжного провайдера.

Источники: [AWS regions](https://docs.aws.amazon.com/global-infrastructure/latest/regions/aws-regions.html), [Yandex Cloud regions](https://yandex.cloud/en/docs/overview/concepts/region), [Singapore PDPC](https://www.pdpc.gov.sg/overview-of-pdpa/the-legislation/personal-data-protection-act), [Indonesia PDP Law](https://jdih.komdigi.go.id/produk_hukum/view/id/832/t/crc32/), [Brazil LGPD](https://www.gov.br/fazenda/pt-br/acesso-a-informacao/acoes-e-programas/protecao-de-dados-pessoais/sobre-lgpd).
