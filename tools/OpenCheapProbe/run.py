"""open-cheap scratch profiler (diagnostic only; not a gate measurement).
usage: run.py <out-dir> <lib-name>=<LiteDB checkout dir> ...
Builds a plain and an instrumented probe per library plus a 5.0.21 probe, then runs
interleaved repetitions per mode and one instrumented pass. On Linux also captures
strace syscall counts per open (counts only)."""
import os, sys, subprocess, shutil, json, platform, re
here = os.path.dirname(os.path.abspath(__file__))
out = os.path.abspath(sys.argv[1]); os.makedirs(out, exist_ok=True)
libs = dict(a.split('=', 1) for a in sys.argv[2:])
N = int(os.environ.get('OCP_N', '400')); REPS = int(os.environ.get('OCP_REPS', '3'))
linux = platform.system() == 'Linux'

def run(cmd, log, env=None, check=True):
    with open(log, 'a') as f:
        f.write('$ ' + ' '.join(cmd) + '\n'); f.flush()
        r = subprocess.run(cmd, stdout=subprocess.PIPE, stderr=subprocess.STDOUT, text=True, env=env)
        f.write(r.stdout)
    if check and r.returncode: raise SystemExit(f'failed: {cmd}\n{r.stdout[-3000:]}')
    return r.stdout

def build(name, proj_dir, extra):
    work = os.path.join(out, 'build', name)
    shutil.copytree(proj_dir, work, dirs_exist_ok=True)
    if 'Probe5' in proj_dir:
        shutil.copy(os.path.join(here, 'Probe', 'Program.cs'), os.path.join(work, 'Program.cs'))
        p = os.path.join(work, 'Probe5.csproj'); s = open(p).read().replace('../Probe/Program.cs', 'Program.cs'); open(p, 'w').write(s)
    run(['dotnet', 'build', work, '-c', 'Release', '-o', os.path.join(out, 'bin', name), '--nologo',
         '-p:GitVersionEnabled=false', '-p:TestingEnabled=false'] + extra, os.path.join(out, 'build.log'))
    return os.path.join(out, 'bin', name, ('Probe5' if 'Probe5' in proj_dir else 'Probe') + '.dll')

probes = {'v5': build('v5', os.path.join(here, 'Probe5'), [])}
for name, src in libs.items():
    src = os.path.abspath(src)
    probes[name] = build(name, os.path.join(here, 'Probe'), [f'-p:LiteDBProject={src}/LiteDB/LiteDB.csproj', '-p:TargetFrameworks=net8.0'])
    inst = src + '-instr'
    shutil.copytree(src, inst, dirs_exist_ok=True, ignore=shutil.ignore_patterns('.git', 'bin', 'obj'))
    run([sys.executable, os.path.join(here, 'instrument.py'), inst], os.path.join(out, 'build.log'))
    shutil.copy(os.path.join(here, 'OpenProf.cs.txt'), os.path.join(inst, 'LiteDB', 'OpenProf.cs'))
    probes[name + '-instr'] = build(name + '-instr', os.path.join(here, 'Probe'), [f'-p:LiteDBProject={inst}/LiteDB/LiteDB.csproj', '-p:TargetFrameworks=net8.0'])

modes = {'v5': ['direct', 'shared']}
for name in libs: modes[name] = os.environ.get('OCP_MODES_' + name, 'direct,legacy,onefile0,onefile').split(',')
results = []
for rep in range(1, REPS + 1):
    for name in ['v5'] + list(libs):
        for mode in modes[name]:
            o = run(['dotnet', probes[name], mode, str(N), '-'], os.path.join(out, f'run-{name}-{mode}.log'), check=False)
            m = re.search(r'RESULT (.*)', o)
            row = {'lib': name, 'mode': mode, 'rep': rep}
            if m: row.update({k: v for k, v in (kv.split('=') for kv in m.group(1).split())})
            else: row['error'] = o[-400:]
            results.append(row); print(json.dumps(row), flush=True)
env = dict(os.environ, OPEN_PROF='1')
for name in libs:
    for mode in modes[name]:
        o = run(['dotnet', probes[name + '-instr'], mode, str(N), '-'], os.path.join(out, f'prof-{name}-{mode}.txt'), env=env, check=False)
if linux and shutil.which('strace'):
    for name in ['v5'] + list(libs):
        for mode in modes[name]:
            trace = os.path.join(out, f'strace-{name}-{mode}.raw')
            run(['strace', '-f', '-qq', '-o', trace, 'dotnet', probes[name], mode, '20', '-'], os.path.join(out, 'strace.log'), check=False)
            try:
                c = run([sys.executable, os.path.join(here, 'slice.py'), trace, trace + '.slice', '20'], os.path.join(out, f'strace-{name}-{mode}.txt'), check=False)
            finally:
                if os.path.exists(trace): os.remove(trace)
json.dump({'os': platform.platform(), 'n': N, 'results': results}, open(os.path.join(out, 'results.json'), 'w'), indent=1)
