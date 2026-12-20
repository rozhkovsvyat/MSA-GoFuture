#!/usr/bin/env python3
"""Deterministic checks for the GoFuture architecture package.

Run `python3 tools/verify.py` for the package and `python3 tools/verify.py --self-test`
to prove that every check can fail: the self-test copies the package to a temporary
directory, injects one violation per check and expects that check to report it.
"""

from __future__ import annotations

from pathlib import Path
import hashlib
import json
import os
import re
import shutil
import sys
import tempfile
import zlib


REQUIRED = [
    "README.md",
    "requirements-matrix.md",
    "AI-LOG.md",
    "verification.md",
    "Task1/README.md",
    "Task1/nfr.md",
    "Task2/README.md",
    "Task2/asyncapi.yaml",
    "Task2/event-catalog.md",
    "Task3/README.md",
    "Task3/jurisdiction-scenarios.md",
    "Task4/README.md",
    "Task5/README.md",
    "Task5/isolation.md",
    "PoC/GoFuture.Poc.csproj",
]

ADRS = [
    "ADR/ADR-000-target-direction.md",
    "Task1/ADR-001-domains.md",
    "Task2/ADR-002-events.md",
    "Task3/ADR-003-regions.md",
    "Task4/ADR-004-data-platform.md",
    "Task5/ADR-005-tenant-isolation.md",
    "Task2/ADR-006-kafka.md",
    "Task2/ADR-007-payment-gateways.md",
    "Task2/ADR-008-maps-integration.md",
    "Task3/ADR-009-failover-control-plane.md",
    "Task2/ADR-010-maps-quota.md",
    "Task2/ADR-011-payouts-cancellation.md",
    "Task3/ADR-012-cross-cell-trips.md",
    "Task1/ADR-013-provider-availability.md",
    "ADR/ADR-014-platform-tools.md",
    "ADR/ADR-015-transition-modes.md",
]

ADR_SECTIONS = [
    "## Функциональные требования",
    "## Нефункциональные требования",
    "## Контекст",
    "## Альтернативы",
    "## Решение",
    "## Недостатки, ограничения, риски",
    "## Связи",
]

PARTNER_DEFINITION = "своими данными, пользователями с ролями, настройками, договором и расчётами"


def read(root: Path, relative: str) -> str:
    return (root / relative).read_text(encoding="utf-8")


def slug(heading: str) -> str:
    """GitHub-style anchor for a Markdown heading."""
    text = heading.strip().lower()
    text = re.sub(r"[^\w\- ]", "", text)
    return text.replace(" ", "-")


def check_required(root: Path) -> list[str]:
    return [f"нет обязательного файла {r}" for r in REQUIRED if not (root / r).exists()]


PLANTUML_ALPHABET = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz-_"


def png_embedded_source(path: Path) -> str | None:
    """Исходник, который PlantUML записывает в PNG: чанк iTXt с ключом «plantuml»."""
    data = path.read_bytes()
    pos = 8
    while pos + 8 <= len(data):
        length = int.from_bytes(data[pos:pos + 4], "big")
        kind, body = data[pos + 4:pos + 8], data[pos + 8:pos + 8 + length]
        if kind == b"iTXt" and body.startswith(b"plantuml\0"):
            compressed = body[9]
            text = body[11:].split(b"\0", 2)[2]  # после тега языка и переведённого ключа
            text = zlib.decompress(text) if compressed else text
            return text.decode("utf-8").split("@enduml", 1)[0] + "@enduml"
        pos += 12 + length
    return None


def svg_embedded_source(path: Path) -> str | None:
    """Тело диаграммы из инструкции <?plantuml-src …?>: deflate и алфавит PlantUML."""
    match = re.search(r"<\?plantuml-src ([0-9A-Za-z_-]+)\?>", path.read_text(encoding="utf-8"))
    if not match:
        return None
    code, raw = match.group(1), bytearray()
    for start in range(0, len(code), 4):
        a, b, c, d = (PLANTUML_ALPHABET.index(ch) for ch in code[start:start + 4].ljust(4, "0"))
        raw += ((a << 18) | (b << 12) | (c << 6) | d).to_bytes(3, "big")
    return zlib.decompressobj(-15).decompress(bytes(raw)).decode("utf-8")


def puml_body(source: str) -> str:
    lines = source.strip().splitlines()
    if lines and lines[0].startswith("@startuml"):
        lines = lines[1:]
    if lines and lines[-1].strip() == "@enduml":
        lines = lines[:-1]
    return "\n".join(lines).strip()


def check_renders(root: Path) -> list[str]:
    """PNG и SVG должны быть отрисованы из текущего .puml.

    Время изменения файла после git clone ничего не говорит, поэтому сравнивается
    исходник, который PlantUML сам вкладывает в каждое изображение.
    """
    errors = []
    sources = sorted(p for p in root.rglob("*.puml") if "bin" not in p.parts and "obj" not in p.parts)
    if not sources:
        return ["нет PlantUML-исходников"]
    for source in sources:
        text = source.read_text(encoding="utf-8").replace("\r\n", "\n")
        expected = {".png": text.strip(), ".svg": puml_body(text)}
        for suffix, read_embedded in ((".png", png_embedded_source), (".svg", svg_embedded_source)):
            rendered = source.with_suffix(suffix)
            if not rendered.exists():
                errors.append(f"нет результата рендера {rendered.relative_to(root)}")
                continue
            embedded = read_embedded(rendered)
            if embedded is None:
                errors.append(f"в {rendered.relative_to(root)} нет исходника PlantUML")
            elif embedded.replace("\r\n", "\n").strip() != expected[suffix]:
                errors.append(f"{rendered.relative_to(root)} отрисован не из текущего исходника")
    return errors


