"""Measure built baseline and candidate RuntimeProfile DLLs with alternating process order."""
import argparse
import csv
import os
import statistics
import subprocess
import sys

parser = argparse.ArgumentParser()
parser.add_argument("baseline")
parser.add_argument("candidate")
parser.add_argument("--dotnet", default="dotnet")
parser.add_argument("--pairs", type=int, default=12)
parser.add_argument("--tiered", choices=("0", "1"), default="1")
args = parser.parse_args()
out = csv.writer(sys.stdout)
out.writerow(("workload", "block", "variant", "median_ns", "median_bytes"))
for workload in ("long-loop", "scalar", "pipes", "stack-shallow"):
    for block in range(args.pairs):
        variants = [("base", args.baseline), ("candidate", args.candidate)]
        if block % 2:
            variants.reverse()
        for label, dll in variants:
            run = subprocess.check_output([args.dotnet, dll, workload, "measure", "adaptive"],
                env={**os.environ, "DOTNET_TieredCompilation": args.tiered}, text=True)
            rows = [r for r in csv.reader(run.splitlines()) if r[0] == workload]
            if len(rows) != 7:
                raise ValueError("Incomplete managed timing batch")
            out.writerow((workload, block, label, statistics.median(int(r[3]) for r in rows),
                          statistics.median(int(r[5]) for r in rows)))
            sys.stdout.flush()
