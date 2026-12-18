"""q2-drain-flake scratch loop: repeat one test, preserve every failure and the runtime guard."""
import argparse, json, os, subprocess
from pathlib import Path
import xml.etree.ElementTree as ET
parser = argparse.ArgumentParser()
parser.add_argument('--framework', required=True)
parser.add_argument('--repeat', type=int, default=300)
parser.add_argument('--runtime-major', required=True)
parser.add_argument('--test', required=True)
args = parser.parse_args()
output = Path('artifacts_temp/q2-drain'); output.mkdir(parents=True, exist_ok=True)
config_path = Path(f'LiteDB.Tests/bin/Release/{args.framework}/LiteDB.Tests.runtimeconfig.json')
config = json.loads(config_path.read_text(encoding='utf-8-sig'))
config['runtimeOptions']['framework']['version'] = f'{args.runtime_major}.0.0'
config['runtimeOptions']['rollForward'] = 'LatestPatch'
config_path.write_text(json.dumps(config, indent=2))
os.environ['LITEDB_EXPECTED_RUNTIME_MAJOR'] = args.runtime_major
os.environ['LITEDB_EXPECTED_ARCHITECTURE'] = 'X64'
ns = {'t': 'http://microsoft.com/schemas/VisualStudio/TeamTest/2010'}
report = dict(sha=os.environ.get('GITHUB_SHA'), test=args.test, runtimeMajor=args.runtime_major, passed=0, errors=[])
for repeat in range(args.repeat):
    trx = output / f'{repeat}.trx'
    command = ['dotnet', 'vstest', f'LiteDB.Tests/bin/Release/{args.framework}/LiteDB.Tests.dll',
               f'/Framework:.NETCoreApp,Version=v{args.runtime_major}.0', '/Platform:x64', '/Settings:tests.runsettings',
               '/TestCaseFilter:FullyQualifiedName=' + args.test, f'/Logger:trx;LogFileName={trx.name}', '/ResultsDirectory:' + str(output)]
    with (output / f'{repeat}.log').open('w') as log:
        result = subprocess.run(command, stdout=log, stderr=subprocess.STDOUT, timeout=300)
    try:
        tree = ET.parse(trx)
        rows = tree.findall('.//t:UnitTestResult', ns)
        if len(rows) != 1 or rows[0].attrib['outcome'] != 'Passed' or result.returncode:
            raise RuntimeError(f'outcome={[r.attrib["outcome"] for r in rows]} exit={result.returncode}')
        report['passed'] += 1
        trx.unlink(); (output / f'{repeat}.log').unlink()
    except Exception as error:
        report['errors'].append(f'{repeat}: {error}')
    (output / 'summary.json').write_text(json.dumps(report, indent=2))
    print(f'{repeat + 1}/{args.repeat}: {len(report["errors"])} failures', flush=True)
if report['passed'] != args.repeat:
    raise SystemExit('\n'.join(report['errors']) or 'Missing repetitions')