def check_links(root: Path) -> list[str]:
    errors = []
    pattern = re.compile(r"\[[^]]+\]\(([^)]+)\)")
    ignored = ("http://", "https://", "mailto:")
    for path in root.rglob("*.md"):
        text = path.read_text(encoding="utf-8")
        for target in pattern.findall(text):
            if target.startswith(ignored):
                continue
            file_part, _, anchor = target.partition("#")
            target_path = (path.parent / file_part).resolve() if file_part else path
            if not target_path.exists():
                errors.append(f"битая ссылка {path.relative_to(root)} -> {target}")
                continue
            if anchor and target_path.suffix == ".md":
                headings = re.findall(r"^#+ (.+)$", target_path.read_text(encoding="utf-8"), re.M)
                if anchor not in {slug(h) for h in headings}:
                    errors.append(f"нет якоря {path.relative_to(root)} -> {target}")
    return errors


def catalog_events(root: Path) -> set[str]:
    text = read(root, "Task2/event-catalog.md")
    section = text.split("## События", 1)[1].split("\n## ", 1)[0]
    return set(re.findall(r"^\| `([A-Za-z]+)` \|", section, re.M))


def catalog_topics(root: Path) -> set[str]:
    text = read(root, "Task2/event-catalog.md")
    section = text.split("## События", 1)[1].split("\n## ", 1)[0]
    topics = set()
    for row in re.findall(r"^\| `[A-Za-z]+` \| `([^`]+)` \|", section, re.M):
        topics.add(row)
    return topics


def asyncapi_messages(root: Path) -> set[str]:
    text = read(root, "Task2/asyncapi.yaml")
    components = text.split("\ncomponents:", 1)[1]
    messages = components.split("\n  messages:", 1)[1].split("\n  securitySchemes:", 1)[0]
    return set(re.findall(r"^      name: ([A-Za-z]+)$", messages, re.M))


def asyncapi_addresses(root: Path) -> set[str]:
    found = re.findall(r"^    address: (.+)$", read(root, "Task2/asyncapi.yaml"), re.M)
    return {address.strip().strip("'\"") for address in found}


def normalize_topic(topic: str) -> str:
    return (topic.replace("<система>", "{system}").replace("<tenantId>", "{tenantId}")
            .replace("<топик>", "{topic}"))


def check_contract(root: Path) -> list[str]:
    errors = []
    events, messages = catalog_events(root), asyncapi_messages(root)
    for missing in sorted(events - messages):
        errors.append(f"событие каталога без сообщения в AsyncAPI: {missing}")
    for extra in sorted(messages - events):
        errors.append(f"сообщение AsyncAPI без строки в каталоге: {extra}")
    addresses = asyncapi_addresses(root)
    for topic in sorted(catalog_topics(root)):
        normalized = normalize_topic(topic)
        if normalized == "{system}__v1__command" or normalized == "{system}__v1__operation-result":
            if not ({"{system}__v1__command", "{bank}__v1__command"} & addresses):
                errors.append(f"топик каталога без канала AsyncAPI: {topic}")
            continue
        if normalized not in addresses:
            errors.append(f"топик каталога без канала AsyncAPI: {topic}")
    # В обменник сводной аналитики партнёр попадает только хешем: схема требует tenantIdHash и запрещает tenantId.
    doc = load_asyncapi(root)
    aggregate = payload_parts(doc, doc["components"]["messages"]["CityAggregateUpdated"])
    required = {field for part in aggregate for field in part.get("required", [])}
    forbidden = {field for part in aggregate for field in part.get("not", {}).get("required", [])}
    if "tenantIdHash" not in required or "tenantId" in required or "tenantId" not in forbidden:
        errors.append("CityAggregateUpdated: схема не требует tenantIdHash или не запрещает сырой tenantId")
    return errors


def check_adrs(root: Path) -> list[str]:
    errors = []
    for relative in ADRS:
        text = read(root, relative)
        for marker in ("Автор: Святослав Рожков", "Дата:", "Статус:"):
            if marker not in text:
                errors.append(f"{relative}: нет строки «{marker}»")
        for section in ADR_SECTIONS:
            if section not in text:
                errors.append(f"{relative}: нет раздела «{section}»")
        alternatives = text.split("## Альтернативы", 1)[-1].split("## Решение", 1)[0]
        if "Выигрыш" not in alternatives or "Цена" not in alternatives:
            errors.append(f"{relative}: в альтернативах нет колонок выигрыша и цены")
    return errors


def rels(puml: str) -> list[tuple[str, str]]:
    return re.findall(r"^(?:Bi)?Rel(?:_[UDLR])?\((\w+),\s*(\w+)", puml, re.M)


def check_flink(root: Path) -> list[str]:
    allowed = {"kafka", "clickhouse", "featureStore", "lake"}
    errors = []
    for relative in ("Task4/data-pipeline-c4.puml", "Task2/c2-events.puml"):
        for source, target in rels(read(root, relative)):
            if source == "flink" and target not in allowed:
                errors.append(f"{relative}: Flink связан с {target} в обход Kafka")
    return errors


def check_backups(root: Path) -> list[str]:
    text = read(root, "Task3/replication.puml")
    errors = []
    for node in ("SEA-ID-DR", "SEA-SG-DR", "RU-1-DR", "LATAM-BR-DR"):
        if f'"{node}' not in text:
            errors.append(f"Task3/replication.puml: нет отдельного резерва {node}")
    pairs = set(rels(text))
    for source, target in (("idDb", "idDrDb"), ("sgDb", "sgDrDb"), ("ruDb", "ruDrDb"), ("brDb", "brDrDb")):
        if (source, target) not in pairs:
            errors.append(f"Task3/replication.puml: нет репликации {source} -> {target}")
    targets = [t for s, t in pairs if s in {"idDb", "sgDb"}]
    if len(targets) != len(set(targets)):
        errors.append("Task3/replication.puml: ID и SG реплицируются в один резерв")
    return errors


