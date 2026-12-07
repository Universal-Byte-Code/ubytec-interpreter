"""Research oracle for exact collective causal coverage. No runtime dependency.
Run: python3 benchmarks/performance/collective_coverage_research.py
All coordinates are finite unsigned 64-bit; Python integers are the arithmetic oracle.
"""
import math
import random
import statistics
import time

MAX = (1 << 64) - 1


def intersect(a, b):
    """Inclusive occupied first/last coordinates and a positive step."""
    x, y, s = a
    u, v, t = b
    lo, hi = max(x, u), min(y, v)
    if lo > hi:
        return None
    if x == y:
        return a if (x-u) % t == 0 else None
    if u == v:
        return b if (u-x) % s == 0 else None
    g = math.gcd(s, t)
    if (u-x) % g:
        return None
    q = t // g
    k = ((u-x)//g * pow(s//g, -1, q)) % q if q > 1 else 0
    period = s*q
    z = (x+s*k) % period
    first = z + ((lo-z+period-1)//period)*period
    if first > hi:
        return None
    last = first + (hi-first)//period*period
    return first, last, period if last != first else 1


def count(p):
    return (p[1]-p[0])//p[2]+1


def covered(target, groups, budget=4096):
    """Groups contain disjoint runs from one component, already filtered
    by counter >= target counter. True proves coverage; False disproves;
    None means a proof was abandoned. Never delete on None.
    Work counts intersection attempts, not CPU instructions.
    """
    hits = []
    work = 0
    for group in groups:
        h = []
        for p in group:
            work += 1
            if work > budget:
                return None, work
            q = intersect(target, p)
            if q:
                if count(q) == count(target):
                    return True, work
                h.append(q)
        if h:
            hits.append(h)
    if sum(count(p) for g in hits for p in g) < count(target):
        return False, work

    def rec(p, start):
        nonlocal work
        total = 0
        for j in range(start, len(hits)):
            for q in hits[j]:
                work += 1
                if work > budget:
                    raise OverflowError
                r = intersect(p, q)
                if r:
                    total += count(r)-rec(r, j+1)
        return total

    try:
        return rec(target, 0) == count(target), work
    except OverflowError:
        return None, work


def mk(step, res, q0, q1):
    return res+step*q0, res+step*q1, step


def points(p):
    return set(range(p[0], p[1]+1, p[2]))


def main():
    rng = random.Random(243)
    stats = {"true": 0, "false": 0, "unknown": 0}
    for _ in range(10000):
        s = rng.randint(1, 12)
        target = mk(s, rng.randrange(s), rng.randrange(10), rng.randrange(10, 40))
        groups = []
        for j in range(rng.randint(1, 8)):
            t = rng.randint(1, 12)
            r = rng.randrange(t)
            stops = sorted(rng.sample(range(45), 2*rng.randint(1, 4)))
            groups.append([mk(t, r, a, b) for a, b in zip(stops[::2], stops[1::2])])
        truth = points(target) <= set().union(*(points(p) for g in groups for p in g))
        got, _ = covered(target, groups)
        assert got is None or got == truth
        stats["unknown" if got is None else str(got).lower()] += 1
    print("Random coverage:", stats)

    rng = random.Random(244)
    for _ in range(10000):
        base = rng.choice([0, MAX-2000, rng.randrange(MAX-2000)])
        s, t = rng.randint(1, 63), rng.randint(1, 63)
        a = mk(s, base+rng.randrange(s), 0, rng.randrange(20))
        b = mk(t, base+rng.randrange(t), 0, rng.randrange(20))
        q = intersect(a, b)
        assert (points(q) if q else set()) == points(a) & points(b)

    for _ in range(1000):
        s, r = rng.randint(1, 12), 0
        r = rng.randrange(s)
        n, k = rng.randint(15, 100), rng.randint(2, 7)
        target = mk(s, r, 0, n-1)
        groups = [[(r+s*j, r+s*(j+(n-1-j)//k*k), s*k)] for j in range(k)]
        groups.append([mk(s, r, 0, n//2)])
        assert covered(target, groups)[0] is True
        j = (n-1) % k
        a, b, d = groups[j][0]
        groups[j] = [(a, b-d, d)]
        assert covered(target, groups)[0] is False

    a, b = (0, MAX-58, MAX-58), (0, MAX-82, MAX-82)
    assert intersect(a, b) == (0, 0, 1)
    assert math.lcm(a[2], b[2]).bit_length() == 128
    assert covered((0, 10, 1), [[(0, 10, 1)]], budget=0)[0] is None
    cases = {
        "parity": ((0, MAX, 1), [[(0, MAX-1, 2)], [(1, MAX, 2)]]),
        "one missing": ((0, MAX, 1), [[(0, MAX-1, 2)], [(1, MAX-2, 2)]]),
        "mod2 or mod3": ((0, MAX, 1), [[(0, MAX-1, 2)], [(0, MAX-MAX%3, 3)]]),
        "eight classes": ((0, MAX, 1), [[(i, MAX-(MAX-i)%8, 8)] for i in range(8)]),
        "large lcm": ((0, MAX, 1), [[a], [b]]),
    }
    print("10,000 CRT cases and 2,000 constructed covers/holes passed.")
    for name, (target, groups) in cases.items():
        samples = []
        for _ in range(7):
            start = time.perf_counter_ns()
            for _ in range(2000):
                result = covered(target, groups)
            samples.append((time.perf_counter_ns()-start)/2000)
        print(name, result, round(statistics.median(samples)/1000, 3), "us")


if __name__ == "__main__":
    main()
