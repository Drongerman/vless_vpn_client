#!/usr/bin/env python3
"""Add an isolated, managed IPv4-only Poland node without restarting existing nodes.

Run from the authorized Windows workstation. Secrets stay in SSH streams and
root-only files on servers. No client proxy settings are changed.
"""
import base64
import json
import os
from pathlib import Path
import subprocess
import sys

PANEL = '91.232.103.73'
NODE = '45.144.48.43'


def remote(ip, source, data=None):
    encoded = base64.b64encode(source.encode()).decode()
    args = ['ssh', '-o', 'BatchMode=yes', '-o', 'ConnectTimeout=12',
            '-o', 'StrictHostKeyChecking=yes', '-o', 'KexAlgorithms=curve25519-sha256',
            '-o', 'UserKnownHostsFile=' + str(Path(os.environ['TEMP']) / 'codex-remna-known-hosts'),
            '-i', str(Path(os.environ['TEMP']) / 'codex-remnawave-ssh-access'),
            'root@' + ip, "python3 -c \"import base64;exec(base64.b64decode('" + encoded + "'))\""]
    p = subprocess.run(args, input=json.dumps(data), text=True, capture_output=True, timeout=240)
    if p.returncode:
        # Remote errors must not expose payloads, keys or container environments.
        raise RuntimeError('Remote step failed on ' + ip + ': ' + p.stderr[-1500:])
    return json.loads(p.stdout)


PANEL_COMMON = '''
import os,sys,json,copy,subprocess,socket,time,ipaddress
from pathlib import Path
sys.path.insert(0,'/opt/remna-provision')
from provision import Panel,save,command,validate_config
os.umask(0o077)
settings=json.loads(Path('/etc/remna-provision/settings.json').read_text())
p=Panel(settings)
work=Path('/var/lib/remna-provision/ipv4-trial-wawka')
work.mkdir(parents=True,exist_ok=True,mode=0o700)
state_path=work/'state.json'
state=json.loads(state_path.read_text()) if state_path.exists() else {}
'''

PREPARE = PANEL_COMMON + '''
if not state:
    source=p.api('config-profiles/8a73cbda-a258-4291-9ea7-96f91ede2f87')
    save(work/'before.json',{'profile':source,'nodes':p.api('nodes'),'hosts':p.api('hosts'),'squads':p.api('internal-squads')})
    cfg=copy.deepcopy(source['config'])
    inbound=next(i for i in cfg['inbounds'] if i['streamSettings']['network']=='xhttp')
    inbound['tag']='POLAND-IPV4-XHTTP'
    inbound['port']=10443
    inbound['listen']='0.0.0.0'
    inbound['settings']['clients']=[]
    keys=dict(line.split(':',1) for line in command(['docker','run','--rm','--network','none','--entrypoint','/usr/local/bin/rw-core',settings['image'],'x25519']).splitlines() if ':' in line)
    reality=inbound['streamSettings']['realitySettings']
    reality['privateKey']=keys['PrivateKey'].strip()
    reality['shortIds']=[os.urandom(8).hex()]
    inbound['streamSettings']['xhttpSettings']={'mode':'auto','path':'/ipv4-'+os.urandom(12).hex()}
    cfg['inbounds']=[inbound]
    cfg['dns']={'servers':['1.1.1.1','8.8.8.8'],'queryStrategy':'UseIPv4'}
    cfg['outbounds']=[{'tag':'DIRECT','protocol':'freedom','settings':{'domainStrategy':'ForceIPv4'}},{'tag':'BLOCK','protocol':'blackhole'}]
    cfg['routing']={'domainStrategy':'AsIs','rules':[{'type':'field','ip':['::/0'],'outboundTag':'BLOCK'}]}
    validate_config(cfg,settings['image'],work)
    state={'config':cfg,'public_key':keys['Password (PublicKey)'].strip()}
    save(state_path,state)
if 'profile_uuid' not in state:
    state['config']['inbounds'][0]['tag']='POLAND-IPV4-XHTTP'
    save(state_path,state)
    existing=next((x for x in p.api('config-profiles')['configProfiles'] if x['name']=='Poland-IPv4-Isolated'),None)
    profile=existing or p.api('config-profiles','POST',{'name':'Poland-IPv4-Isolated','config':state['config']})
    state['profile_uuid']=profile['uuid']
    save(state_path,state)
print(json.dumps({'profile_uuid':state['profile_uuid'],'prepared':True}))
'''