def containers(puml: str) -> set[str]:
    return set(re.findall(r"^\s*Container(?:Db|Queue)?\((\w+),", puml, re.M))


SECURITY_ELEMENTS = ("waf", "ingressFw", "egressFw", "mesh", "secrets", "audit")
SECURITY_RELS = (("waf", "ingressFw"), ("ingressFw", "gateway"), ("waf", "audit"), ("gateway", "audit"),
                 ("secrets", "integrations"), ("integrations", "egressFw"),
                 ("egressFw", "bankApi"), ("egressFw", "mapsApi"), ("egressFw", "pushApi"))


def check_security_c2(root: Path) -> list[str]:
    """C2 Task3 = те же контейнеры, что в C2 Task1, плюс красные элементы защиты и их связи."""
    base, refined = read(root, "Task1/c2-to-be.puml"), read(root, "Task3/c2-security.puml")
    errors = []
    for alias in sorted(containers(base) - containers(refined)):
        errors.append(f"Task3/c2-security.puml: потерян контейнер Task1 {alias}")
    for alias in sorted(containers(refined) - containers(base)):
        line = next(l for l in refined.splitlines() if re.match(rf"^\s*Container(?:Db|Queue)?\({alias},", l))
        if '$tags="added"' not in line:
            errors.append(f"Task3/c2-security.puml: новый контейнер {alias} не выделен красным")
    for alias in SECURITY_ELEMENTS:
        if alias not in containers(refined):
            errors.append(f"Task3/c2-security.puml: нет элемента защиты {alias}")
    lines = {(s, t): l for l in refined.splitlines()
             for s, t in re.findall(r"^\s*(?:Bi)?Rel(?:_[UDLR])?\((\w+),\s*(\w+)", l)}
    for pair in SECURITY_RELS:
        if pair not in lines:
            errors.append(f"Task3/c2-security.puml: нет связи защиты {pair[0]} -> {pair[1]}")
        elif '$tags="added"' not in lines[pair]:
            errors.append(f"Task3/c2-security.puml: связь {pair[0]} -> {pair[1]} не выделена красным")
    if not any(s == "mesh" for s, _ in lines):
        errors.append("Task3/c2-security.puml: mTLS не связан с сервисами")
    base_aliases = containers(base)
    for (source, target), line in sorted(lines.items()):
        if source in base_aliases and target in base_aliases and '$tags="added"' not in line:
            errors.append(f"Task3/c2-security.puml: повторена внутренняя связь Task1 {source} -> {target}")
    return errors


def check_business_metrics(root: Path) -> list[str]:
    errors = []
    ids = [f"BM-{n:02d}" for n in range(1, 14)]
    for relative in ("Task1/nfr.md", "requirements-matrix.md", "Task2/monitoring.md"):
        text = read(root, relative)
        for metric in ids:
            if metric not in text:
                errors.append(f"{relative}: нет бизнес-метрики {metric}")
    roadmap = read(root, "Task1/roadmap.md")
    for metric in ("BM-01", "BM-02", "BM-06", "BM-07", "BM-08", "BM-10"):
        if metric not in roadmap:
            errors.append(f"Task1/roadmap.md: нет контрольной точки {metric}")
    return errors


def check_key_rules(root: Path) -> list[str]:
    """Определение партнёра, ответственность Maps Integration и протокол срока записаны полностью."""
    errors = []
    for relative in ("ADR/ADR-000-target-direction.md", "Task5/ADR-005-tenant-isolation.md", "Task5/README.md"):
        if PARTNER_DEFINITION not in " ".join(read(root, relative).split()):
            errors.append(f"{relative}: определение партнёра расходится с ADR-005")
    maps = read(root, "Task2/maps-integration.md")
    for needle in ("API-ключи", "Ротация", "Квота", "Выбор провайдера", "stale", "quota_exhausted"):
        if needle not in maps:
            errors.append(f"Task2/maps-integration.md: Maps Integration не владеет «{needle}»")
    gateways = read(root, "Task2/payment-gateways.md")
    for needle in ("executeBefore", "CALL_STARTED", "NOT_FOUND", "operationEpoch"):
        if needle not in gateways:
            errors.append(f"Task2/payment-gateways.md: в протоколе срока нет «{needle}»")
    return errors


CONTRACT_FINGERPRINT = "Task2/contracts/v1-fingerprint.json"


def load_asyncapi(root: Path) -> dict:
    import yaml  # PyYAML нужен проверкам контракта; без него проверка падает, а не пропускается

    return yaml.safe_load(read(root, "Task2/asyncapi.yaml"))


def payload_parts(doc: dict, message: dict) -> list[dict]:
    schemas = doc["components"]["schemas"]

    def resolve(node: dict) -> dict:
        return schemas[node["$ref"].rsplit("/", 1)[1]] if "$ref" in node else node

    payload = resolve(message["payload"])
    return [resolve(part) for part in payload.get("allOf", [payload])]


# Ограничения значения поля входят в контракт так же, как тип: снятый pattern или сдвинутая граница меняют отпечаток.
FIELD_CONSTRAINTS = ("pattern", "format", "minimum", "maximum", "exclusiveMinimum", "exclusiveMaximum",
                     "minLength", "maxLength", "const")
# Условия уровня схемы: if/then/else и запрет not, в том числе внутри вариантов oneOf.
SCHEMA_CONDITIONS = ("if", "then", "else", "not")


def _canonical(node) -> str:
    return json.dumps(node, ensure_ascii=False, sort_keys=True)


