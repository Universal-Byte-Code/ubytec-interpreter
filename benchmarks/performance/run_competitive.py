#!/usr/bin/env python3
"""Same-runner external baselines for the R6c value recurrence.

No causal history, admission, fuel checks or durable publication in external
kernels. Timing is resident batched kernel calls, not process startup.
Peak RSS is whole-process high-water, not live guest memory.
"""
import argparse
import json
import math
import os
import platform
import statistics
import subprocess
from pathlib import Path

MASK = (1 << 64) - 1
C = r'''
#include <stdint.h>
#define NOINLINE __attribute__((noinline))
typedef struct { uint64_t a,b,c,d; } Aff;
static inline Aff compose(Aff p, Aff q) {
    return (Aff){p.a*q.a,p.a*q.b+p.b,p.a*q.c+p.b*q.d+p.c,p.d+q.d};
}
static inline uint64_t result(uint64_t x,uint64_t y) { return x ^ ((y<<1)|(y>>63)); }
static NOINLINE uint64_t pair_loop(uint64_t x,uint64_t n) {
    uint64_t y=17;
    for(uint64_t i=0;i<n;++i){x=33*x+y;++y;}
    return result(x,y);
}
static NOINLINE uint64_t pair_power(uint64_t x,uint64_t n) {
    Aff p={33,1,0,1}, q={1,0,0,0};
    while(n){if(n&1)q=compose(p,q);p=compose(p,p);n>>=1;}
    return result(q.a*x+q.b*17+q.c,17+q.d);
}
static NOINLINE uint64_t mix(uint64_t x,uint64_t n) {
    for(uint64_t i=0;i<n;++i)x=(33*x+i)&1048575;
    return x;
}
static NOINLINE uint64_t gcd_program(uint64_t n) {
    uint64_t checksum=123;
    for(uint64_t i=0;i<n;++i){
        uint64_t a=123+(i*17)%997,b=101+(i*29)%991;
        while(b){uint64_t r=a%b;a=b;b=r;}
        checksum=(checksum*33+a)&1048575;
    }
    return checksum;
}

static NOINLINE uint64_t general_program(uint64_t n,uint64_t mode) {
    uint64_t checksum=123;
    if(mode==4) {
        for(uint64_t i=0;i<n;++i) {
            uint64_t seed=123+i*31,packed=0,place=1;
            for(uint64_t j=0;j<8;++j){seed=(seed*17+13)&255;packed+=(seed/16)*place;place*=16;}
            for(uint64_t pass=0;pass<7;++pass) {
                place=1;
                for(uint64_t j=0;j<7-pass;++j) {
                    uint64_t a=(packed/place)%16,b=(packed/(place*16))%16;
                    if(a>b)packed+=(a-b)*place*15;
                    place*=16;
                }
            }
            checksum=(checksum*33+packed)&1048575;
        }
    } else if(mode==5) {
        for(uint64_t i=0;i<n;++i)for(uint64_t j=0;j<n;++j) {
            uint64_t sum=0;
            for(uint64_t k=0;k<n;++k)sum+=((i*17+k*13+3)%31)*((k*7+j*11+5)%29);
            checksum=(checksum*33+sum)&1048575;
        }
    } else {
        for(int64_t i=0;i<(int64_t)n;++i)for(int64_t j=0;j<(int64_t)n;++j) {
            int64_t cx=j*768/(int64_t)n-512,cy=i*512/(int64_t)n-256,x=0,y=0;
            uint64_t steps=0;
            while(steps<16 && x*x+y*y<=262144) {
                int64_t next=(x*x-y*y)/256+cx;
                y=2*x*y/256+cy;x=next;++steps;
            }
            checksum=(checksum*33+steps)&1048575;
        }
    }
    return checksum;
}
uint64_t batch(uint64_t n,uint64_t reps,uint64_t mode) {
    if(mode>=4)return general_program(n,mode);
    if(mode==3)return gcd_program(n);
    uint64_t check=0;
    for(uint64_t i=0;i<reps;++i){
        uint64_t x=UINT64_MAX-i;
        check ^= mode==0?pair_loop(x,n):mode==1?pair_power(x,n):mix(x,n);
    }
    return check;
}
'''
RUST = r'''
#![no_std]
#[inline(never)]
fn pair_loop(mut x:u64,n:u64)->u64 {
    let mut y=17u64;
    for _ in 0..n {x=x.wrapping_mul(33).wrapping_add(y);y=y.wrapping_add(1);}
    x ^ y.rotate_left(1)
}
#[derive(Clone,Copy)]
struct Aff {a:u64,b:u64,c:u64,d:u64}
fn compose(p:Aff,q:Aff)->Aff {
    Aff{a:p.a.wrapping_mul(q.a),
        b:p.a.wrapping_mul(q.b).wrapping_add(p.b),
        c:p.a.wrapping_mul(q.c).wrapping_add(p.b.wrapping_mul(q.d)).wrapping_add(p.c),
        d:p.d.wrapping_add(q.d)}
}
#[inline(never)]
fn pair_power(x:u64,mut n:u64)->u64 {
    let mut p=Aff{a:33,b:1,c:0,d:1};
    let mut q=Aff{a:1,b:0,c:0,d:0};
    while n!=0 {if n&1!=0 {q=compose(p,q);}p=compose(p,p);n>>=1;}
    q.a.wrapping_mul(x).wrapping_add(q.b.wrapping_mul(17)).wrapping_add(q.c)
        ^ 17u64.wrapping_add(q.d).rotate_left(1)
}
#[inline(never)]
fn mix(mut x:u64,n:u64)->u64 {
    for i in 0..n {x=x.wrapping_mul(33).wrapping_add(i)&1048575;}
    x
}
#[inline(never)]
fn gcd_program(n:u64)->u64 {
    let mut checksum=123u64;
    for i in 0..n {
        let (mut a,mut b)=(123+(i*17)%997,101+(i*29)%991);
        while b!=0 {let r=a%b;a=b;b=r;}
        checksum=(checksum*33+a)&1048575;
    }
    checksum
}

#[inline(never)]
fn general_program(n:u64,mode:u64)->u64 {
    let mut checksum=123u64;
    if mode==4 {
        for i in 0..n {
            let (mut seed,mut packed,mut place)=(123+i*31,0u64,1u64);
            for _ in 0..8 {seed=(seed*17+13)&255;packed+=(seed/16)*place;place*=16;}
            for pass in 0..7 {
                place=1;
                for _ in 0..7-pass {
                    let a=(packed/place)%16;let b=(packed/(place*16))%16;
                    if a>b {packed+=(a-b)*place*15;}
                    place*=16;
                }
            }
            checksum=(checksum*33+packed)&1048575;
        }
    } else if mode==5 {
        for i in 0..n {for j in 0..n {
            let mut sum=0;
            for k in 0..n {sum+=((i*17+k*13+3)%31)*((k*7+j*11+5)%29);}
            checksum=(checksum*33+sum)&1048575;
        }}
    } else {
        let n=n as i64;
        for i in 0..n {for j in 0..n {
            let (cx,cy)=(j*768/n-512,i*512/n-256);
            let (mut x,mut y,mut steps)=(0i64,0i64,0u64);
            while steps<16 && x*x+y*y<=262144 {
                (x,y)=((x*x-y*y)/256+cx,2*x*y/256+cy);steps+=1;
            }
            checksum=(checksum*33+steps)&1048575;
        }}
    }
    checksum
}
#[no_mangle]
pub extern "C" fn batch(n:u64,reps:u64,mode:u64)->u64 {
    if mode>=4 {return general_program(n,mode);}
    if mode==3 {return gcd_program(n);}
    let mut check=0;
    for i in 0..reps {
        let x=u64::MAX-i;
        check ^= match mode {0=>pair_loop(x,n),1=>pair_power(x,n),_=>mix(x,n)};
    }
    check
}
'''
HARNESS = r'''
#define _POSIX_C_SOURCE 200809L
#include <stdint.h>
#include <inttypes.h>
#include <stdlib.h>
#include <stdio.h>
#include <time.h>
extern uint64_t batch(uint64_t,uint64_t,uint64_t);
static uint64_t now(void){
    struct timespec t;
    if(clock_gettime(CLOCK_MONOTONIC,&t))abort();
    return (uint64_t)t.tv_sec*1000000000+t.tv_nsec;
}
int main(int argc,char **argv){
    if(argc!=5)return 2;
    uint64_t n=strtoull(argv[1],0,10),r=strtoull(argv[2],0,10),m=strtoull(argv[3],0,10);
    int samples=atoi(argv[4]);
    volatile uint64_t sink=0;
    for(int i=0;i<5;++i)sink=batch(n,r,m);
    for(int i=0;i<samples;++i){
        uint64_t start=now(),v=batch(n,r,m),elapsed=now()-start;
        printf("%" PRIu64 " %" PRIu64 "\n",elapsed,v);
        sink=v;
    }
    (void)sink;
    return 0;
}
'''
CS = r'''
using System;
using System.Diagnostics;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Globalization;
class Program
{
    readonly record struct Aff(ulong A,ulong B,ulong C,ulong D);
    static Aff Compose(Aff p,Aff q) => unchecked(new Aff(
        p.A*q.A,p.A*q.B+p.B,p.A*q.C+p.B*q.D+p.C,p.D+q.D));
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong Loop(ulong x,ulong n) {
        unchecked { ulong y=17;
        for(ulong i=0;i<n;++i){x=33*x+y;++y;}
        return x ^ BitOperations.RotateLeft(y,1); }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong Power(ulong x,ulong n) {
        unchecked { Aff p=new(33,1,0,1),q=new(1,0,0,0);
        while(n!=0){if((n&1)!=0)q=Compose(p,q);p=Compose(p,p);n>>=1;}
        return (q.A*x+q.B*17+q.C) ^ BitOperations.RotateLeft(17+q.D,1); }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong Mix(ulong x,ulong n) {
        unchecked { for(ulong i=0;i<n;++i)x=(33*x+i)&1048575;return x; }
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong GcdProgram(ulong n) {
        ulong checksum=123;
        for(ulong i=0;i<n;++i){
            ulong a=123+(i*17)%997,b=101+(i*29)%991;
            while(b!=0){ulong r=a%b;a=b;b=r;}
            checksum=(checksum*33+a)&1048575;
        }
        return checksum;
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong GeneralProgram(ulong n,ulong mode) {
        ulong checksum=123;
        if(mode==4) {
            for(ulong i=0;i<n;++i) {
                ulong seed=123+i*31,packed=0,place=1;
                for(int j=0;j<8;++j){seed=(seed*17+13)&255;packed+=(seed/16)*place;place*=16;}
                for(int pass=0;pass<7;++pass) {
                    place=1;
                    for(int j=0;j<7-pass;++j) {
                        ulong a=(packed/place)%16,b=(packed/(place*16))%16;
                        if(a>b)packed+=(a-b)*place*15;
                        place*=16;
                    }
                }
                checksum=(checksum*33+packed)&1048575;
            }
        } else if(mode==5) {
            for(ulong i=0;i<n;++i)for(ulong j=0;j<n;++j) {
                ulong sum=0;
                for(ulong k=0;k<n;++k)sum+=((i*17+k*13+3)%31)*((k*7+j*11+5)%29);
                checksum=(checksum*33+sum)&1048575;
            }
        } else {
            for(long i=0;i<(long)n;++i)for(long j=0;j<(long)n;++j) {
                long cx=j*768/(long)n-512,cy=i*512/(long)n-256,x=0,y=0;
                ulong steps=0;
                while(steps<16 && x*x+y*y<=262144) {
                    (x,y)=((x*x-y*y)/256+cx,2*x*y/256+cy);++steps;
                }
                checksum=(checksum*33+steps)&1048575;
            }
        }
        return checksum;
    }
    [MethodImpl(MethodImplOptions.NoInlining)]
    static ulong Batch(ulong n,ulong reps,ulong mode) {
        if(mode>=4)return GeneralProgram(n,mode);
        if(mode==3)return GcdProgram(n);
        ulong check=0;
        for(ulong i=0;i<reps;++i){
            ulong x=ulong.MaxValue-i;
            check ^= mode==0?Loop(x,n):mode==1?Power(x,n):Mix(x,n);
        }
        return check;
    }
    static void Main(string[] args) {
        ulong n=ulong.Parse(args[0]),r=ulong.Parse(args[1]),m=ulong.Parse(args[2]);
        int samples=int.Parse(args[3]); ulong sink=0;
        for(int i=0;i<5;++i)sink=Batch(n,r,m);
        for(int i=0;i<samples;++i){
            long start=Stopwatch.GetTimestamp();ulong v=Batch(n,r,m);
            double ns=(Stopwatch.GetTimestamp()-start)*1e9/Stopwatch.Frequency;
            Console.WriteLine(ns.ToString("F0",CultureInfo.InvariantCulture)+" "+v.ToString(CultureInfo.InvariantCulture));
            sink=v;
        }
        GC.KeepAlive(sink);
    }
}
'''
NODE = r'''
const fs = require("node:fs");
(async () => {
    const [path,n,r,m,s] = process.argv.slice(2);
    const {instance} = await WebAssembly.instantiate(fs.readFileSync(path));
    const args = [BigInt(n),BigInt(r),BigInt(m)];
    let sink=0n;
    for(let i=0;i<5;i++)sink=instance.exports.batch(...args);
    for(let i=0;i<Number(s);i++){
        const start=process.hrtime.bigint(),v=instance.exports.batch(...args);
        const elapsed=process.hrtime.bigint()-start;
        console.log(elapsed.toString()+" "+BigInt.asUintN(64,v).toString());
        sink=v;
    }
})().catch(e=>{console.error(e);process.exit(1);});
'''
CSPROJ = '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><OutputType>Exe</OutputType><TargetFramework>net10.0</TargetFramework><Optimize>true</Optimize></PropertyGroup></Project>'

