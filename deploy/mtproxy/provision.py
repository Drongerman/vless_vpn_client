"""Install isolated mtg FakeTLS proxies on the existing VPN nodes.

No changes to Xray, Squid, Caddy or the workstation proxy. Repeated runs reuse
each server's secret. Access links are written only to ignored local out/.
"""
import concurrent.futures
import json
from pathlib import Path
import sys

sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'remnawave'))
from ipv4_trial import remote

INSTALL = r'''
import os,json,secrets,subprocess,socket,time
from pathlib import Path
os.umask(0o077)
IMAGE='nineseconds/mtg@sha256:9553495b5216cbe6b238e88ce8a3d43ef582e4dc45fcdd7a14d54497500f5d4f'
PORT=2443
payload=json.load(__import__('sys').stdin)
ip=payload['ip']
def command(args,timeout=30):
 p=subprocess.run(args,capture_output=True,text=True,timeout=timeout)
 if p.returncode:raise RuntimeError('Command failed: '+args[0]+': '+p.stderr[-250:])
 return p.stdout
def baseline():
 result={}
 for name in ['remnanode','remnanode-ipv4']:
  if subprocess.run(['docker','inspect',name],capture_output=True).returncode!=0:continue
  c=json.loads(command(['docker','inspect',name]))[0]
  result[name]={'id':c['Id'],'pid':c['State']['Pid'],'started':c['State']['StartedAt'],'processes':command(['docker','top',name,'-eo','pid,comm'])}
 return result
before=baseline()
work=Path('/opt/mtproxy')
if work.exists() and not (work/'managed-by-vlessvpn').exists():
 raise RuntimeError('Existing unmanaged /opt/mtproxy; refusing to overwrite')
exists=subprocess.run(['docker','inspect','telegram-mtproxy'],capture_output=True).returncode==0
if not exists:
 with socket.socket() as sock:sock.bind(('0.0.0.0',PORT))
work.mkdir(exist_ok=True,mode=0o700)
(work/'managed-by-vlessvpn').touch(mode=0o600)
if not (work/'baseline.json').exists():
 (work/'baseline.json').write_text(json.dumps(before));(work/'baseline.json').chmod(0o600)
config=work/'config.toml'
if config.exists():
 secret=next(line.split('=',1)[1].strip().strip('"') for line in config.read_text().splitlines() if line.startswith('secret ='))
else:
 secret='ee'+secrets.token_hex(16)+'www.microsoft.com'.encode().hex()
 config.write_text('secret = "'+secret+'"\nbind-to = "0.0.0.0:2443"\nprefer-ip = "only-ipv4"\nconcurrency = 1024\n')
 config.chmod(0o600);os.chown(config,10001,10001)
compose={'services':{'mtproxy':{'image':IMAGE,'container_name':'telegram-mtproxy','restart':'unless-stopped','network_mode':'host','user':'10001:10001','command':['run','/config.toml'],'volumes':[str(config)+':/config.toml:ro'],'read_only':True,'tmpfs':['/tmp:size=16m,mode=1777'],'cap_drop':['ALL'],'security_opt':['no-new-privileges:true'],'mem_limit':'128m','cpus':0.5,'pids_limit':128,'ulimits':{'nofile':{'soft':8192,'hard':8192}},'logging':{'driver':'json-file','options':{'max-size':'5m','max-file':'2'}}}}}
path=work/'compose.json';path.write_text(json.dumps(compose,indent=2));path.chmod(0o600)
command(['docker','compose','-p','telegram-mtproxy','-f',str(path),'config','--quiet'])
command(['docker','compose','-p','telegram-mtproxy','-f',str(path),'up','-d'])
for attempt in range(20):
 c=json.loads(command(['docker','inspect','telegram-mtproxy']))[0]
 try:
  with socket.create_connection(('127.0.0.1',PORT),timeout=1):pass
  if c['State']['Running']:break
 except OSError:pass
 time.sleep(.5)
else:raise RuntimeError('mtg did not start listening')
ufw=command(['ufw','status'])
if 'Status: active' in ufw:command(['ufw','allow',str(PORT)+'/tcp','comment','Telegram MTProxy'])
after=baseline()
assert before==after,'Existing VPN process changed during deployment'
links={'ip':ip,'port':PORT,'tg':'tg://proxy?server='+ip+'&port='+str(PORT)+'&secret='+secret,'https':'https://t.me/proxy?server='+ip+'&port='+str(PORT)+'&secret='+secret}
(work/'access.json').write_text(json.dumps(links,indent=2));(work/'access.json').chmod(0o600)
print(json.dumps({'ip':ip,'running':True,'existing_vpn_unchanged':True,'links':links,'image':IMAGE}))
'''


def install(ip):
    return remote(ip, INSTALL, {'ip': ip})


if __name__ == '__main__':
    targets = sys.argv[1:] or ['45.144.48.43', '45.144.48.87', '38.244.179.141']
    if not set(targets) <= {'45.144.48.43', '45.144.48.87', '38.244.179.141'}:
        raise SystemExit('Only existing authorized VPN nodes are supported.')
    with concurrent.futures.ThreadPoolExecutor(max_workers=2) as pool:
        results = list(pool.map(install, targets))
    destination = Path(__file__).resolve().parents[2] / 'out' / 'mtproxy-links.txt'
    destination.parent.mkdir(exist_ok=True)
    links = destination.read_text(encoding='utf-8').split() if destination.exists() else []
    for r in results:
        prefix = 'https://t.me/proxy?server=' + r['ip'] + '&'
        links = [link for link in links if not link.startswith(prefix)]
        links.append(r['links']['https'])
    destination.write_text('\n\n'.join(links) + '\n', encoding='utf-8')
    for r in results:
        print(json.dumps({k: v for k, v in r.items() if k != 'links'}))
    print('Access links saved to ' + str(destination))