def schema_fingerprint(root: Path) -> dict:
    """Required fields, oneOf variants, conditions, property types, enums and value constraints of every payload."""
    doc = load_asyncapi(root)
    result = {}
    for name, message in sorted(doc["components"]["messages"].items()):
        required, properties, variants, conditions = set(), {}, [], []
        for part in payload_parts(doc, message):
            required.update(part.get("required", []))
            variants += [sorted(v.get("required", [])) for v in part.get("oneOf", [])]
            conditions += [_canonical({key: part[key]}) for key in SCHEMA_CONDITIONS if key in part]
            conditions += [_canonical({"oneOf": {key: v[key]}}) for v in part.get("oneOf", [])
                           for key in SCHEMA_CONDITIONS if key in v]
            for prop, spec in part.get("properties", {}).items():
                kind = spec.get("type") or ("const" if "const" in spec else "any")
                entry = {"type": kind}
                if spec.get("enum"):
                    entry["enum"] = sorted(spec["enum"])
                entry.update({key: spec[key] for key in FIELD_CONSTRAINTS if key in spec})
                properties[prop] = entry
        entry = {"required": sorted(required), "properties": properties}
        if variants:
            entry["variants"] = sorted(variants)
        if conditions:
            entry["conditions"] = sorted(conditions)
        result[name] = entry
    return result


def check_schema_compat(root: Path) -> list[str]:
    """The active contract may only gain optional fields; breaking changes use a new topic version."""
    baseline_path = root / CONTRACT_FINGERPRINT
    if not baseline_path.exists():
        return [f"нет отпечатка активного контракта {CONTRACT_FINGERPRINT}"]
    baseline = json.loads(baseline_path.read_text(encoding="utf-8"))
    current = schema_fingerprint(root)
    errors = []
    for name, old in baseline.items():
        new = current.get(name)
        if new is None:
            errors.append(f"активный контракт: удалено сообщение {name}")
            continue
        if new["required"] != old["required"]:
            errors.append(f"активный контракт: {name} изменил обязательные поля")
        if new.get("variants") != old.get("variants"):
            errors.append(f"активный контракт: {name} изменил обязательные поля варианта (oneOf)")
        if new.get("conditions") != old.get("conditions"):
            errors.append(f"активный контракт: {name} изменил условия схемы (if/then, not)")
        for prop, spec in old["properties"].items():
            if prop not in new["properties"]:
                errors.append(f"активный контракт: {name}.{prop} удалено")
            elif new["properties"][prop] != spec:
                errors.append(f"активный контракт: {name}.{prop} изменило тип, перечисление или ограничение значения")
    return errors


def check_money_contract(root: Path) -> list[str]:
    """paymentEpoch обязателен только командам и результатам по платежу; возврат — отдельная команда поддержки."""
    doc = load_asyncapi(root)
    errors = []
    for message in ("ProviderOperationRequested", "ProviderOperationCompleted"):
        variants = [sorted(v.get("required", [])) for part in payload_parts(doc, doc["components"]["messages"][message])
                    for v in part.get("oneOf", [])]
        payment = [v for v in variants if "paymentId" in v]
        payout = [v for v in variants if "payoutId" in v]
        if not payment or "paymentEpoch" not in payment[0]:
            errors.append(f"{message}: ветка paymentId не требует paymentEpoch")
        if not payout or "paymentEpoch" in payout[0]:
            errors.append(f"{message}: ветка payoutId требует paymentEpoch или отсутствует")
        payout_branches = [v for part in payload_parts(doc, doc["components"]["messages"][message])
                           for v in part.get("oneOf", []) if "payoutId" in v.get("required", [])]
        if not any("paymentEpoch" in v.get("not", {}).get("required", []) for v in payout_branches):
            errors.append(f"{message}: ветка payoutId не запрещает paymentEpoch")
        top = {r for part in payload_parts(doc, doc["components"]["messages"][message]) for r in part.get("required", [])}
        if "paymentEpoch" in top:
            errors.append(f"{message}: paymentEpoch обязателен и для выплат")
        if "executeBefore" not in top:
            errors.append(f"{message}: executeBefore не обязателен, а на него опирается проверка попытки в Payments")
    carriers = {ch["address"] for ch in doc["channels"].values()
                if any(m.get("$ref", "").endswith("/RefundRequested") for m in ch.get("messages", {}).values())}
    if carriers != {"payment-refund__v1__command"}:
        errors.append(f"RefundRequested должен идти только в payment-refund__v1__command, а идёт в {sorted(carriers)}")
    writers = channel_acl(doc).get("payment-refund__v1__command", (set(), set()))[0]
    if writers != {"svc-support"}:
        errors.append(f"команду возврата пишет не только Support Service: {sorted(writers)}")
    # Ссылка на карту для оплаты долга идёт только в командный топик Payments, а не всем читателям событий поездки.
    debt_carriers = {ch["address"] for ch in doc["channels"].values()
                     if any(m.get("$ref", "").endswith("/DebtPaymentRequested") for m in ch.get("messages", {}).values())}
    if debt_carriers != {"payment-debt__v1__command"}:
        errors.append(f"DebtPaymentRequested должен идти только в payment-debt__v1__command, а идёт в {sorted(debt_carriers)}")
    debt_acl = channel_acl(doc).get("payment-debt__v1__command", (set(), set()))
    if debt_acl != ({"svc-booking"}, {"svc-payment"}):
        errors.append(f"команду оплаты долга пишет не только Booking или читает не только Payments: {debt_acl}")
    initiator = next(p["properties"]["initiator"] for p in payload_parts(doc, doc["components"]["messages"]["RefundRequested"])
                     if "initiator" in p.get("properties", {}))
    if sorted(initiator.get("enum", [])) != ["refund_rules", "support"]:
        errors.append(f"RefundRequested.initiator допускает {initiator.get('enum')}, а не только support и refund_rules")
    # refundId — последняя часть ключа <paymentId>:refund:<refundId>; номер разбора double_charge становится refundId.
    for name, message in sorted(doc["components"]["messages"].items()):
        for part in payload_parts(doc, message):
            for prop in ("refundId", "caseId"):
                spec = part.get("properties", {}).get(prop)
                if spec is None:
                    continue
                pattern = spec.get("pattern", "")
                if not pattern.startswith("^") or not pattern.endswith("$") or ":" in pattern:
                    errors.append(f"{name}.{prop}: нет pattern без двоеточия, ключ возврата нельзя разобрать однозначно")
    return errors


