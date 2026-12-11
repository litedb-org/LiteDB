"""Audit the S0 legs and apply design v2.1 section 11.3 to them. Report only; does not run a benchmark.

usage: summarize.py <artifact root> <output dir> <candidate sha> <harness sha>

Audit (rejects the run): exactly three legs (Linux x64, Windows x64, macOS ARM64; .NET 8), each with the
complete (repetition, round, cell) set that run.py plans; one candidate and harness commit; one binary per
library; tiered compilation off; no smoke rows. Failed samples and four-process samples without overlap are
not rejections: they are excluded and counted per cell.

Statistics: every comparison is paired by round (the configurations of a cell run back to back), so drift of
the runner cancels. A ratio is reported as median [p25, p75] (min, max) over the valid pairs.
"""
import hashlib
import importlib.util
import json
from pathlib import Path
import statistics
import sys

GATE = 1.5
LEGS = {"Linux x64", "Windows x64", "macOS ARM64"}
spec = importlib.util.spec_from_file_location(
    "s0run", Path(__file__).resolve().parents[3] / "tools" / "SharedRequestBenchmarks" / "run.py")
run = importlib.util.module_from_spec(spec)
spec.loader.exec_module(run)


def platform(process):
    os_text = process["os"]
    name = "Windows x64" if "Windows" in os_text else "macOS ARM64" if any(
        n in os_text for n in ("Darwin", "macOS")) else "Linux x64"
    assert process["architecture"] == ("Arm64" if name == "macOS ARM64" else "X64"), process["architecture"]
    return name


def expected_keys():
    keys = set()
    for repetition in (1, 2):
        for round_id in range(6):
            for group in run.groups():
                for c in group:
                    keys.add((repetition, round_id, c["kind"], c["scenario"], c["config"]))
    return keys


def audit(file, candidate, harness):
    rows = json.loads(file.read_text())
    keys = [(r["repetition"], r["round"], r["kind"], r["scenario"], r["config"]) for r in rows]
    assert len(keys) == len(set(keys)) and set(keys) == expected_keys(), f"{file}: incomplete or duplicate cells"
    plan = {(c["kind"], c["scenario"], c["config"]): c for g in run.groups() for c in g}
    binaries = {}
    leg = None
    for row in rows:
        assert row["smoke"] is False, "smoke row"
        c = plan[(row["kind"], row["scenario"], row["config"])]
        assert row["requests"] == c["requests"] and row["processCount"] == c["processCount"], "planned cell"
        if row["failed"]:
            continue
        assert row["verified"] is True and row["latencyMs"] > 0
        assert len(row["processes"]) == c["processCount"], "process count"
        for process in row["processes"]:
            assert process["smoke"] is False
            assert process["candidateCommit"] == candidate, "candidate commit"
            assert process["harnessCommit"] == harness, "harness commit"
            assert process["tieredCompilation"] == "0"
            assert process["framework"] == ".NETCoreApp,Version=v8.0" and process["runtime"].startswith(".NET 8.")
            name = f"{platform(process)}|{process['framework']}"
            assert leg in (None, name), (leg, name)
            leg = name
            library = "v5" if c["config"] in ("v5", "pair-v5") else "v6"
            binaries.setdefault(library, set()).add(process["assemblySha256"])
        row["overlapRejected"] = c["kind"] == "four" and row["peakOverlappingWorkers"] < 2
    assert leg is not None, f"{file}: no valid sample"
    assert all(len(v) == 1 for v in binaries.values()) and set(binaries) == {"v5", "v6"}, binaries
    return leg.split("|")[0], rows


def quantiles(values):
    values = sorted(values)
    if not values:
        return None
    def at(q):
        position = q * (len(values) - 1)
        low = int(position)
        high = min(low + 1, len(values) - 1)
        return values[low] + (values[high] - values[low]) * (position - low)
    return dict(n=len(values), median=at(.5), p25=at(.25), p75=at(.75), low=values[0], high=values[-1])


class Leg:
    def __init__(self, name, rows):
        self.name = name
        self.rows = rows
        self.valid = {}
        self.counts = {}
        for r in rows:
            key = (r["kind"], r["scenario"], r["config"])
            total, bad = self.counts.get(key, (0, 0))
            ok = not r["failed"] and not r.get("overlapRejected")
            self.counts[key] = (total + 1, bad + (not ok))
            if ok:
                self.valid[key + (r["repetition"], r["round"])] = r

    def value(self, kind, scenario, config, rep, rnd, metric="latencyMs"):
        row = self.valid.get((kind, scenario, config, rep, rnd))
        return None if row is None else row[metric]

    def paired(self, function):
        """function(rep, round) -> float or None; collected over all 12 rounds."""
        out = []
        for rep in (1, 2):
            for rnd in range(6):
                try:
                    value = function(rep, rnd)
                except TypeError:  # a missing sample in the pair
                    value = None
                if value is not None:
                    out.append(value)
        return quantiles(out)

    def cell(self, kind, scenario, config, metric="latencyMs"):
        values = [r[metric] for k, r in self.valid.items() if k[:3] == (kind, scenario, config)]
        stats = quantiles(values)
        if stats:
            for rep in (1, 2):
                stats[f"rep{rep}"] = statistics.median(
                    [r[metric] for k, r in self.valid.items() if k[:3] == (kind, scenario, config) and k[3] == rep] or [0])
            total, bad = self.counts[(kind, scenario, config)]
            stats["excluded"] = bad
        return stats


