#!/usr/bin/env python3
from pathlib import Path
import os, subprocess, sys
root=Path(sys.argv[1] if len(sys.argv)>1 else '.')
jar=os.environ.get('PLANTUML_JAR')
if not jar:
 print('PLANTUML_JAR is required'); sys.exit(2)
puml=list(root.glob('Task*/*.puml'))
if not puml:
 print('no diagrams'); sys.exit(1)
for p in puml:
 subprocess.run(['java','-jar',jar,'-tpng',str(p)],cwd=root,check=True)
 subprocess.run(['java','-jar',jar,'-tsvg',str(p)],cwd=root,check=True)
 print('rendered',p.relative_to(root))