def _topic_properties(path: Path) -> dict[str, str]:
    values = {}
    for line in path.read_text(encoding="utf-8").splitlines():
        line = line.strip()
        if not line or line.startswith("#") or "=" not in line:
            continue
        key, value = line.split("=", 1)
        values[key.strip()] = value.strip()
    return values


# Сервисный аккаунт Kafka издателя по подписи операции send в AsyncAPI. Аккаунт читателя — префикс группы:
# группа payment__booking__event читает под svc-payment. Декларации описывают ячейку RU.
PUBLISHERS = {
    "Booking": "svc-booking", "Fraud": "svc-fraud", "Driver": "svc-driver", "Pricing": "svc-pricing",
    "Geography": "svc-geography", "Payments": "svc-payment", "Payouts": "svc-payout", "Support Service": "svc-support",
    "Maps Integration": "svc-maps-integration", "Notification": "svc-notification",
    "Notification Integration": "svc-notification-integration", "Tenant Registry": "svc-tenant-registry",
    "Provisioner": "svc-provisioner", "Partner Integration": "svc-partner-integration",
    "задача Flink команды Analytics": "svc-analytics", "MirrorMaker 2 из общего слоя": "svc-mirror",
    "контроль качества на Flink": "svc-data-quality", "шлюз платёжной системы": "svc-yandex-pay-integration",
    "шлюз банка выплат": "svc-payout-bank-integration",
}
TOPIC_ADMIN = "svc-topic-provisioner"
DLQ_REPLAY = "svc-dlq-replay"
# Читатели без DLQ: MirrorMaker 2 копирует записи без разбора, поток партнёра читает сам партнёр.
NO_DLQ_READERS = {"svc-mirror", "partner-{tenantId}"}


def ru_address(address: str) -> str:
    return (address.replace("{system}", "yandex-pay").replace("{bank}", "payout-bank")
            .replace("partner-{tenantId}", "partner-template"))


def channel_acl(doc: dict) -> dict[str, tuple[set[str], set[str]]]:
    """Ожидаемые писатели и читатели каждого топика по операциям AsyncAPI."""
    addresses = {name: ru_address(ch["address"]) for name, ch in doc["channels"].items()}
    acl: dict[str, tuple[set[str], set[str]]] = {}
    for op in doc["operations"].values():
        address = addresses[op["channel"]["$ref"].rsplit("/", 1)[1]]
        writers, readers = acl.setdefault(address, (set(), set()))
        if op["action"] == "send":
            for name in op["summary"].removeprefix("Публикует ").split(", "):
                writers.add(PUBLISHERS.get(name, f"неизвестный издатель «{name}»"))
        else:
            group = op["bindings"]["kafka"]["groupId"]["const"]
            prefix = group.split("__", 1)[0]
            readers.add(prefix if prefix.startswith("partner-{") else "svc-" + ru_address(prefix))
    return acl


def _acl(value: str | None) -> set[str]:
    return {item.strip() for item in (value or "").split(",") if item.strip()}


def check_topics(root: Path) -> list[str]:
    """Every AsyncAPI topic is declared with real service ACLs; topics read by services have a DLQ."""
    acl = {address: rule for address, rule in channel_acl(load_asyncapi(root)).items() if "{topic}" not in address}
    topic_dir = root / "Task2/topics"
    actual = {p.stem for p in topic_dir.glob("*.properties") if not p.name.endswith("__dlq.properties")}
    errors = [f"топики: нет декларации топика {name}" for name in sorted(set(acl) - actual)]
    errors += [f"топики: лишняя декларация топика {name}, отсутствует в AsyncAPI" for name in sorted(actual - set(acl))]
    required = ("partitions", "replication.factor", "min.insync.replicas", "cleanup.policy", "retention.ms",
                "acl.admin", "acl.writers", "acl.readers")
    expected_dlq = set()
    for name, (writers, readers) in sorted(acl.items()):
        source = topic_dir / f"{name}.properties"
        if not source.exists():
            continue
        props = _topic_properties(source)
        errors += [f"топики: {name}: нет {key}" for key in required if not props.get(key)]
        if props.get("acl.admin") != TOPIC_ADMIN:
            errors.append(f"топики: {name}: администратор топика не {TOPIC_ADMIN}")
        needs_dlq = bool(readers - NO_DLQ_READERS)
        expected_writers = writers | ({DLQ_REPLAY} if needs_dlq else set())
        if _acl(props.get("acl.writers")) != expected_writers:
            errors.append(f"топики: {name}: acl.writers {sorted(_acl(props.get('acl.writers')))}, "
                          f"а по AsyncAPI пишут {sorted(expected_writers)}")
        if _acl(props.get("acl.readers")) != readers:
            errors.append(f"топики: {name}: acl.readers {sorted(_acl(props.get('acl.readers')))}, "
                          f"а по AsyncAPI читают {sorted(readers)}")
        if TOPIC_ADMIN in _acl(props.get("acl.writers")) | _acl(props.get("acl.readers")):
            errors.append(f"топики: {name}: администратор топика пишет или читает сообщения")
        dlq = topic_dir / f"{name}__dlq.properties"
        if not needs_dlq:
            if dlq.exists():
                errors.append(f"топики: {dlq.name}: DLQ у топика, который не читают сервисы ячейки")
            continue
        expected_dlq.add(dlq.name)
        if not dlq.exists():
            errors.append(f"топики: {name}: нет DLQ {dlq.name}")
            continue
        dlq_props = _topic_properties(dlq)
        errors += [f"топики: {dlq.name}: нет {key}" for key in required if not dlq_props.get(key)]
        if dlq_props.get("partitions") != "4":
            errors.append(f"топики: {dlq.name}: DLQ должна иметь 4 partitions")
        if dlq_props.get("retention.ms") != "2592000000":
            errors.append(f"топики: {dlq.name}: DLQ должна храниться 30 дней")
        if _acl(dlq_props.get("acl.writers")) != readers - NO_DLQ_READERS:
            errors.append(f"топики: {dlq.name}: в DLQ пишут не читатели топика")
        if _acl(dlq_props.get("acl.readers")) != {DLQ_REPLAY}:
            errors.append(f"топики: {dlq.name}: DLQ читает не только инструмент replay")
    for extra in sorted({p.name for p in topic_dir.glob("*__dlq.properties")} - expected_dlq):
        errors.append(f"топики: лишняя DLQ {extra}")
    return errors


