#!/usr/bin/env python3
"""Same-work native kernels, compilation costs, and optional Linux perf profiling."""
import argparse
import hashlib
import json
import math
import os
import platform
import re
import statistics
import subprocess
from pathlib import Path

ROOT = Path(__file__).resolve().parents[2]

UBC = """module (name:"performance",version:"0.1",author:"Ubytec")
{
    func Mix(t_uint64 seed,t_uint64 count) -> t_uint64
    {
        local
        {
            t_uint64 i 0
            t_uint64 x 0
        }
        x = @seed;
        while @i < @count;
            x = (@x * 33 + @i) & 1048575;
            ++i;
        end;
        return @x;
    }
    func Sum(t_uint64 data,t_uint64 count) -> t_uint64
    {
        local
        {
            t_uint64 i 0
            t_uint64 sum 0
        }
        while @i < @count;
            load sum;
            load data;
            load i;
            add;
            load t_byte;
            add;
            store sum;
            ++i;
        end;
        return @sum;
    }
}
"""

C = """#include <stdint.h>
#include <stddef.h>
#define JOIN0(a,b) a##b
#define JOIN(a,b) JOIN0(a,b)
uint64_t JOIN(PREFIX,_Mix)(uint64_t x,uint64_t n) {
    for(uint64_t i=0;i<n;++i) x=(x*33+i)&1048575;
    return x;
}
uint64_t JOIN(PREFIX,_Sum)(uint64_t addr,uint64_t n) {
    const unsigned char *p=(const unsigned char *)(uintptr_t)addr;
    uint64_t sum=0;
    for(uint64_t i=0;i<n;++i) sum+=p[i];
    return sum;
}
"""

RUST = """#![no_std]
#[no_mangle]
pub extern "C" fn rust_Mix(mut x:u64,n:u64)->u64 {
    for i in 0..n { x=(x.wrapping_mul(33).wrapping_add(i))&1048575; }
    x
}
#[no_mangle]
pub unsafe extern "C" fn rust_Sum(addr:u64,n:u64)->u64 {
    let bytes=core::slice::from_raw_parts(addr as *const u8,n as usize);
    bytes.iter().fold(0u64,|sum,&b|sum+b as u64)
}
"""

HARNESS = """#define _POSIX_C_SOURCE 200809L
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <inttypes.h>
#include <sys/resource.h>
typedef uint64_t (*kernel)(uint64_t,uint64_t);
#define DECL(p) extern uint64_t p##_Mix(uint64_t,uint64_t); extern uint64_t p##_Sum(uint64_t,uint64_t)
DECL(ubytec_host_ubc); DECL(ubytec_host_ubc_opt); DECL(gcc); DECL(clang); DECL(rust);
static uint64_t now(void) {
    struct timespec t; if(clock_gettime(CLOCK_MONOTONIC,&t)) abort();
    return (uint64_t)t.tv_sec*1000000000+t.tv_nsec;
}
int main(int argc,char **argv) {
    if(argc!=5) return 2;
    uint64_t n=strtoull(argv[2],0,10), reps=strtoull(argv[3],0,10);
    int target=atoi(argv[4]), mode=strcmp(argv[1],"sum")==0;
    if(target<0 || target>=5 || n==0 || reps==0) return 2;
    kernel mix[]={ubytec_host_ubc_Mix,ubytec_host_ubc_opt_Mix,gcc_Mix,clang_Mix,rust_Mix};
    kernel sum[]={ubytec_host_ubc_Sum,ubytec_host_ubc_opt_Sum,gcc_Sum,clang_Sum,rust_Sum};
    unsigned char *data=malloc(mode?n:1); if(!data) return 3;
    uint64_t expected_sum=0;
    if(mode) for(uint64_t i=0;i<n;++i) {data[i]=(unsigned char)(i*17+13); expected_sum+=data[i];}
    int profile=getenv("UBYTEC_NATIVE_PROFILE")!=NULL;
    uint64_t expected_mix=123;
    if(profile && !mode) for(uint64_t i=0;i<n;++i) expected_mix=(expected_mix*33+i)&1048575;
    uint64_t elapsed=0, checksum=0;
    for(uint64_t r=0;r<reps;++r) {
        uint64_t arg=mode?(uint64_t)(uintptr_t)data:123+(profile?0:r), expected=expected_sum;
        if(!mode) {if(profile) expected=expected_mix; else {expected=arg; for(uint64_t i=0;i<n;++i) expected=(expected*33+i)&1048575;}}
        uint64_t start=now(), result=(mode?sum[target]:mix[target])(arg,n);
        elapsed+=now()-start;
        if(result!=expected) {fprintf(stderr,"checksum mismatch target=%d\\n",target);return 4;}
        checksum^=result;
    }
    struct rusage u; if(getrusage(RUSAGE_SELF,&u)) return 5;
    printf("%" PRIu64 " %" PRIu64 " %ld\\n",elapsed,checksum,u.ru_maxrss);
    free(data); return 0;
}
"""