INSTALL = r'''
import os,json,subprocess,socket
from pathlib import Path
os.umask(0o077)
def cmd(args):
 p=subprocess.run(args,text=True,capture_output=True)
 if p.returncode: raise RuntimeError('Command failed: '+args[0])
 return p.stdout
old=json.loads(cmd(['docker','inspect','remnanode']))[0]
work=Path('/opt/remnanode-ipv4')
work.mkdir(mode=0o700,exist_ok=True)
baseline=work/'baseline.json'
if not baseline.exists():
 baseline.write_text(json.dumps({'id':old['Id'],'pid':old['State']['Pid'],'started':old['State']['StartedAt'],'core':cmd(['docker','top','remnanode','-eo','pid,comm'])}))
 baseline.chmod(0o600)
exists=subprocess.run(['docker','inspect','remnanode-ipv4'],capture_output=True).returncode==0
if not exists:
 for port in (3222,10443):
  with socket.socket() as s: s.bind(('45.144.48.43',port))
env=dict(x.split('=',1) for x in old['Config']['Env'] if '=' in x)
image=json.loads(cmd(['docker','image','inspect',old['Image']]))[0]
digest=next(x for x in image['RepoDigests'] if x.startswith('remnawave/node@'))
compose={'services':{'node':{'image':digest,'container_name':'remnanode-ipv4','hostname':'remnanode-ipv4','restart':'always','environment':{'NODE_PORT':'2222','SECRET_KEY':env['SECRET_KEY']},'ports':['45.144.48.43:3222:2222/tcp','45.144.48.43:10443:10443/tcp'],'sysctls':{'net.ipv6.conf.all.disable_ipv6':'1','net.ipv6.conf.default.disable_ipv6':'1'},'logging':{'driver':'json-file','options':{'max-size':'10m','max-file':'3'}}}},'networks':{'default':{'enable_ipv6':False}}}
path=work/'compose.json'
path.write_text(json.dumps(compose,indent=2));path.chmod(0o600)
# Published Docker ports bypass INPUT. Restrict only this new API mapping.
rule=['-p','tcp','!','-s','91.232.103.73/32','-m','conntrack','--ctdir','ORIGINAL','--ctorigdst','45.144.48.43','--ctorigdstport','3222','-j','DROP']
guard=work/'management-firewall.sh'
guard.write_text('#!/bin/sh\nset -eu\niptables -C DOCKER-USER '+' '.join(rule)+' 2>/dev/null || iptables -I DOCKER-USER 1 '+' '.join(rule)+'\n')
guard.chmod(0o700)
cmd([str(guard)])
unit=Path('/etc/systemd/system/remnanode-ipv4-firewall.service')
unit.write_text('[Unit]\nDescription=Restrict isolated Remnawave IPv4 API to panel\nAfter=docker.service\nRequires=docker.service\nPartOf=docker.service\n[Service]\nType=oneshot\nExecStart=/opt/remnanode-ipv4/management-firewall.sh\nRemainAfterExit=yes\n[Install]\nWantedBy=docker.service\n')
cmd(['systemctl','daemon-reload']);cmd(['systemctl','enable','--now','remnanode-ipv4-firewall.service'])
cmd(['docker','compose','-p','remnanode-ipv4','-f',str(path),'up','-d'])
new=json.loads(cmd(['docker','inspect','remnanode']))[0]
assert new['State']['Pid']==old['State']['Pid'] and new['State']['StartedAt']==old['State']['StartedAt']
print(json.dumps({'installed':True,'existing_container_unchanged':True,'image':digest}))
'''