def fmt(q, unit="x", digits=2):
    if not q:
        return "n/a"
    f = f"{{:.{digits}f}}"
    return (f"{f.format(q['median'])}{unit} [{f.format(q['p25'])}, {f.format(q['p75'])}] "
            f"({f.format(q['low'])}, {f.format(q['high'])}) n={q['n']}")


def questions(leg):
    v = leg.value
    q = {}
    for s in ("read", "insert", "mixed"):
        q[f"A linger/v5 {s}"] = leg.paired(lambda e, r: v("one", s, "linger", e, r) / v("one", s, "v5", e, r))
        q[f"A linger0/v5 {s}"] = leg.paired(lambda e, r: v("one", s, "linger0", e, r) / v("one", s, "v5", e, r))
        q[f"anchor/v5 {s}"] = leg.paired(lambda e, r: v("one", s, "anchor", e, r) / v("one", s, "v5", e, r))
    for s in ("insert", "mixed"):
        q[f"B linger/linger0 {s}"] = leg.paired(lambda e, r: v("one", s, "linger", e, r) / v("one", s, "linger0", e, r))
    q["B linger/linger0 read"] = leg.paired(lambda e, r: v("one", "read", "linger", e, r) / v("one", "read", "linger0", e, r))
    for probe in ("probe-plain", "probe-encrypted"):
        q[f"C (anchor+2*{probe})/v5 read"] = leg.paired(lambda e, r: (
            v("one", "read", "anchor", e, r) + 2 * v("probe", "probe", probe, e, r)) / v("one", "read", "v5", e, r))
    for s in ("insert", "mixed"):
        q[f"D (siblings-ckpt+2*probe)/v5 {s}"] = leg.paired(lambda e, r: (
            v("one", s, "siblings-ckpt", e, r) + 2 * v("probe", "probe", "probe-plain", e, r)) / v("one", s, "v5", e, r))
        q[f"E anchor-ckpt-anchor ms {s}"] = leg.paired(lambda e, r: v("one", s, "anchor-ckpt", e, r) - v("one", s, "anchor", e, r))
        q[f"E gap ms {s}"] = leg.paired(lambda e, r: v("one", s, "siblings-ckpt", e, r) + 2 * v(
            "probe", "probe", "probe-plain", e, r) - GATE * v("one", s, "v5", e, r))
        q[f"F siblings-ckpt-anchor-ckpt ms {s}"] = leg.paired(lambda e, r: v("one", s, "siblings-ckpt", e, r) - v("one", s, "anchor-ckpt", e, r))
        q[f"G siblings/siblings-ckpt {s}"] = leg.paired(lambda e, r: v("one", s, "siblings", e, r) / v("one", s, "siblings-ckpt", e, r))
    for metric in ("medianMs", "latencyMs", "p99Ms"):
        q[f"H open-idle/none {metric}"] = leg.paired(lambda e, r: v("writer", "insert", "writer-open-idle", e, r, metric) / v("writer", "insert", "writer-none", e, r, metric))
        q[f"H request-linger/request-linger0 {metric}"] = leg.paired(lambda e, r: v("writer", "insert", "writer-request-linger", e, r, metric) / v("writer", "insert", "writer-request-linger0", e, r, metric))
        q[f"H request-linger0/none {metric}"] = leg.paired(lambda e, r: v("writer", "insert", "writer-request-linger0", e, r, metric) / v("writer", "insert", "writer-none", e, r, metric))
    for probe in ("probe-plain", "probe-encrypted"):
        q[f"I 2*{probe}/v5 read"] = leg.paired(lambda e, r: 2 * v("probe", "probe", probe, e, r) / v("one", "read", "v5", e, r))
    for s in ("read", "insert"):
        q[f"J pair linger/linger0 {s}"] = leg.paired(lambda e, r: v("pair", s, "pair-linger", e, r) / v("pair", s, "pair-linger0", e, r))
        q[f"J pair linger/v5 {s}"] = leg.paired(lambda e, r: v("pair", s, "pair-linger", e, r) / v("pair", s, "pair-v5", e, r))
        q[f"J pair linger0/v5 {s}"] = leg.paired(lambda e, r: v("pair", s, "pair-linger0", e, r) / v("pair", s, "pair-v5", e, r))
    for s in ("read", "insert", "mixed"):
        for c in ("linger0", "linger", "siblings-ckpt"):
            q[f"K four {c}/v5 {s}"] = leg.paired(lambda e, r: v("four", s, c, e, r) / v("four", s, "v5", e, r))
        q[f"L threads4/siblings-ckpt one {s}"] = leg.paired(lambda e, r: v("threads4", s, "threads4-siblings-ckpt", e, r) / v("one", s, "siblings-ckpt", e, r))
        q[f"L threads4/v5 four {s}"] = leg.paired(lambda e, r: v("threads4", s, "threads4-siblings-ckpt", e, r) / v("four", s, "v5", e, r))
    return q


