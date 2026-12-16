"""perf-3145 diagnostic pass (scratch branch only). CI only. Trace/strace overhead: timings here are NOT gate data."""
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
(out / 'environment.json').write_text(json.dumps(dict(
    sha=os.environ.get('GITHUB_SHA'), framework=framework, runner=os.environ.get('RUNNER_OS'),
    dotnet=subprocess.check_output(['dotnet', '--info'], text=True)), indent=2))
base_env = dict(os.environ, DOTNET_TieredCompilation='0', LITEDB_PROFILE='1',
                BENCHMARK_HARNESS_SHA=os.environ.get('GITHUB_SHA', ''),
                BENCHMARK_CANDIDATE_SHA=os.environ.get('BENCHMARK_CANDIDATE_SHA', ''))


def dll(version):
    return root / version / 'bin' / 'Release' / framework / f'{version}.dll'


# Plain (untraced) interleaved runs first: wall clock and process CPU per scenario.
for repeat in range(1, 3):
    for version, config in ([('V5', 'v5'), ('V6', 'dev-os-cache')] if repeat % 2 else [('V6', 'dev-os-cache'), ('V5', 'v5')]):
        label = f'plain-{config}-{repeat}'
        with (out / f'{label}.log').open('w') as handle:
            subprocess.run(['dotnet', str(dll(version)), config, str(repeat), str(out / f'{label}.json')],
                           env=base_env, stdout=handle, stderr=subprocess.STDOUT, check=True, timeout=1500)

# Sampled stacks.
for repeat in range(1, 3):
    for version, config in ([('V5', 'v5'), ('V6', 'dev-os-cache')] if repeat % 2 else [('V6', 'dev-os-cache'), ('V5', 'v5')]):
        label = f'trace-{config}-{repeat}'
        trace = out / f'{label}.nettrace'
        command = ['dotnet-trace', 'collect', '--profile', 'cpu-sampling', '--providers',
                   'LiteDB-ScenarioProfile:0xffffffffffffffff:4,Microsoft-Windows-DotNETRuntime:0x1:4',
                   '--buffersize', '1024', '--output', str(trace), '--',
                   'dotnet', str(dll(version)), config, str(repeat), str(out / f'{label}.json')]
        with (out / f'{label}.log').open('w') as handle:
            subprocess.run(command, env=base_env, stdout=handle, stderr=subprocess.STDOUT, check=True, timeout=2400)
        subprocess.run(['dotnet', str(root / 'TraceReport/bin/Release/net8.0/TraceReport.dll'),
                        str(trace), str(out / f'{label}-frames.json')], check=True, timeout=1200)

if not linux:
    sys.exit(0)

# Linux: exact file sync / truncate / write syscall counts and durations per scenario.
LINE = re.compile(r'^(\d+)\s+([\d.]+)\s+(.*)$')
CALL = re.compile(r'^(\w+)\((.*)$')
RESUMED = re.compile(r'^<\.\.\. (\w+) resumed>(.*)$')
TAIL = re.compile(r'=\s+(-?\d+|\?)(?:\s+\w+)?(?:\s+\([^)]*\))?\s+<([\d.]+)>\s*$')
FD = re.compile(r'^\d+<([^>]*)>')
MARK = re.compile(r'litedb-marker-(begin|end)-([\w]+)')


def kind_of(path):
    name = os.path.basename(path)
    if '-log' in name:
        return 'wal'
    if name.endswith('.db'):
        return 'data'
    return 'other:' + re.sub(r'[0-9a-f]{32}', '*', name)


def parse(path):
    scenarios = {}
    current = None
    pending = {}
    for raw in path.open(errors='replace'):
        m = LINE.match(raw.rstrip('\n'))
        if not m:
            continue
        pid, _, rest = m.groups()
        r = RESUMED.match(rest)
        if r:
            name, tail = r.groups()
            if pid not in pending:
                continue
            name, args = pending.pop(pid)
            rest_args, rest_tail = args, tail
        else:
            c = CALL.match(rest)
            if not c:
                continue
            name, args = c.groups()
            if rest.endswith('<unfinished ...>'):
                pending[pid] = (name, args)
                continue
            rest_args, rest_tail = args, rest
        mk = MARK.search(rest_args)
        if mk:
            kind, scenario = mk.groups()
            current = scenario if kind == 'begin' else None
            continue
        if current is None or 'stat' in name:
            continue
        t = TAIL.search(rest_tail)
        if not t:
            continue
        ret, duration = t.groups()
        fd = FD.match(rest_args)
        if not fd:
            continue
        target = fd.group(1)
        if not ('litedb-ab-' in target):
            continue
        key = f'{name}:{kind_of(target)}'
        row = scenarios.setdefault(current, {}).setdefault(key, dict(count=0, seconds=0.0, bytes=0))
        row['count'] += 1
        row['seconds'] += float(duration)
        if name.startswith(('pwrite', 'write', 'pread', 'read')) and ret not in ('?',) and int(ret) > 0:
            row['bytes'] += int(ret)
    return scenarios


strace = shutil.which('strace')
if not strace:
    subprocess.run(['sudo', 'apt-get', 'install', '-y', '-q', 'strace'], check=True, timeout=600)
for version, config in [('V5', 'v5'), ('V6', 'dev-os-cache'), ('V6', 'dev-default')]:
    label = f'strace-{config}'
    trace = out / f'{label}.strace'
    command = ['strace', '-f', '--seccomp-bpf', '-ttt', '-T', '-y', '-qq',
               '-e', 'trace=fsync,fdatasync,sync_file_range,ftruncate,fallocate,pwrite64,write,writev,pwritev,pwritev2,pread64,%stat',
               '-o', str(trace), '--', 'dotnet', str(dll(version)), config, '1', str(out / f'{label}.json')]
    with (out / f'{label}.log').open('w') as handle:
        subprocess.run(command, env=base_env, stdout=handle, stderr=subprocess.STDOUT, check=True, timeout=2400)
    (out / f'{label}-syscalls.json').write_text(json.dumps(parse(trace), indent=2, sort_keys=True))
    trace.unlink()