def check_kafka_sizing(root: Path) -> list[str]:
    """Итог таблицы партиций равен сумме строк, DLQ посчитаны по декларациям, реплики — RF=3 на 9 брокеров."""
    text = read(root, "Task2/kafka-topology.md")
    table = text.split("| Группа топиков | Партиций |", 1)[1].split("\n\n", 1)[0]
    rows = re.findall(r"^\| ([^|]+) \| (\d[\d ]*) \|$", table, re.M)
    total = re.search(r"^\| \*\*Итого\*\* \| \*\*(\d[\d ]*)\*\*, с репликами (\d[\d ]*) \|$", table, re.M)
    if not total:
        return ["kafka-topology.md: нет строки итога партиций с числом реплик"]
    number = lambda s: int(s.replace(" ", ""))
    errors = []
    partitions = sum(number(count) for _, count in rows)
    if partitions != number(total.group(1)):
        errors.append(f"kafka-topology.md: сумма строк {partitions}, а итог {total.group(1)}")
    if number(total.group(2)) != 3 * number(total.group(1)):
        errors.append(f"kafka-topology.md: реплик {total.group(2)}, а при RF=3 должно быть {3 * number(total.group(1))}")
    per_broker = re.search(r"(\d[\d ]*) / 9 ≈ (\d+) реплик на брокер", text)
    if not per_broker or round(number(per_broker.group(1)) / 9) != int(per_broker.group(2)) \
            or number(per_broker.group(1)) != number(total.group(2)):
        errors.append("kafka-topology.md: число реплик на брокер не следует из итога")
    dlq_files = [p for p in (root / "Task2/topics").glob("*__dlq.properties")
                 if not p.name.startswith(("yandex-pay__", "payout-bank__"))]
    dlq_row = next((count for label, count in rows if "`__dlq`" in label), None)
    if dlq_row is None or number(dlq_row) != 4 * len(dlq_files):
        errors.append(f"kafka-topology.md: строка DLQ {dlq_row}, а деклараций DLQ вне платёжных наборов {len(dlq_files)} × 4")
    # Строки таблицы сверяются с декларациями топиков: число партиций в файлах, а не в тексте.
    declared = {p.name.removesuffix(".properties"): int(_topic_properties(p).get("partitions", "0"))
                for p in (root / "Task2/topics").glob("*.properties")}
    payment_sets = ("yandex-pay__", "payout-bank__", "partner-template__")
    domain = {name: n for name, n in declared.items() if not name.endswith("__dlq") and not name.startswith(payment_sets)}
    expected = {
        "доменные": sum(domain.values()),
        "платёжные системы": 3 * sum(n for name, n in declared.items() if name.startswith("yandex-pay__")),
        "банк выплат": sum(n for name, n in declared.items() if name.startswith("payout-bank__")),
        "потоки партнёров": 50 * declared.get("partner-template__v1__event", 0),
    }
    for keyword, value in expected.items():
        row = next(((label, count) for label, count in rows if keyword in label), None)
        if row is None:
            errors.append(f"kafka-topology.md: нет строки «{keyword}» в таблице партиций")
        elif number(row[1]) != value:
            errors.append(f"kafka-topology.md: строка «{keyword}» — {row[1]}, а по декларациям топиков {value}")
    topics_label = next((label for label, _ in rows if "доменные" in label), "")
    count = re.search(r"(\d+) топик", topics_label)
    if not count or int(count.group(1)) != len(domain):
        errors.append(f"kafka-topology.md: в строке доменных топиков не {len(domain)} топиков по декларациям")
    return errors


def check_case_trace(root: Path) -> list[str]:
    """Текст кейса в пакет не входит: README кейса хранит SHA-256, каждая строка матрицы ссылается на пункт кейса."""
    errors = []
    if any((root / "case").glob("*.txt")):
        errors.append("case: в пакете лежит текст кейса")
    readme = read(root, "case/README.md")
    digest = re.search(r"SHA-256[^`]*`([0-9a-f]{64})`", readme, re.I)
    if not digest:
        errors.append("case/README.md: нет SHA-256 исходного текста")
    source = os.environ.get("GOFUTURE_CASE_SOURCE")
    case_lines: list[str] | None = None
    if digest and source:
        raw = Path(source).read_bytes()
        if hashlib.sha256(raw).hexdigest() != digest.group(1).lower():
            errors.append("case/README.md: SHA-256 не совпадает с исходным текстом кейса")
        else:
            case_lines = raw.decode("utf-8-sig").splitlines()
    columns: list[str] = []
    rows = 0
    for line in read(root, "requirements-matrix.md").splitlines():
        if line.startswith("| ID |"):
            columns = [c.strip() for c in line.strip("|").split("|")]
        elif re.match(r"^\| R-\d+", line):
            rows += 1
            cells = [c.strip() for c in line.strip("|").split("|")]
            if "Пункт кейса" not in columns:
                errors.append(f"requirements-matrix.md: у таблицы со строкой {cells[0]} нет колонки «Пункт кейса»")
            elif not cells[columns.index("Пункт кейса")].strip("— "):
                errors.append(f"requirements-matrix.md: {cells[0]} без пункта кейса")
            elif case_lines is not None:
                errors += _trace_against_source(cells, columns, case_lines)
    if not rows:
        errors.append("requirements-matrix.md: нет строк требований")
    return errors