REGISTER = PANEL_COMMON + '''
import yaml,re
# API requires unique addresses. Keep management aliases local to the panel.
alias='wawka-ipv4.internal'
compose_path=Path('/opt/remnawave/docker-compose.yml')
raw=compose_path.read_text()
compose=yaml.safe_load(raw)
extra=compose['services']['remnawave'].get('extra_hosts',[])
entry=alias+':45.144.48.43'
if entry not in extra:
    assert isinstance(extra,list)
    backup=work/'panel-compose.before.yml'
    if not backup.exists(): backup.write_text(raw);backup.chmod(0o600)
    updated=copy.deepcopy(compose)
    updated['services']['remnawave']['extra_hosts']=[entry]+extra
    # Preserve compose formatting and unrelated secrets/settings.
    if not extra:
        new,count=re.subn(r'(?m)^(  remnawave:)\\s*$',r'\\1\\n    extra_hosts:\\n      - '+entry,raw,count=1)
    else:
        new,count=re.subn(r'(?m)^(    extra_hosts:)\\s*$',r'\\1\\n      - '+entry,raw,count=1)
    assert count==1 and yaml.safe_load(new)==updated
    compose_path.write_text(new)
    try: command(['docker','compose','-f',str(compose_path),'config','--quiet'])
    except Exception:
        compose_path.write_text(raw);raise
hosts=command(['docker','exec','remnawave','cat','/etc/hosts'])
if alias not in hosts:
    subprocess.run(['docker','exec','-i','remnawave','sh','-c','cat >> /etc/hosts'],input='\\n45.144.48.43 '+alias+'\\n',text=True,check=True)
profile=p.api('config-profiles/'+state['profile_uuid'])
ids=[i['uuid'] for i in profile['inbounds']]
node=next((n for n in p.api('nodes') if n['name']=='wawka-ipv4'),None)
if node:
    assert node['address']==alias and node['port']==3222
else:
    node=p.api('nodes','POST',{'name':'wawka-ipv4','address':alias,'port':3222,'countryCode':'PL','note':'Isolated IPv4 trial; existing wawka is unchanged','configProfile':{'activeConfigProfileUuid':profile['uuid'],'activeInbounds':ids}})
state['node_uuid']=node['uuid']
save(state_path,state)
for squad in p.api('internal-squads')['internalSquads']:
    old=[i['uuid'] if isinstance(i,dict) else i for i in squad['inbounds']]
    wanted=list(dict.fromkeys(old+ids))
    if old!=wanted: p.api('internal-squads','PATCH',{'uuid':squad['uuid'],'inbounds':wanted})
for attempt in range(20):
    node=next(n for n in p.api('nodes') if n['uuid']==state['node_uuid'])
    if node['isConnected']: break
    time.sleep(2)
else: raise RuntimeError('Isolated node did not connect')
print(json.dumps({'registered':True,'connected':True,'node_uuid':state['node_uuid']}))
'''

