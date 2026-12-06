# Research: tropical causal frontiers and finite congruence coverage

Status: research only; no runtime or wire change. Baseline 123af3c2 (composite symbolic frontiers). Companion executable arithmetic oracle: [collective_coverage_research.py](collective_coverage_research.py).

## Mathematical model

A frontier is a map C: {0,...,2^64-1} -> N with implicit zero; admission, session, counter overflow and confidentiality remain existing runtime concerns. The order and join are pointwise <= and max. A component is a finite collection of disjoint constant runs on a fixed lattice d = r+s*q. Composite evaluation is a maximum, not a sum.

For each fixed dimension d, an authenticated event DAG obeys C_e(d) = max_{p -> e} C_p(d) + [emitter(e)=d], with zero for empty predecessor sets. Induction on the DAG gives a longest-path weight with weights 0 or 1. This is a max-plus recurrence, not a claim that arbitrary programs are fixed max-plus linear systems. A fixed graph with repeated, invariant dependencies can sometimes admit a max-plus transfer operator; dynamic event creation, choice, protection and topology changes invalidate automatic application of matrix cyclicity. Physical journal ordinal is not a causal time coordinate. Do not extrapolate future events from fitted rows.

Classical tropical polynomials are envelopes of affine functions. Our restricted components may be zero off their finite congruence domain and need not be convex. Presburger-definable supports (constant moduli, affine bounds) and exact modular arithmetic are therefore as important as tropical geometry. The full tropical double-description method addresses a different problem, general tropical polyhedral extremality; do not import it into the small fixed-component hot path.

## Collective domination theorem

For a target component A, consider one of its nonzero runs with counter c and occupied finite progression P. For each other component B_j, keep only runs whose counters are >= c. Each such run defines a finite progression Q. Let H_j = P intersect union(Q of B_j). Then A <= max_j B_j if and only if, for every target run, |union_j H_j| = |P|.

Proof: at each d in P, the max reaches c iff at least one eligible run contains d. Each H_j is contained in P, so equal finite cardinality is equivalent to coverage. Zero outside the target needs no proof. Runs inside one component are disjoint, including their occupied points. Inclusion-exclusion can recurse over distinct components and one run per component. Prune empty intersections. Check full containment and sum of singleton coverage counts first (upper bound). Every successful deletion preserves the pointwise maximum. Delete sequentially and recompute against remaining components; deleting all individually redundant components simultaneously is unsound.

## Exact intersection

A progression has first occupied coordinate a, last occupied coordinate b, stride s>0; intersection of two such progressions first clips to [max(a,c),min(b,d)]. General CRT is compatible iff gcd(s,t) divides the residue difference, then solves a+s*k = c mod t. The period is lcm(s,t). Intersect with the finite bounds. Singleton intervals must be treated as single points, not as unbounded congruences.

Use unsigned 128-bit for the product of two 64-bit strides, signed 128-bit for residue differences, and modular multiplication without signed overflow. If the intersection period exceeds the remaining extent, there is at most one occupied point; collapse immediately to a singleton with step 1. This avoids accumulating enormous LCMs across many intersections. Counts can be 2^64; intermediate signed inclusion-exclusion sums require more than 64 bits. For bounded work <=4096, Int128 suffices (sum absolute magnitude <=4096*2^64). Never use floating point for coverage.

## Cost policy

The current eight-component representation permits up to seven covering components for an admitted state. A single cell with one active run per component has at most 2^7-1 nonempty subset candidates; provisional joins may have up to sixteen components, so do not generalize this bound to them. Multiple disjoint runs increase work. Use an explicit proof budget, returning unknown on exhaustion. A faster later variant may partition target-coordinate intervals at projected run boundaries and count active congruence classes per cell, sharing CRT residues and inverses. Compare both variants on identical workloads.

Start with proof only near ComponentBudget overflow, or at batch publication, not every hot join. Evaluate before radix fallback, but retain all components if proof is incomplete. Do not assume failure to prove means non-dominance. Prioritize a count upper bound, pairwise fast paths, and no new allocations for simple chains. Instrument attempts, proven removals, unknowns, CRT intersections, allocation, and elapsed time. Use deterministic sequential deletion order (stable component order); no promise of globally minimum component count.

## Experimental results