def run(args, env=None):
    p = subprocess.run([str(x) for x in args], capture_output=True, text=True,
                       timeout=300, env=env)
    if p.returncode:
        raise RuntimeError(f"{args}: {p.returncode}\n{p.stdout}\n{p.stderr}")
    return p.stdout

def expected(n, reps, mode):
    # Independent iterative coefficient oracle, outside measured time.
    if mode >= 4:
        checksum=123
        def add(value):
            nonlocal checksum
            checksum=(checksum*33+value)&1048575
        if mode == 4:
            for i in range(n):
                seed=123+i*31
                digits=[]
                for _ in range(8):
                    seed=(seed*17+13)&255
                    digits.append(seed//16)
                add(sum(v << (4*j) for j,v in enumerate(sorted(digits))))
        elif mode == 5:
            for i in range(n):
                for j in range(n):
                    add(sum(((i*17+k*13+3)%31)*((k*7+j*11+5)%29) for k in range(n)))
        else:
            def div256(v):
                return v//256 if v>=0 else -((-v)//256)
            for i in range(n):
                for j in range(n):
                    cx,cy=j*768//n-512,i*512//n-256
                    x=y=steps=0
                    while steps<16 and x*x+y*y<=262144:
                        x,y=div256(x*x-y*y)+cx,div256(2*x*y)+cy
                        steps+=1
                    add(steps)
        return checksum
    if mode == 3:
        checksum=123
        for i in range(n):
            checksum=(checksum*33+math.gcd(123+i*17%997,101+i*29%991))&1048575
        return checksum
    a,c,y=1,0,17
    if mode == 2:
        for i in range(n):
            a,c=(33*a)&1048575,(33*c+i)&1048575
        modulus=1048575
    else:
        for _ in range(n):
            a,c,y=(33*a)&MASK,(33*c+y)&MASK,(y+1)&MASK
        modulus=MASK
    check=0
    for i in range(reps):
        x=(a*(MASK-i)+c)&modulus
        check ^= x if mode == 2 else x ^ (((y<<1)|(y>>63))&MASK)
    return check

def percentile(values, p):
    return values[math.ceil(len(values)*p)-1]

def main():
    parser=argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--output",type=Path,required=True)
    parser.add_argument("--samples",type=int,default=21)
    args=parser.parse_args()
    if args.samples < 5: raise ValueError("need at least five samples")
    out=args.output.resolve();out.mkdir(parents=True,exist_ok=True)
    for name,src in [("kernel.c",C),("kernel.rs",RUST),("harness.c",HARNESS),
                     ("Program.cs",CS),("bench.csproj",CSPROJ),("wasm.cjs",NODE)]:
        (out/name).write_text(src)
    commands={}
    for cc in ["gcc","clang"]:
        exe=out/cc
        run([cc,"-O3","-march=native",out/"kernel.c",out/"harness.c","-o",exe])
        commands[cc]=[exe]
    obj=out/"rust.o"
    run(["rustc","--edition=2021","--crate-type=lib","--emit=obj","-C","opt-level=3",
         "-C","target-cpu=native","-C","panic=abort",out/"kernel.rs","-o",obj])
    run(["gcc","-O3",out/"harness.c",obj,"-o",out/"rust"])
    commands["rust"]=[out/"rust"]
    wasm=out/"kernel.wasm"
    run(["clang","--target=wasm32","-O3","-nostdlib","-Wl,--no-entry",
         "-Wl,--export=batch",out/"kernel.c","-o",wasm])
    commands["wasm-v8"]=["node",out/"wasm.cjs",wasm]
    run(["dotnet","build",out/"bench.csproj","-c","Release","--nologo"])
    commands["dotnet-jit"]=["dotnet",out/"bin/Release/net10.0/bench.dll"]
    env=dict(os.environ,DOTNET_TieredCompilation="0")
    report={"revision":run(["git","rev-parse","HEAD"]).strip(),
            "cpu":run(["lscpu"]),"platform":platform.platform(),
            "versions":{x:run([x,"--version"]).splitlines()[0] for x in
                        ["gcc","clang","rustc","node","dotnet"]},
            "dotnet_tiered_compilation":False,
            "samples":args.samples,"warmups":5,
            "scope":"resident external value kernels and finite scalar programs; no causal history",
            "rss_scope":"whole-process peak RSS incl runtime/startup, KiB; not guest live memory",
            "results":[]}
    cases=[(mode,turns//8,turns) for turns in [128,1024,10000,100000,999992] for mode in [0,1]]
    cases += [(2,n,None) for n in [1000,2000000]]
    cases += [(3,n,None) for n in [128,512]]
    cases += [(4,n,None) for n in [16,64]]
    cases += [(5,n,None) for n in [4,8]]
    cases += [(6,n,None) for n in [8,16]]
    print("competitive,backend,kernel,iterations,ubc_equivalent_turns,reps,p50_ns,p95_ns,p99_ns,peak_rss_kib",flush=True)
    for case,(mode,n,turns) in enumerate(cases):
        # GCD is one finite program per sample; no repeated constant call hoisting.
        reps=1 if mode>=3 else 4096 if mode==1 else min(8192,max(4,2000000//n))
        oracle=expected(n,reps,mode)
        order=list(commands)
        order=order[case%len(order):]+order[:case%len(order)]
        for backend in order:
            rssfile=out/"rss.tmp"
            raw=run(["/usr/bin/time","-f","%M","-o",rssfile,
                     *commands[backend],n,reps,mode,args.samples],env)
            rows=[tuple(map(int,line.split())) for line in raw.splitlines() if line.strip()]
            if len(rows)!=args.samples or any(v!=oracle for _,v in rows):
                raise RuntimeError(f"oracle mismatch: {backend}/{mode}/{n}: {rows[:2]} != {oracle}")
            ns=sorted(t/reps for t,_ in rows)
            row={"backend":backend,"kernel":["pair-loop","pair-power","mix","gcd-program","packed-sort","matrix-generated","mandelbrot-fixed"][mode],
                 "iterations":n,"ubc_equivalent_turns":turns,"reps":reps,
                 "p50_ns":statistics.median(ns),"p95_ns":percentile(ns,.95),
                 "p99_ns":percentile(ns,.99),"peak_rss_kib":int(rssfile.read_text().strip()),
                 "samples_ns":ns,"checksum":str(oracle)}
            report["results"].append(row)
            (out/"report.json").write_text(json.dumps(report,indent=2)+"\n")
            print("competitive,"+",".join(str(row[k]) for k in
                ["backend","kernel","iterations","ubc_equivalent_turns","reps",
                 "p50_ns","p95_ns","p99_ns","peak_rss_kib"]),flush=True)

if __name__=="__main__":
    main()
