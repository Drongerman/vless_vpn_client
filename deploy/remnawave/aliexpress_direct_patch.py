"""Prepare an updated Happ routing profile; never deploy or reconnect anything.

Input must be the full JSON profile decoded from the current `routing` header.
Keep its DNS, geo-file URLs, route order, and all unrelated rules unchanged.
AliExpress domain sources:
https://github.com/v2fly/domain-list-community/blob/master/data/alibaba
"""
import argparse
import copy
import json
from pathlib import Path
import time


DIRECT_DOMAINS = (
    'aliexpress.ru', 'aliexpress.com', 'aliexpress-media.com',
    'ae-rus.net', 'aedns.ru', 'aeplatform.ru', 'aestatic.net',
    'alicdn.com', 'aliimg.com',
)


def amend(profile, now=None):
    if not isinstance(profile, dict) or not isinstance(profile.get('DirectSites'), list):
        raise ValueError('Expected the full Happ profile with DirectSites')
    if any(not isinstance(rule, str) for rule in profile['DirectSites']):
        raise ValueError('DirectSites must contain strings')
    result = copy.deepcopy(profile)
    for domain in DIRECT_DOMAINS:
        rule = 'domain:' + domain
        if rule not in result['DirectSites']:
            result['DirectSites'].append(rule)
    previous = str(profile.get('LastUpdated', '0'))
    if not previous.isdecimal():
        raise ValueError('Non-Unix LastUpdated: review the source profile first')
    result['LastUpdated'] = str(max(int(time.time() if now is None else now), int(previous) + 1))
    return result


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('source', type=Path)
    parser.add_argument('destination', type=Path)
    args = parser.parse_args()
    if args.source.resolve() == args.destination.resolve():
        parser.error('Write a separate candidate file; preserve the original')
    source = json.loads(args.source.read_text(encoding='utf-8-sig'))
    candidate = amend(source)
    with args.destination.open('x', encoding='utf-8') as output:
        json.dump(candidate, output, ensure_ascii=False, indent=2)
        output.write('\n')
    print(json.dumps({'added_direct_rules': len(candidate['DirectSites']) - len(source['DirectSites']),
                      'deployed': False}))
