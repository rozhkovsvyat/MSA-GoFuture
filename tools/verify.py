#!/usr/bin/env python3
from pathlib import Path
import re, sys
root=Path(sys.argv[1] if len(sys.argv)>1 else '.')
required={
 'README.md','AI-LOG.md',
 'Task1/README.md','Task1/nfr.md','Task1/service-map.md','Task1/extraction-order.md','Task1/migration-plan.md','Task1/c2-to-be.puml',
 'Task2/README.md','Task2/event-catalog.md','Task2/kafka-topology.md','Task2/saga.md','Task2/delivery-and-failure-modes.md','Task2/monitoring.md','Task2/c2-events.puml',
 'Task3/README.md','Task3/regions.md','Task3/replication.puml','Task3/geo-routing.puml','Task3/failover-c4.puml','Task3/c2-security.puml','Task3/failover-scenarios.md','Task3/compliance.md',
 'Task4/README.md','Task4/data-pipeline-c4.puml','Task4/data-quality.md',
 'Task5/README.md','Task5/tenant-platform-c2.puml','Task5/access-matrix.md','Task5/onboarding.md','Task5/tenant-monitoring.md'
}
missing=sorted(x for x in required if not (root/x).is_file())
if missing:
 print('missing:'); print('\n'.join(missing)); sys.exit(1)
errors=[]
for md in root.rglob('*.md'):
 text=md.read_text(encoding='utf-8')
 for target in re.findall(r'\]\(([^)#]+)(?:#[^)]+)?\)',text):
  if target.startswith(('http://','https://','mailto:','#')): continue
  target=target.strip('<>')
  if target and not (md.parent/target).exists(): errors.append(f'{md.relative_to(root)} -> {target}')
if errors:
 print('broken local links:'); print('\n'.join(errors)); sys.exit(1)
all_text='\n'.join(p.read_text(encoding='utf-8') for p in root.glob('Task*/**/*.md'))
if 'Bank Integration Service' not in all_text:
 errors.append('Bank Integration Service is missing')
if re.search(r'Payments[^\n]{0,80}(?:direct|прям)[^\n]{0,80}(?:REST|HTTP|банк)',all_text,re.I):
 print('review: possible direct bank call wording, inspect manually')
for p in root.glob('Task*/*.puml'):
 if '@startuml' not in p.read_text(encoding='utf-8') or '@enduml' not in p.read_text(encoding='utf-8'):
  errors.append(f'bad PlantUML wrapper: {p.relative_to(root)}')
if errors:
 print('\n'.join(errors)); sys.exit(1)
print(f'OK: {len(required)} required artifacts, links, PlantUML wrappers')