TEST_PUBLISH = PANEL_COMMON + '''
import tempfile,urllib.request,urllib.parse,base64
user=p.api('users/by-username/test_user')
inbound=state['config']['inbounds'][0]
server_stream=inbound['streamSettings']
with socket.socket() as sock:
    sock.bind(('127.0.0.1',0));port=sock.getsockname()[1]
stream={'network':'xhttp','security':'reality','realitySettings':{'serverName':server_stream['realitySettings']['serverNames'][0],'fingerprint':'firefox','publicKey':state['public_key'],'shortId':server_stream['realitySettings']['shortIds'][0]},'xhttpSettings':{**server_stream['xhttpSettings'],'extra':{'xmux':{'maxConnections':1}}}}
cfg={'log':{'loglevel':'warning'},'inbounds':[{'listen':'127.0.0.1','port':port,'protocol':'socks','settings':{'auth':'noauth','udp':False}}],'outbounds':[{'protocol':'vless','settings':{'vnext':[{'address':'45.144.48.43','port':10443,'users':[{'id':user['vlessUuid'],'encryption':'none'}]}]},'streamSettings':stream}]}
save(work/'probe.json',cfg)
name='remna-ipv4-probe'
assert subprocess.run(['docker','inspect',name],capture_output=True).returncode!=0
results={}
try:
    command(['docker','run','-d','--name',name,'--network','host','--entrypoint','/usr/local/bin/rw-core','-v',str(work/'probe.json')+':/probe.json:ro',settings['image'],'-config','/probe.json'])
    time.sleep(2)
    curl=['curl','--noproxy','','--proxy','socks5h://127.0.0.1:'+str(port),'--http1.1','--connect-timeout','8','--max-time','25','-fsS']
    for label,url in [('ipv4','https://api.ipify.org'),('dual_stack','https://api64.ipify.org')]:
        result=command(curl+[url]).strip()
        assert result=='45.144.48.43',(label,'unexpected egress')
        results[label]=result
    size=command(curl+['-o','/dev/null','-w','%{size_download}','https://speed.cloudflare.com/__down?bytes=1000000'])
    assert int(size)==1000000
    results['download_bytes']=int(size)
    v6=subprocess.run(curl+['-g','-k','https://[2606:4700:4700::1111]/cdn-cgi/trace'],capture_output=True)
    assert v6.returncode!=0,'Literal IPv6 unexpectedly succeeded'
    results['literal_ipv6_blocked']=True
finally:
    subprocess.run(['docker','rm','-f',name],capture_output=True)
    (work/'probe.json').unlink(missing_ok=True)
profile=p.api('config-profiles/'+state['profile_uuid'])
existing=next((h for h in p.api('hosts') if h['address']=='45.144.48.43' and h['port']==10443),None)
if existing:
    assert existing['inbound']['configProfileUuid']==profile['uuid']
    host=existing
else:
    host=p.api('hosts','POST',{'inbound':{'configProfileUuid':profile['uuid'],'configProfileInboundUuid':profile['inbounds'][0]['uuid']},'remark':'Poland - XHTTP - IPv4','address':'45.144.48.43','port':10443,'nodes':[state['node_uuid']],'fingerprint':'firefox','sni':server_stream['realitySettings']['serverNames'][0],'isDisabled':False,'isHidden':False,'internalSquads':{'mode':'EXCLUDE','squads':[]},'xhttpExtraParams':{'xmux':{'maxConnections':1}}})
state['host_uuid']=host['uuid'];state['checks']=results;save(state_path,state)
req=urllib.request.Request(settings['api_url']+'sub/'+user['shortUuid'],headers={'User-Agent':'Happ/2.0.0'})
with urllib.request.urlopen(req,timeout=25) as r: raw=r.read().decode()
if not raw.startswith('vless://'): raw=base64.b64decode(raw+'===').decode()
assert any(urllib.parse.urlsplit(line).hostname=='45.144.48.43' and urllib.parse.urlsplit(line).port==10443 for line in raw.splitlines() if line.startswith('vless://'))
results['published_and_in_subscription']=True
print(json.dumps(results))
'''

VERIFY = r'''
import json,subprocess
from pathlib import Path
def cmd(a):return subprocess.check_output(a,text=True)
base=json.loads(Path('/opt/remnanode-ipv4/baseline.json').read_text())
c=json.loads(cmd(['docker','inspect','remnanode']))[0]
core=cmd(['docker','top','remnanode','-eo','pid,comm'])
old_core=[line.strip() for line in base['core'].splitlines() if 'rw-core' in line]
new_core=[line.strip() for line in core.splitlines() if 'rw-core' in line]
print(json.dumps({'existing_container_unchanged':c['Id']==base['id'] and c['State']['Pid']==base['pid'] and c['State']['StartedAt']==base['started'],'existing_core_unchanged':old_core==new_core,'ipv4_container_running':json.loads(cmd(['docker','inspect','remnanode-ipv4']))[0]['State']['Running'],'container_ipv6_disabled':cmd(['docker','exec','remnanode-ipv4','cat','/proc/sys/net/ipv6/conf/all/disable_ipv6']).strip()=='1'}))
'''

if __name__ == '__main__':
    phases={'prepare':(PANEL,PREPARE),'install':(NODE,INSTALL),
            'register':(PANEL,REGISTER),'test-publish':(PANEL,TEST_PUBLISH),'verify':(NODE,VERIFY)}
    phase=sys.argv[1]
    target,source=phases[phase]
    if '--second' in sys.argv[2:]:
        if target==NODE: target='45.144.48.87'
        for old,new in [
            ('45.144.48.43','45.144.48.87'),
            ('8a73cbda-a258-4291-9ea7-96f91ede2f87','8ec45797-0a56-4108-a2d7-4c24e63a2338'),
            ('ipv4-trial-wawka','ipv4-trial-wawka2'),
            ('Poland-IPv4-Isolated','Poland2-IPv4-Isolated'),
            ('POLAND-IPV4-XHTTP','POLAND2-IPV4-XHTTP'),
            ('wawka-ipv4','wawka2-ipv4'),
            ('Poland - XHTTP - IPv4','Poland - wawka-2 - XHTTP - IPv4')]:
            source=source.replace(old,new)
    print(json.dumps(remote(target,source),ensure_ascii=False))
