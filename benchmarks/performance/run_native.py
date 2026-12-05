#!/usr/bin/env python3
"""Same-work native kernels, compilation costs, and optional Linux perf profiling."""
import argparse
import hashlib
import json
import math
import os
import platform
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
        x = @seed
        while @i < @count
            x = (@x * 33 + @i) & 1048575
            ++i
        end
        return @x
    }
    func Sum(t_uint64 data,t_uint64 count) -> t_uint64
    {
        local
        {
            t_uint64 i 0
            t_uint64 sum 0
        }
        while @i < @count
            load sum
            load data
            load i
            add
            load t_byte
            add
            store sum
            ++i
        end
        return @sum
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
    uint64_t elapsed=0, checksum=0;
    for(uint64_t r=0;r<reps;++r) {
        uint64_t arg=mode?(uint64_t)(uintptr_t)data:123+r, expected=expected_sum;
        if(!mode) {expected=arg; for(uint64_t i=0;i<n;++i) expected=(expected*33+i)&1048575;}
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

def run(args, timeout=300):
    p = subprocess.run(list(map(str,args)), capture_output=True, text=True, timeout=timeout)
    if p.returncode:
        raise RuntimeError(f"{args}: {p.returncode}\\n{p.stdout}\\n{p.stderr}")
    return p.stdout

def sha(path):
    return hashlib.sha256(path.read_bytes()).hexdigest()

def main():
    p=argparse.ArgumentParser(description=__doc__)
    p.add_argument("--output",type=Path,required=True)
    p.add_argument("--samples",type=int,default=15)
    p.add_argument("--warmups",type=int,default=3)
    p.add_argument("--perf",action="store_true")
    a=p.parse_args()
    if a.samples<1 or a.warmups<0: raise ValueError("invalid sample counts")
    out=a.output.resolve(); out.mkdir(parents=True,exist_ok=True)
    compiler=ROOT/"Ubytec/bin/Release/net9.0/Ubytec.dll"
    report={"accepted":False,"commit":run(["git","-C",ROOT,"rev-parse","HEAD"]).strip(),
            "platform":platform.platform(),"cpu":run(["lscpu"]),
            "versions":{x:run([x,"--version"]).splitlines()[0] for x in ["dotnet","gcc","clang","rustc","nasm"]},
            "compiler_sha256":sha(compiler),"builds":{},"cases":[],"profiles":[]}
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
        for kind,n,reps in [("mix",1000,100),("mix",2000000,4),("sum",4096,100),
                            ("sum",1048576,10),("sum",33554432,2)]:
            case={"kernel":kind,"elements":n,"repetitions":reps,"results":{}}
            samples={name:[] for name in names}
            checksum=None
            for sample in range(a.samples+a.warmups):
                order=list(range(5)); order=order[sample%5:]+order[:sample%5]
                for i in order:
                    elapsed,actual,rss=map(int,run([exe,kind,n,reps,i]).split())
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
        if a.perf:
            for i,name in enumerate(names):
                for command in [
                    ["perf","stat","-x",",","-e","cycles,instructions,branches,branch-misses,cache-misses,page-faults",
                     "-o",out/(name+".perf-stat"),"--",exe,"mix",2000000,50,i],
                    ["perf","record","-g","-o",out/(name+".perf-data"),"--",exe,"mix",2000000,50,i]]:
                    try:
                        run(command)
                        report["profiles"].append({"backend":name,"operation":command[1],"available":True,
                            "scope":"whole harness, including oracle, not timed kernel alone"})
                    except (RuntimeError,FileNotFoundError) as e:
                        report["profiles"].append({"backend":name,"operation":command[1],"available":False,"reason":str(e)})
        report["accepted"]=True
    finally:
        save()

if __name__=="__main__":
    main()
