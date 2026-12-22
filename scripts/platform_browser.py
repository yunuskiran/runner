#!/usr/bin/env python3
"""Start disposable dashboard nodes and exercise the real UI; writes documentation screenshots."""
import os,pathlib,shutil,subprocess
from host_fixture import Hosts,ROOT
runtime=str(pathlib.Path(shutil.which('dotnet')).resolve().parent)
application={'Operations__Applications__report__'+k:v for k,v in dict(FileName=str(ROOT/'tests/Runner.TestApp/bin/Release/net11.0/Runner.TestApp'),
    Arguments__0='slow-host',Attach='true',AllowedSettings__0='Report:Day',AllowedSettings__1='Mail:*',Environment__DOTNET_ROOT=runtime).items()}
with Hosts() as hosts:
    base=hosts.start('dashboard-worker-a',**application);hosts.start('dashboard-worker-b',**application)
    key=pathlib.Path(hosts.tmp.name)/'browser.key';key.write_text(hosts.keys['Admin']);key.chmod(0o600)
    env=dict(os.environ,RUNNER_SCREENSHOT_URL=base,RUNNER_KEY_FILE=str(key))
    subprocess.run(['node',str(ROOT/'scripts/platform_browser.cjs')],env=env,cwd=ROOT,check=True)