Independent Python arithmetic oracle (not C# throughput): 10,000 randomized coverage tests: 161 covered, 9,839 not covered, zero unknown; 10,000 randomized intersections including near the unsigned endpoint; 1,000 constructed overlapping covers and 1,000 corresponding one-hole tests. All matched exhaustive oracle or constructed truth. Full domain parity requires 5 intersection attempts, one-hole parity rejects after 2, eight disjoint residue classes requires 44. Large coprime strides with 128-bit LCM intersect in a singleton. Median local Python timing was about 5.8 us for parity and 24.2 us for eight classes; timings are environment-specific and not a Ubytec performance claim.

## Research roadmap and acceptance

1. Port CRT finite progression intersection to checked C# arithmetic; adversarial uint64 endpoints, incompatible congruences, non-coprime periods, singleton and overflowing LCM tests.
2. Implement bounded collective coverage only when near component-budget fallback. Differential tests against radix, exact counters across overlapping runs, sequential removal and no loss on exhausted budget. Benchmark collective coverage separately, then mixed genuine concurrent branches; existing isolated fan benchmark uses an older dominated state, not independent branches.
3. Compare boundary-sweep coverage with recursive inclusion-exclusion, and enable only if measured net gains justify the proof. Report retained states, conversion counts, memory and seven-sample medians at larger scales.
4. Only then evaluate a persistent multi-lattice row encoding. Existing authentication, versioning, strict canonical bounds and compatibility must remain intact. Do not force sparse huge states through a potentially enormous radix expansion merely to demonstrate compression.
5. Study periodic max-plus transfer on explicitly invariant admitted subgraphs, verifying every inferred model against original rows. A detected pattern is not proof of future execution; no execution skipping or causal event deletion.

## References

- Baccelli, Cohen, Olsder, Quadrat (1992), Synchronization and Linearity: https://repository.tudelft.nl/record/uuid%3A1add64d4-0dfc-4b5d-9db0-2d4be33dfeb3
- De Schutter et al. (2020), Analysis and control of max-plus linear discrete-event systems: https://doi.org/10.1007/s10626-019-00294-w
- Allamigeon, Gaubert, Goubault (2010), The Tropical Double Description Method: https://doi.org/10.4230/LIPIcs.STACS.2010.2443
- Woods (2015), Presburger arithmetic, rational generating functions, and quasi-polynomials: https://doi.org/10.1017/jsl.2015.4
- Barvinok, Woods, Short rational generating functions for lattice point problems: https://arxiv.org/abs/math/0211146
- UC Berkeley EECS 70, modular arithmetic, generalized CRT: https://www.sp18.eecs70.org/static/notes/n6.html
- Merlet, Nowak, Sergeev, Weak CSR expansions and transience bounds in max-plus algebra: https://arxiv.org/abs/1310.2475

Validation note: baseline performance workflow passed all 101 focused causal tests and both benchmark jobs. The separate full .NET workflow 46993848852 failed on Linux and Windows in native/self-hosted and confidential execution tests; root cause not diagnosed by this research. Do not equate focused correctness with full PR readiness.

## P0 implementation

Finite CRT intersection is now implemented with UInt128 products, Int128 extended Euclid and canonical singleton collapse. Collective proof filters runs by counter and counts a union of disjoint-within-component progression groups using recursive inclusion-exclusion. It runs only when pairwise fusion would exceed the eight-component policy; one shared 4096-step budget across candidate removals, sequential deletion, Unknown preserves exact radix fallback. Tests exercise full-domain parity, holes, insufficient counters, large LCM, randomized CRT and coverage, and a nine-to-eight component rescue. No persisted format or default runtime policy change. Focused CI and coverage-specific performance measurements are still required.

## Allocation-free proof and dedicated measurement

The P0 CI passed 106 focused causal tests. The proof now uses bounded stack scratch (256 finite progressions and 17 group offsets) instead of per-run lists and arrays, returns Unknown if scratch is exhausted, reuses initial intersections in subset counting, and accepts a fully covering disjoint group immediately. Equal-stride intersection uses congruence without extended Euclid. A new performance step measures seven medians over 4096 proofs of full-domain parity, hole, overlap and eight-residue workloads. An independent-branch union benchmark compares composite without materialization, composite including materialization, prebuilt radix inputs and cold radix expansion at 1024, 16384 and 131072 occupied lanes. All final results are compared with the radix oracle outside timed intervals. Branch states are synthetic, preconstructed representations, not live runtime throughput; no new wire format or default policy change. Results pending CI.