def idle_evidence(leg):
    out = {}
    for (kind, scenario, config, *_), row in leg.valid.items():
        key = f"{kind} {scenario} {config}"
        for p in row["processes"]:
            entry = out.setdefault(key, dict(idleAfterLoop=0, processes=0, pairIdle=0, peerRequests=0, peerIdle=0))
            entry["processes"] += 1
            entry["idleAfterLoop"] += sum(p.get("idleAfterLoop") or [])
            entry["pairIdle"] += p.get("pairIdleAfterRequest") or 0
            entry["peerRequests"] += p.get("peerRequests") or 0
            entry["peerIdle"] += p.get("peerIdleAfterRequest") or 0
    return out


def main():
    root, out, candidate, harness = Path(sys.argv[1]), Path(sys.argv[2]), sys.argv[3], sys.argv[4]
    out.mkdir(parents=True, exist_ok=True)
    files = sorted(root.glob("**/all.json"))
    legs = {}
    manifest = {}
    for file in files:
        name, rows = audit(file, candidate, harness)
        assert name not in legs, f"duplicate leg {name}"
        legs[name] = Leg(name, rows)
        manifest[str(file.relative_to(root))] = hashlib.sha256(file.read_bytes()).hexdigest()
    assert set(legs) <= LEGS, set(legs)
    complete = set(legs) == LEGS
    summary = {}
    lines = [f"Candidate `{candidate}`, harness `{harness}`. Legs: {', '.join(sorted(legs))}"
             + ("" if complete else " (INCOMPLETE: missing " + ", ".join(sorted(LEGS - set(legs))) + ")"), ""]
    for name in sorted(legs):
        leg = legs[name]
        cells = {}
        lines += [f"## {name}", "", "| Kind | Scenario | Config | n (excl.) | median ms | p25–p75 | min–max | rep1 / rep2 median |",
                  "| --- | --- | --- | ---: | ---: | ---: | ---: | ---: |"]
        for group in run.groups():
            for c in group:
                metrics = ["latencyMs"] + (["medianMs", "p99Ms"] if c["kind"] in ("writer", "probe") else [])
                for metric in metrics:
                    s = leg.cell(c["kind"], c["scenario"], c["config"], metric)
                    cells[f"{c['kind']}|{c['scenario']}|{c['config']}|{metric}"] = s
                    label = c["config"] + ("" if metric == "latencyMs" else f" ({metric})")
                    if s is None:
                        lines.append(f"| {c['kind']} | {c['scenario']} | {label} | 0 | n/a | | | |")
                        continue
                    lines.append(f"| {c['kind']} | {c['scenario']} | {label} | {s['n']} ({s['excluded']}) | {s['median']:.4f} | "
                                 f"{s['p25']:.4f}–{s['p75']:.4f} | {s['low']:.4f}–{s['high']:.4f} | {s['rep1']:.4f} / {s['rep2']:.4f} |")
        q = questions(leg)
        lines += ["", "| Comparison (paired by round) | median [p25, p75] (min, max) |", "| --- | --- |"]
        for key, value in q.items():
            lines.append(f"| {key} | {fmt(value, ' ms' if ' ms' in key else 'x', 4 if 'probe' in key and key.startswith('I') else 3 if ' ms' in key else 2)} |")
        idle = idle_evidence(leg)
        lines += ["", "| Cell | processes | idle after loop | pair idle after request | peer requests | peer idle after request |",
                  "| --- | ---: | ---: | ---: | ---: | ---: |"]
        for key in sorted(idle):
            e = idle[key]
            if any(e[k] for k in ("idleAfterLoop", "pairIdle", "peerRequests")):
                lines.append(f"| {key} | {e['processes']} | {e['idleAfterLoop']} | {e['pairIdle']} | {e['peerRequests']} | {e['peerIdle']} |")
        failures = [f"{r['repetition']}/{r['round']} {r['kind']} {r['scenario']} {r['config']}: "
                    + (r.get("error", "")[:400].replace("\n", " | ") if r["failed"] else "no overlap")
                    for r in leg.rows if r["failed"] or r.get("overlapRejected")]
        lines += ["", f"Excluded samples: {len(failures)}"] + [f"- {f}" for f in failures] + [""]
        summary[name] = dict(cells=cells, questions=q, idle=idle, excluded=failures)
    (out / "summary.json").write_text(json.dumps(summary, indent=2) + "\n")
    (out / "artifact-sha256.json").write_text(json.dumps(manifest, indent=2) + "\n")
    (out / "results.md").write_text("\n".join(lines) + "\n")
    print(f"Audited {len(legs)} legs, {sum(len(l.rows) for l in legs.values())} samples"
          + ("" if complete else " (incomplete set of legs)"))


if __name__ == "__main__":
    main()
