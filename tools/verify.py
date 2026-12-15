#!/usr/bin/env python3
from pathlib import Path
import re, subprocess, sys
root=Path(sys.argv[1] if len(sys.argv)>1 else '.')
required={
 'README.md','AI-LOG.md',
 'Task1/README.md','Task1/nfr.md','Task1/service-map.md','Task1/extraction-order.md','Task1/migration-plan.md','Task1/roadmap.md','Task1/c2-to-be.puml',
 'Task2/README.md','Task2/event-catalog.md','Task2/kafka-topology.md','Task2/saga.md','Task2/delivery-and-failure-modes.md','Task2/monitoring.md','Task2/c2-events.puml',
 'Task3/README.md','Task3/regions.md','Task3/replication.puml','Task3/geo-routing.puml','Task3/failover-c4.puml','Task3/c2-security.puml','Task3/failover-scenarios.md','Task3/compliance.md',
 'Task4/README.md','Task4/ADR-004-data-platform.md','Task4/data-pipeline-c4.puml','Task4/data-quality.md',
 'Task5/README.md','Task5/ADR-005-tenant-isolation.md','Task5/tenant-platform-c2.puml','Task5/access-matrix.md','Task5/onboarding.md','Task5/tenant-monitoring.md'
}
errors=[]
missing=sorted(x for x in required if not (root/x).is_file())
if missing: errors += ['missing '+x for x in missing]
for md in root.rglob('*.md'):
 text=md.read_text(encoding='utf-8')
 for target in re.findall(r'\]\(([^)#]+)(?:#[^)]+)?\)',text):
  if target.startswith(('http://','https://','mailto:','#')): continue
  target=target.strip('<>')
  if target and not (md.parent/target).exists(): errors.append(f'broken link {md.relative_to(root)} -> {target}')
for p in root.glob('Task*/*.puml'):
 text=p.read_text(encoding='utf-8')
 if '@startuml' not in text or '@enduml' not in text: errors.append(f'bad PlantUML wrapper {p}')
 for ext in ('.png','.svg'):
  if not p.with_suffix(ext).is_file(): errors.append(f'missing rendered {p.with_suffix(ext)}')
for rel in ['Task1/ADR-001-domains.md','Task2/ADR-002-events.md','Task3/ADR-003-regions.md','Task4/ADR-004-data-platform.md','Task5/ADR-005-tenant-isolation.md']:
 text=(root/rel).read_text(encoding='utf-8').lower()
 for section in ['контекст','требован','решение','альтернатив','компромисс']:
  if section not in text: errors.append(f'{rel}: missing ADR section {section}')
checks={
 'bank-gateway': ('Bank Integration Service' in (root/'Task1/c2-to-be.puml').read_text(encoding='utf-8') and 'bankint --> bank' in (root/'Task1/c2-to-be.puml').read_text(encoding='utf-8') and 'payments --> bank' not in (root/'Task1/c2-to-be.puml').read_text(encoding='utf-8')),
 'kafka-choreography': all(x in (root/'Task2/ADR-002-events.md').read_text(encoding='utf-8').lower() for x in ['хореограф','state machine','bank integration service']),
 'regional-partitioning': all(x in (root/'Task2/kafka-topology.md').read_text(encoding='utf-8').lower() for x in ['партиции','region:tripid','rf=3']),
 'failover': all((root/x).is_file() for x in ['Task3/failover-c4.puml','Task3/failover-scenarios.md','Task3/geo-routing.puml']),
 'red-changes': 'D93025' in (root/'Task3/c2-security.puml').read_text(encoding='utf-8'),
 'data-quality': all(x in (root/'Task4/data-quality.md').read_text(encoding='utf-8').lower() for x in ['schema','quarantine','freshness']),
 'tenant-rls': 'RLS' in (root/'Task5/ADR-005-tenant-isolation.md').read_text(encoding='utf-8') and 'SSO' in (root/'Task5/access-matrix.md').read_text(encoding='utf-8'),
}
for name,ok in checks.items():
 if not ok: errors.append('invariant failed '+name)
if errors:
 print('\n'.join(errors)); sys.exit(1)
print(f'OK: {len(required)} required artifacts, {len(list(root.glob("Task*/*.puml")))} diagrams with PNG/SVG, local links, ADR sections and {len(checks)} invariants')