def _trace_against_source(cells: list[str], columns: list[str], case_lines: list[str]) -> list[str]:
    """Строки «стр. N» есть в тексте кейса и не пусты; «задание N» начинает задание N; числа пересказа
    и цели от двух цифр стоят в указанных строках. Пересказ не цитата, поэтому слова не сверяются."""
    rid, cell = cells[0], cells[columns.index("Пункт кейса")]
    where, _, retold = cell.partition(":")
    spans = [(int(a), int(b or a)) for a, b in re.findall(r"(\d+)(?:\s*[–-]\s*(\d+))?", where)]
    if not spans:
        return [f"requirements-matrix.md: {rid}: в пункте кейса нет номера строки"]
    errors = []
    text = []
    for first, last in spans:
        if not 1 <= first <= last <= len(case_lines):
            errors.append(f"requirements-matrix.md: {rid}: строки {first}–{last} вне текста кейса ({len(case_lines)} строк)")
            continue
        if not case_lines[first - 1].strip():
            errors.append(f"requirements-matrix.md: {rid}: строка {first} текста кейса пуста")
        text.append(" ".join(case_lines[first - 1:last]))
    joined = " ".join(text)
    task = re.match(r"\s*задание (\d)", retold)
    if task and spans and not case_lines[spans[0][0] - 1].lstrip("#* ").startswith(f"Задание {task.group(1)}"):
        errors.append(f"requirements-matrix.md: {rid}: строка {spans[0][0]} не начинает задание {task.group(1)}")
    claims = retold + " " + (cells[columns.index("Цель")] if "Цель" in columns else "")
    for value in re.findall(r"\d+(?:,\d+)?", claims):
        if len(value.replace(",", "")) >= 2 and value not in joined:
            errors.append(f"requirements-matrix.md: {rid}: числа {value} нет в строках {where.strip()} текста кейса")
    return errors


CHECKS = {
    "required": check_required,
    "renders": check_renders,
    "links": check_links,
    "contract": check_contract,
    "adrs": check_adrs,
    "flink": check_flink,
    "backups": check_backups,
    "security_c2": check_security_c2,
    "business_metrics": check_business_metrics,
    "key_rules": check_key_rules,
    "schema_compat": check_schema_compat,
    "money_contract": check_money_contract,
    "topics": check_topics,
    "kafka_sizing": check_kafka_sizing,
    "case_trace": check_case_trace,
}


def run(root: Path) -> dict[str, list[str]]:
    return {name: check(root) for name, check in CHECKS.items()}


def mutate(root: Path, relative: str, old: str, new: str) -> None:
    path = root / relative
    text = path.read_text(encoding="utf-8")
    if old not in text:
        raise SystemExit(f"самопроверка: в {relative} нет фрагмента для мутации")
    path.write_text(text.replace(old, new, 1), encoding="utf-8")


