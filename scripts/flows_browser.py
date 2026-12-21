#!/usr/bin/env python3
"""Start a disposable dashboard node and build a flow with every durable and control-flow card, register it, and approve a waiting run; writes docs/images/flow-designer-steps.png."""
import os,pathlib,subprocess
from host_fixture import Hosts,ROOT
with Hosts() as hosts:
    base=hosts.start('designer')
    key=pathlib.Path(hosts.tmp.name)/'browser.key';key.write_text(hosts.keys['Admin']);key.chmod(0o600)
    env=dict(os.environ,RUNNER_SCREENSHOT_URL=base,RUNNER_KEY_FILE=str(key))
    subprocess.run(['node',str(ROOT/'scripts/flows_browser.cjs')],env=env,cwd=ROOT,check=True)
