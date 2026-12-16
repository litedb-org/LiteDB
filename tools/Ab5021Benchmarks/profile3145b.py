"""perf-3145 diagnostic pass 2 (scratch branch only). CI only; timings under perf/strace are not gate data."""
import gzip
import json
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys

if os.environ.get('GITHUB_ACTIONS') != 'true':
    raise RuntimeError('Profiling runs only on GitHub Actions')
framework, destination = sys.argv[1:]
out = Path(destination).resolve()
out.mkdir(parents=True, exist_ok=True)
root = Path(__file__).resolve().parent
linux = sys.platform.startswith('linux')
base_env = dict(os.environ, DOTNET_TieredCompilation='0', LITEDB_PROFILE='1',
                BENCHMARK_HARNESS_SHA=os.environ.get('GITHUB_SHA', ''),
                BENCHMARK_CANDIDATE_SHA=os.environ.get('GITHUB_SHA', ''))


def dll(version):
    return root / version / 'bin' / 'Release' / framework / f'{version}.dll'


PARTS = set(os.environ.get('P3145_PARTS', 'probe,perf,strace').split(','))
probe = root / 'FlushProbe' / 'bin' / 'Release' / 'net8.0' / 'FlushProbe.dll'
for repeat in ((1, 2) if 'probe' in PARTS else ()):
    with (out / f'flushprobe-{repeat}.log').open('w') as handle:
        subprocess.run(['dotnet', str(probe), str(out / f'flushprobe-{repeat}.json')], env=base_env,
                       stdout=handle, stderr=subprocess.STDOUT, check=True, timeout=1200)
if not linux:
    sys.exit(0)

# perf: on-CPU cycles, only inside the selected scenario window (perf --control fifo, harness toggles it).
SCENARIOS = os.environ.get('P3145_SCENARIOS', 'bulk_insert_100k,single_insert_5k_tx,checkpoint_100k,aggregate_scan_3x100k,open_close_20x').split(',')
for repeat in ((1, 2) if 'perf' in PARTS else ()):
    for scenario in SCENARIOS:
        for version, config in ([('V5', 'v5'), ('V6', 'dev-os-cache')] if repeat % 2 else [('V6', 'dev-os-cache'), ('V5', 'v5')]):
            label = f'perf-{config}-{scenario}-{repeat}'
            ctl, ack = out / 'perf.ctl', out / 'perf.ack'
            for fifo in (ctl, ack):
                if fifo.exists():
                    fifo.unlink()
                os.mkfifo(fifo)
            data = out / f'{label}.data'
            # W^X double mapping hides JIT code from perf maps; R2R code is not in the map either.
            env = dict(base_env, DOTNET_PerfMapEnabled='1', DOTNET_EnableWriteXorExecute='0', DOTNET_ReadyToRun='0', PERF_CTL=str(ctl), PERF_ACK=str(ack),
                       PERF_SCENARIO=scenario)
            command = ['perf', 'record', '-F', '10000', '-g', '-D', '-1', '--control', f'fifo:{ctl},{ack}',
                       '-o', str(data), '--', 'dotnet', str(dll(version)), config, str(repeat), str(out / f'{label}.json')]
            with (out / f'{label}.log').open('w') as handle:
                subprocess.run(command, env=env, stdout=handle, stderr=subprocess.STDOUT, check=True, timeout=1500)
            script = subprocess.run(['perf', 'script', '-i', str(data), '-F', 'comm,tid,period,ip,sym,dso'],
                                    capture_output=True, check=True, timeout=900).stdout
            with gzip.open(out / f'{label}.script.gz', 'wb') as handle:
                handle.write(script)
            data.unlink()

# strace: exact file sync / truncate / write syscalls per scenario (openat markers).
LINE = re.compile(r'^(\d+)\s+([\d.]+)\s+(.*)$')
CALL = re.compile(r'^(\w+)\((.*)$')
RESUMED = re.compile(r'^<\.\.\. (\w+) resumed>(.*)$')
TAIL = re.compile(r'=\s+(-?\d+|\?)(?:\s+\w+)?(?:\s+\([^)]*\))?\s+<([\d.]+)>\s*$')
FD = re.compile(r'^\d+<([^>]*)>')
MARK = re.compile(r'litedb-marker-(begin|end)-(\w+)')


def kind_of(path):
    name = os.path.basename(path)
    if '-log' in name:
        return 'wal'
    if name.endswith('.db'):
        return 'data'
    return 'other:' + name


def parse(lines):
    scenarios, current, pending = {}, None, {}
    for raw in lines:
        m = LINE.match(raw.rstrip('\n'))
        if not m:
            continue
        pid, _, rest = m.groups()
        r = RESUMED.match(rest)
        if r:
            if pid not in pending:
                continue
            name, args = pending.pop(pid)
            tail = r.group(2)
        else:
            c = CALL.match(rest)
            if not c:
                continue
            name, args = c.groups()
            if rest.endswith('<unfinished ...>'):
                pending[pid] = (name, args)
                continue
            tail = rest
        mk = MARK.search(args)
        if mk:
            current = mk.group(2) if mk.group(1) == 'begin' else None
            continue
        if current is None or name == 'openat':
            continue
        t = TAIL.search(tail)
        fd = FD.match(args)
        if not t or not fd or 'litedb-ab-' not in fd.group(1):
            continue
        ret, duration = t.groups()
        row = scenarios.setdefault(current, {}).setdefault(f'{name}:{kind_of(fd.group(1))}', dict(count=0, seconds=0.0, bytes=0))
        row['count'] += 1
        row['seconds'] += float(duration)
        if name.startswith(('pwrite', 'write', 'pread')) and ret != '?' and int(ret) > 0:
            row['bytes'] += int(ret)
    return scenarios


for version, config in ([('V5', 'v5'), ('V6', 'dev-os-cache'), ('V6', 'dev-default')] if 'strace' in PARTS else []):
    label = f'strace-{config}'
    trace = out / f'{label}.strace'
    command = ['strace', '-f', '-ttt', '-T', '-y', '-qq',
               '-e', 'trace=openat,fsync,fdatasync,sync_file_range,ftruncate,fallocate,pwrite64,write,writev,pwritev,pwritev2,pread64',
               '-o', str(trace), '--', 'dotnet', str(dll(version)), config, '1', str(out / f'{label}.json')]
    with (out / f'{label}.log').open('w') as handle:
        subprocess.run(command, env=base_env, stdout=handle, stderr=subprocess.STDOUT, check=True, timeout=2400)
    with trace.open(errors='replace') as lines:
        parsed = parse(lines)
    (out / f'{label}-syscalls.json').write_text(json.dumps(parsed, indent=2, sort_keys=True))
    with trace.open('rb') as src, gzip.open(out / f'{label}.strace.gz', 'wb') as dst:
        shutil.copyfileobj(src, dst)
    trace.unlink()
    if not parsed:
        raise RuntimeError(f'strace markers not decoded for {config}')