def run(args, timeout=300, env=None):
    p = subprocess.run(list(map(str,args)), capture_output=True, text=True, timeout=timeout, env=env)
    if p.returncode:
        raise RuntimeError(f"{args}: {p.returncode}\\n{p.stdout}\\n{p.stderr}")
    return p.stdout

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def inspect_object(obj, out, name):
    """Static instruction-site census, not dynamic instruction counts."""
    asm=run(["objdump","-d","-Mintel","--no-show-raw-insn",obj])
    (out/(name+".disassembly.txt")).write_text(asm)
    counts={"instruction_sites":0,"push_pop":0,"memory_operand_sites":0,
            "stack_operand_sites":0,"call_sites":0,"branch_sites":0,
            "simd_operand_sites":0}
    functions={}
    current="<unknown>"
    for line in asm.splitlines():
        label=re.match(r"^\s*[0-9a-f]+\s+<([^>]+)>:",line)
        if label:
            current=label.group(1)
            continue
        ins=re.match(r"^\s*[0-9a-f]+:\s+([a-z][a-z0-9]*)\b(.*)$",line)
        if not ins: continue
        mnemonic,args=ins.groups()
        row=functions.setdefault(current,{k:0 for k in counts})
        flags={"instruction_sites":True,
               "push_pop":mnemonic in ("push","pop","pushf","popf","pushfq","popfq"),
               "memory_operand_sites":"[" in args,
               "stack_operand_sites":bool(re.search(r"\[[^\]]*\b(?:rsp|rbp|esp|ebp)\b",args)),
               "call_sites":mnemonic.startswith("call"),
               "branch_sites":mnemonic.startswith("j") or mnemonic.startswith("loop"),
               "simd_operand_sites":bool(re.search(r"\b(?:xmm|ymm|zmm)[0-9]+\b",args))}
        for k,yes in flags.items():
            counts[k]+=int(yes);row[k]+=int(yes)
    print("native-static,"+name+","+",".join(str(v) for v in counts.values()),flush=True)
    return {"scope":"whole object, static sites, including wrappers; memory operands include LEA; labels may be basic blocks",
            "totals":counts,"by_label":functions}

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--output",type=Path,required=True)
    p.add_argument("--samples",type=int,default=15)
    p.add_argument("--warmups",type=int,default=3)
    p.add_argument("--perf",action="store_true")
    a=p.parse_args()
    if a.samples<1 or a.warmups<0: raise ValueError("invalid sample counts")
    out=a.output.resolve(); out.mkdir(parents=True,exist_ok=True)
    compiler=ROOT/"Ubytec/bin/Release/net10.0/Ubytec.dll"
    report={"accepted":False,"commit":run(["git","-C",ROOT,"rev-parse","HEAD"]).strip(),
            "platform":platform.platform(),"cpu":run(["lscpu"]),
            "versions":{x:run([x,"--version"]).splitlines()[0] for x in ["dotnet","gcc","clang","rustc","nasm"]},
            "compiler_sha256":sha(compiler),"builds":{},"cases":[],"profiles":[],"static_code":{}}
    def build(label,args,artifact):
        log=out/(label+".time")
        run(["/usr/bin/time","-f","%e %U %S %M","-o",log,*args])
        wall,user,system,rss=log.read_text().split()
        report["builds"][label]={"command":list(map(str,args)),"wall_seconds":float(wall),
            "cpu_user_seconds":float(user),"cpu_system_seconds":float(system),"peak_rss_kib":int(rss),
            "artifact_bytes":artifact.stat().st_size,"sha256":sha(artifact)}
    def save():
        (out/"report.json").write_text(json.dumps(report,indent=2)+"\n")
    try:
        for name,content in [("kernels.ubc",UBC),("kernels.c",C),("kernels.rs",RUST),("harness.c",HARNESS)]:
            (out/name).write_text(content)
        report["sources"]={name:sha(out/name) for name in ["kernels.ubc","kernels.c","kernels.rs","harness.c"]}
        for name,flags in [("ubc",[]),("ubc_opt",["--stack-transfers","--frame-registers","--loop-reductions","--block-reductions"])]:
            asm=out/(name+".nasm")
            build(name+"_compile",["dotnet",compiler,out/"kernels.ubc","--legacy-source-x64","--library",
                  *flags,"--host-export",f"Mix=ubytec_host_{name}_Mix","--host-export",f"Sum=ubytec_host_{name}_Sum","-o",asm],asm)
            obj=out/(name+".o")
            build(name+"_assemble",["nasm","-f","elf64",asm,"-o",obj],obj)
        for cc in ["gcc","clang"]:
            obj=out/(cc+".o")
            build(cc+"_compile",[cc,"-O3","-march=native","-g",f"-DPREFIX={cc}","-c",out/"kernels.c","-o",obj],obj)
        obj=out/"rust.o"
        build("rust_compile",["rustc","--crate-type=lib","--emit=obj","-C","opt-level=3","-C","target-cpu=native",
              "-C","panic=abort","-C","debuginfo=1",out/"kernels.rs","-o",obj],obj)
        names=["ubc","ubc_opt","gcc","clang","rust"]
        exe=out/"compare"
        build("link",["gcc","-O2","-g","-no-pie",out/"harness.c",*[out/(n+".o") for n in names],"-o",exe],exe)
        (out/"disassembly.txt").write_text(run(["objdump","-d",exe]))
        targets={name:(exe,i) for i,name in enumerate(names)}
        # Link canonical variants separately: their internal symbols may
        # collide with legacy implementations even with distinct exports.
        for name,flags in [("ubcm",[]),("ubcm_tail",["--tail-calls"]),("ubcm_regs",["--scalar-regions"]),("ubcm_frame",["--scalar-frame-registers"]),("ubcm_imm",["--scalar-frame-registers","--scalar-immediates"]),("ubcm_branch",["--scalar-frame-registers","--scalar-immediates","--scalar-branches"]),("ubcm_coalesce",["--scalar-frame-registers","--scalar-immediates","--scalar-branches","--scalar-coalescing"]),("ubcm_bytes",["--scalar-frame-registers","--scalar-immediates","--scalar-branches","--scalar-coalescing","--portable-byte-reductions"]),("ubcm_adaptive_bytes",["--scalar-frame-registers","--scalar-immediates","--scalar-branches","--scalar-coalescing","--portable-adaptive-byte-reductions"])]:
            asm=out/(name+".nasm"); obj=out/(name+".o"); module=out/(name+".ubcm")
            build(name+"_compile",["dotnet",compiler,out/"kernels.ubc","--portable-x64","--library",
                *flags,"--portable-module",module,"--host-export",f"Mix=ubytec_host_{name}_Mix",
                "--host-export",f"Sum=ubytec_host_{name}_Sum","-o",asm],asm)
            run(["dotnet",compiler,"--verify-module",module])
            if name=="ubcm_adaptive_bytes":
                dispatch_sites=asm.read_text().count("; portable-byte-dispatch:")
                report["portable_adaptive_byte_reductions"]=dispatch_sites
                print("native-portable-adaptive-byte-reductions,"+str(dispatch_sites),flush=True)
                if dispatch_sites!=1: raise RuntimeError("expected one adaptive byte reduction dispatch")
            if name=="ubcm_bytes":
                reductions=asm.read_text().count("; portable-byte-reduction:")
                report["portable_byte_reductions"]=reductions
                print("native-portable-byte-reductions,"+str(reductions),flush=True)
                if reductions!=1: raise RuntimeError("expected exactly one canonical byte reduction")
            if name=="ubcm_coalesce":
                coalesced=asm.read_text().count("; scalar-coalesced")
                report["scalar_coalesced_sites"]=coalesced
                print("native-scalar-coalesced,"+str(coalesced),flush=True)
                if coalesced==0:
                    for line in asm.read_text().splitlines():
                        if "scalar-" in line: print("native-scalar-diagnostic,"+line.strip(),flush=True)
                    raise RuntimeError("scalar-coalescing benchmark did not coalesce any accumulator")
            if name=="ubcm_branch":
                branch_sites=asm.read_text().count("; scalar-branch")
                report["scalar_branch_sites"]=branch_sites
                print("native-scalar-branch,"+str(branch_sites),flush=True)
                if branch_sites==0: raise RuntimeError("scalar-branch benchmark did not fuse a predicate")
            if name=="ubcm_imm":
                immediate_sites=asm.read_text().count("; scalar-immediate")
                report["scalar_immediate_sites"]=immediate_sites
                print("native-scalar-immediate,"+str(immediate_sites),flush=True)
                if immediate_sites==0: raise RuntimeError("scalar-immediate benchmark did not select any immediate operands")
            if name=="ubcm_frame":
                frame_sites=asm.read_text().count("; scalar-frame f0 ")
                report["scalar_frame_bindings"]=frame_sites
                print("native-scalar-frame,"+str(frame_sites),flush=True)
                if frame_sites<2: raise RuntimeError("scalar-frame benchmark did not promote both Mix locals")
            if name=="ubcm_regs":
                assembly=asm.read_text()
                sites=assembly.count("; scalar-region ")
                mix_sites=assembly.count("; scalar-region f0 ")
                report["scalar_regions_emitted"]=sites
                report["scalar_mix_regions_emitted"]=mix_sites
                print("native-scalar-regions,"+str(sites)+",mix,"+str(mix_sites),flush=True)
                for line in assembly.splitlines():
                    if any(mark in line for mark in ("; scalar-region ", "; scalar-rejected ", "; scalar-fallback ")):
                        print("native-scalar-diagnostic,"+line.strip(),flush=True)
                if mix_sites==0: raise RuntimeError("scalar-region benchmark emitted no optimized Mix regions")
            build(name+"_assemble",["nasm","-f","elf64",asm,"-o",obj],obj)
            harness=out/(name+"_harness.c")
            source=HARNESS.replace("DECL(ubytec_host_ubc); DECL(ubytec_host_ubc_opt); DECL(gcc); DECL(clang); DECL(rust);",f"DECL(ubytec_host_{name});")
            source=source.replace("target>=5","target>=1")
            source=source.replace("ubytec_host_ubc_Mix,ubytec_host_ubc_opt_Mix,gcc_Mix,clang_Mix,rust_Mix",f"ubytec_host_{name}_Mix")
            source=source.replace("ubytec_host_ubc_Sum,ubytec_host_ubc_opt_Sum,gcc_Sum,clang_Sum,rust_Sum",f"ubytec_host_{name}_Sum")
            harness.write_text(source)
            binary=out/(name+"_compare")
            build(name+"_link",["gcc","-O2","-g","-no-pie",harness,obj,"-o",binary],binary)
            targets[name]=(binary,0); names.append(name)
        print("native-static,backend,instruction_sites,push_pop,memory_operand_sites,stack_operand_sites,call_sites,branch_sites,simd_operand_sites",flush=True)
        for name in names:
            report["static_code"][name]=inspect_object(out/(name+".o"),out,name)
        save()
        for kind,n,reps in [("mix",1000,100),("mix",2000000,4),("sum",4096,100),
                            ("sum",1048576,10),("sum",33554432,2)]:
            case={"kernel":kind,"elements":n,"repetitions":reps,"results":{}}
            samples={name:[] for name in names}
            checksum=None
            for sample in range(a.samples+a.warmups):
                shift=sample%len(names)
                order=list(range(len(names))); order=order[shift:]+order[:shift]
                for i in order:
                    binary,target=targets[names[i]]
                    elapsed,actual,rss=map(int,run([binary,kind,n,reps,target]).split())
                    if checksum is None: checksum=actual
                    if actual!=checksum: raise RuntimeError("cross-backend checksum mismatch")
                    if sample>=a.warmups:
                        samples[names[i]].append({"ns_per_call":elapsed/reps,"process_peak_rss_kib":rss})
            for name,rows in samples.items():
                values=sorted(x["ns_per_call"] for x in rows)
                median=statistics.median(values)
                case["results"][name]={"samples":rows,"median_ns":median,
                    "p95_ns":values[math.ceil(.95*len(values))-1],
                    "elements_per_second":n*1e9/median if median else None,
                    "peak_rss_kib":max(x["process_peak_rss_kib"] for x in rows)}
            case["checksum"]=checksum
            report["cases"].append(case); save()
            print(kind,n,{k:round(v["median_ns"]) for k,v in case["results"].items()},flush=True)
        # Isolate dispatch overhead and the size crossover on the same runner.
        # Avoid multiplying the already expensive scalar-reference workloads.
        dispatch_names=["ubcm_bytes","ubcm_adaptive_bytes","clang","rust"]
        report["byte_dispatch_sweep"]=[]
        for n in (1,16,32,64,128,256,512,1024,2048,8192,16384,65536,262144,524288,1048575,1048576,1048577,2097152):
            reps=max(16,min(20000,1048576//n))
            samples={name:[] for name in dispatch_names}
            checksum=None
            for sample in range(a.samples+a.warmups):
                shift=sample%len(dispatch_names)
                for name in dispatch_names[shift:]+dispatch_names[:shift]:
                    binary,target=targets[name]
                    elapsed,actual,rss=map(int,run([binary,"sum",n,reps,target]).split())
                    if checksum is None: checksum=actual
                    if actual!=checksum: raise RuntimeError("byte dispatch sweep checksum mismatch")
                    if sample>=a.warmups: samples[name].append(elapsed/reps)
            row={"elements":n,"repetitions":reps,"checksum":checksum,
                 "results":{name:{"samples_ns":values,"median_ns":statistics.median(values),
                     "p95_ns":sorted(values)[math.ceil(.95*len(values))-1]}
                     for name,values in samples.items()}}
            report["byte_dispatch_sweep"].append(row)
            print("native-byte-dispatch-sweep,"+str(n)+","+json.dumps(
                {name:round(result["median_ns"],2) for name,result in row["results"].items()},sort_keys=True),flush=True)
        save()
        if a.perf:
            env=dict(os.environ,UBYTEC_NATIVE_PROFILE="1")
            # Long resident batches amortize startup and a single oracle.
            # Counters still cover the whole process, not a PMU-bracketed kernel.
            for name in names:
                binary,target=targets[name]
                for kind,n,reps in [("mix",2000000,100),("sum",1048576,200)]:
                    log=out/(name+"."+kind+".perf-stat")
                    command=["perf","stat","-x",",","-e","cycles,instructions,branches,branch-misses,cache-misses,page-faults",
                             "-o",log,"--",binary,kind,n,reps,target]
                    try:
                        run(command,env=env)
                        raw=log.read_text()
                        counters={}
                        for line in raw.splitlines():
                            fields=line.split(",")
                            if len(fields)>=3 and fields[2] in ("cycles","instructions","branches","branch-misses","cache-misses","page-faults"):
                                try: counters[fields[2]]=float(fields[0])
                                except ValueError: pass
                        row={"backend":name,"kernel":kind,"available":bool(counters),
                             "scope":"whole process; one oracle and resident kernel batch",
                             "counters":counters}
                        if "cycles" in counters and "instructions" in counters and counters["cycles"]>0:
                            row["ipc"]=counters["instructions"]/counters["cycles"]
                        report["profiles"].append(row)
                        print("native-pmu,"+json.dumps(row,sort_keys=True),flush=True)
                    except (RuntimeError,FileNotFoundError) as e:
                        row={"backend":name,"kernel":kind,"available":False,"reason":str(e)}
                        report["profiles"].append(row)
                        print("native-pmu,"+json.dumps(row,sort_keys=True),flush=True)
        report["accepted"]=True
    finally:
        save()

if __name__=="__main__":
    main()