# Каждая мутация нарушает ровно одну проверку; самопроверка ждёт, что эта проверка покраснеет.
MUTATIONS = [
    ("required", lambda r: (r / "Task5/isolation.md").unlink()),
    ("renders", lambda r: mutate(r, "Task3/replication.puml", "@enduml", "' правка без перерисовки\n@enduml")),
    ("links", lambda r: mutate(r, "README.md", "(AI-LOG.md)", "(AI-LOG-missing.md)")),
    ("contract", lambda r: mutate(r, "Task2/asyncapi.yaml", "name: PaymentReviewResolved", "name: PaymentReviewClosed")),
    ("adrs", lambda r: mutate(r, "Task4/ADR-004-data-platform.md", "## Недостатки, ограничения, риски", "## Компромиссы")),
    ("flink", lambda r: mutate(r, "Task4/data-pipeline-c4.puml", "Rel(flink, clickhouse", "Rel(flink, pricing, \"прямой вызов\")\nRel(flink, clickhouse")),
    ("backups", lambda r: mutate(r, "Task3/replication.puml", "Rel(idDb, idDrDb", "Rel(idDb, sgDrDb")),
    ("security_c2", lambda r: mutate(r, "Task3/c2-security.puml",
                                      "Container(analytics, \"Data Platform (Analytics)\", \"Flink, Spark, ClickHouse, DataLens\")\n", "")),
    ("security_c2", lambda r: mutate(r, "Task3/c2-security.puml", "Rel(waf, ingressFw, \"Проверенный трафик\", \"HTTPS\", $tags=\"added\")",
                                      "Rel(waf, ingressFw, \"Проверенный трафик\", \"HTTPS\")\nRel(booking, kafka, \"события\")")),
    ("business_metrics", lambda r: mutate(r, "Task1/nfr.md", "| BM-07 |", "| BM-7 |")),
    ("key_rules", lambda r: mutate(r, "Task5/README.md", "договором и расчётами", "договором")),
    ("schema_compat", lambda r: mutate(r, "Task2/asyncapi.yaml",
                                       "          amountMinor:\n            type: integer",
                                       "          amountMinor:\n            type: string")),
    ("money_contract", lambda r: mutate(r, "Task2/asyncapi.yaml",
                                         "        - required:\n          - paymentId\n          - paymentEpoch\n",
                                         "        - required:\n          - paymentId\n")),
    ("topics", lambda r: mutate(r, "Task2/topics/booking__v1__event.properties",
                                 "acl.writers=svc-booking", "acl.writers=svc-topic-provisioner")),
    ("kafka_sizing", lambda r: (r / "Task2/topics/booking__v1__event__dlq.properties").unlink()),
    ("kafka_sizing", lambda r: mutate(r, "Task2/topics/driver__v1__event.properties", "partitions=16", "partitions=32")),
    ("money_contract", lambda r: mutate(r, "Task2/asyncapi.yaml",
                                         "        - operation\n        - idempotencyKey\n        - executeBefore\n        - result\n",
                                         "        - operation\n        - idempotencyKey\n        - result\n")),
    ("money_contract", lambda r: mutate(r, "Task2/asyncapi.yaml",
                                         "      tripCompleted:\n        $ref: '#/components/messages/TripCompleted'\n    bindings:",
                                         "      tripCompleted:\n        $ref: '#/components/messages/TripCompleted'\n"
                                         "      debtPaymentRequested:\n        $ref: '#/components/messages/DebtPaymentRequested'\n    bindings:")),
    ("case_trace", lambda r: mutate(r, "requirements-matrix.md", "| R-07 | стр. 25: «умное» перераспределение водителей |",
                                     "| R-07 | |")),
    ("money_contract", lambda r: mutate(r, "Task2/asyncapi.yaml",
                                         "          refundId:\n            type: string\n            pattern: '^[A-Za-z0-9._-]{1,64}$'\n",
                                         "          refundId:\n            type: string\n")),
    ("schema_compat", lambda r: mutate(r, "Task2/asyncapi.yaml",
                                        "          refundId:\n            type: string\n            pattern: '^[A-Za-z0-9._-]{1,64}$'\n",
                                        "          refundId:\n            type: string\n            pattern: '^[A-Za-z0-9.:_-]{1,64}$'\n")),
    ("schema_compat", lambda r: mutate(r, "Task2/asyncapi.yaml",
                                        "            resolvedBy:\n              enum:\n              - status\n              - operator\n",
                                        "            resolvedBy:\n              enum:\n              - status\n              - operator\n"
                                        "              - call\n")),
    ("contract", lambda r: mutate(r, "Task2/asyncapi.yaml", "      not:\n        required:\n        - tenantId\n", "")),
]

# С текстом кейса (GOFUTURE_CASE_SOURCE) трасса сверяется построчно: сдвиг номера строки краснеет.
SOURCE_MUTATIONS = [
    ("case_trace", lambda r: mutate(r, "requirements-matrix.md", "| R-01 | стр. 19: 500 тыс.", "| R-01 | стр. 18: 500 тыс.")),
]

# Совместимое изменение обязано оставаться зелёным: новое необязательное поле в v1.
COMPATIBLE = ("schema_compat", lambda r: mutate(r, "Task2/asyncapi.yaml",
                                                "          startedAt:\n            type: string\n            format: date-time\n",
                                                "          startedAt:\n            type: string\n            format: date-time\n"
                                                "          pickupEtaSeconds:\n            type: integer\n"))


def self_test(root: Path) -> int:
    failures = 0
    mutations = MUTATIONS + (SOURCE_MUTATIONS if os.environ.get("GOFUTURE_CASE_SOURCE") else [])
    for name, apply in mutations:
        with tempfile.TemporaryDirectory() as tmp:
            copy = Path(tmp) / "pkg"
            shutil.copytree(root, copy, ignore=shutil.ignore_patterns(".git", "bin", "obj"), copy_function=shutil.copy2)
            apply(copy)
            errors = CHECKS[name](copy)
            status = "красная, как ожидалось" if errors else "НЕ ПОКРАСНЕЛА"
            print(f"{name}: {status}" + (f" — {errors[0]}" if errors else ""))
            failures += 0 if errors else 1
    name, apply = COMPATIBLE
    with tempfile.TemporaryDirectory() as tmp:
        copy = Path(tmp) / "pkg"
        shutil.copytree(root, copy, ignore=shutil.ignore_patterns(".git", "bin", "obj"), copy_function=shutil.copy2)
        apply(copy)
        errors = CHECKS[name](copy)
        print(f"{name} на совместимом изменении: " + ("зелёная, как ожидалось" if not errors else f"ЛОЖНАЯ ТРЕВОГА — {errors[0]}"))
        failures += 1 if errors else 0
    if failures:
        print(f"ERROR: {failures} проверок не различают исходы")
        return 1
    print(f"OK: все {len(CHECKS)} проверок краснеют на внесённых нарушениях ({len(mutations)} мутаций), "
          "совместимое изменение схемы проходит")
    return 0


def main() -> int:
    root = Path(__file__).resolve().parents[1]
    if sys.argv[1:] == ["--self-test"]:
        return self_test(root)
    if sys.argv[1:] == ["--release-contract"]:
        # Выполняется при выпуске активной версии контракта после согласованной миграции.
        target = root / CONTRACT_FINGERPRINT
        target.parent.mkdir(exist_ok=True)
        fingerprint = schema_fingerprint(root)
        lines = [f"  {json.dumps(name)}: {json.dumps(spec, ensure_ascii=False, sort_keys=True)}" for name, spec in fingerprint.items()]
        target.write_text("{\n" + ",\n".join(lines) + "\n}\n", encoding="utf-8", newline="\n")
        print(f"записан {target.relative_to(root)}")
        return 0
    results = run(root)
    errors = [error for found in results.values() for error in found]
    for error in errors:
        print(f"ERROR: {error}")
    if errors:
        return 1
    pumls = len(list(root.rglob("*.puml")))
    print(f"OK: {pumls} PlantUML-исходников; проверки {', '.join(results)} пройдены")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
