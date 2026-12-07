"""Run built revisions on the same host; rotate order within each block."""
import argparse
import csv
import os
import re
import statistics
import subprocess
import sys
import xml.etree.ElementTree as ET
from pathlib import Path

parser = argparse.ArgumentParser()
parser.add_argument("baseline", type=Path)
parser.add_argument("mixed", type=Path)
parser.add_argument("candidate", type=Path)
parser.add_argument("--blocks", type=int, default=6)
args = parser.parse_args()
variants = [("r4b", args.baseline), ("mixed", args.mixed), ("split", args.candidate)]
workloads = ("scalar", "two-serial", "two-parallel", "pipes", "long-loop", "stack-shallow", "stack-deep")
writer = csv.writer(sys.stdout)
writer.writerow(("workload", "block", "variant", "ns_per_event", "bytes_per_event", "target_framework"))
env = {**os.environ, "UBYTEC_PUBLICATION_SHAPE_BENCH": "1"}

def execute(cmd, root):
    return subprocess.check_output(cmd, cwd=root, env=env, text=True, stderr=subprocess.STDOUT)

def target_framework(root):
    tfm = ET.parse(root / "Directory.Build.props").findtext(".//TargetFramework")
    if not tfm:
        raise RuntimeError(f"Missing TargetFramework in {root}")
    return tfm

def measure(root, workload):
    if workload == "journal-storage":
        log = execute(["dotnet", "test", str(root / "Ubytec.Tests/Ubytec.Tests.csproj"),
                       "-c", "Release", "--no-build", "--no-restore",
                       "--filter", "FullyQualifiedName~ComparePagedStorageWithGrowingList",
                       "--logger", "console;verbosity=detailed"], root)
        rows = re.findall(r"journal_storage_paged,(\d+),(\d+),(\d+),(\d+)", log)
        if len(rows) != 7:
            raise RuntimeError(f"Expected 7 storage samples, got {len(rows)}: {log[-4000:]}")
        return statistics.median(int(r[2])/int(r[1]) for r in rows), statistics.median(int(r[3])/int(r[1]) for r in rows)
    dll = root / "benchmarks/performance/RuntimeProfile/bin/Release" / target_framework(root) / "Ubytec.RuntimeProfile.dll"
    log = execute(["dotnet", str(dll), workload, "measure", "adaptive"], root)
    rows = [r for r in csv.reader(log.splitlines()) if r and r[0] == workload]
    if len(rows) != 7:
        raise RuntimeError(f"Expected 7 runtime samples, got {len(rows)}")
    return statistics.median(int(r[3])/int(r[2]) for r in rows), statistics.median(int(r[5])/int(r[2]) for r in rows)

for workload in ("journal-storage", *workloads):
    results = {label: [] for label, _ in variants}
    for block in range(args.blocks):
        order = variants[block % 3:] + variants[:block % 3]
        if (block // 3) % 2:
            order.reverse()
        for label, root in order:
            ns, allocated = measure(root.resolve(), workload)
            results[label].append(ns)
            writer.writerow((workload, block, label, f"{ns:.6f}", f"{allocated:.6f}", target_framework(root)))
            sys.stdout.flush()
    for label in ("mixed", "split"):
        ratios = [x/y for x, y in zip(results[label], results["r4b"])]
        # Ratios spanning different target frameworks include host runtime effects.
        print(f"summary,{workload},{label},{statistics.median(ratios):.6f},{sum(x < 1 for x in ratios)},{len(ratios)}", flush=True)
