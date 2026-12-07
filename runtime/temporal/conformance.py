#!/usr/bin/env python3
"""Development-only conformance inventory generator and CI gate (stdlib only).

The Markdown ledgers retain the human review decisions; the checked-in JSON
is their deterministic structured projection plus explicit test/decision data.
Never infer runtime support from a highlighted token or a registry assignment.
"""
import argparse
from collections import Counter
import json
from pathlib import Path
import re
import sys
import xml.etree.ElementTree as ET

ROOT = Path(__file__).resolve().parents[2]
HERE = ROOT / "runtime/temporal"
MANIFEST = HERE / "conformance-manifest.json"
GENERATED = ROOT / "Ubytec.Tests/PortableSelfHostedTemporalTests.Conformance.g.cs"
GRAMMAR = ROOT / "Ubytec/Language/Grammar/ubytec.tmLanguage.json"
REGISTRY = ROOT / "Ubytec/Language/Operations/Registry/opcodes.json"
TYPED = ROOT / "Ubytec/Language/Portable/PortableTypedOpcodeCatalog.cs"
TYPES = ROOT / "Ubytec/Language/Syntax/TypeSystem"
CLOSED = "COMPLETE (scoped)"
OPT_IN = {
    "FiveNativeHistoryProfiles",
    "FiniteGcdProgramComparison",
    "FiniteManagedProgramComparison",
    "FinitePagedProgramComparison",
}
STATUSES = {CLOSED, "EVIDENCE (not closed)", "BOTH / audit", "PARTIAL / gap",
            "MANAGED / native gap", "NATIVE / managed gap", "AUDIT"}


def read(path):
    return path.read_text(encoding="utf-8-sig")


def load(path):
    return json.loads(read(path), object_pairs_hook=unique_object)


def unique_object(pairs):
    result = {}
    for key, value in pairs:
        if key in result:
            raise ValueError(f"duplicate JSON key {key}")
        result[key] = value
    return result


def dump(path, value):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(value, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")


def rows(path, pattern):
    for line in read(path).splitlines():
        if re.match(pattern, line):
            yield [x.strip().replace(r"\|", "|")
                   for x in re.split(r"(?<!\\)\|", line)[1:-1]]


def uncode(text):
    return text.removeprefix(chr(96)).removesuffix(chr(96))


def projection(existing):
    runtime = []
    for row in rows(HERE / "PARITY.md", r"^\| PAR-[A-Z]+-\d+\.[a-z]"):
        if len(row) == 5:
            ident, contract, status, evidence, remaining = row
        elif len(row) == 4:
            ident, contract, evidence, remaining = row
            status = "AUDIT" if evidence == "—" else "EVIDENCE (not closed)"
        else:
            raise ValueError(f"invalid PAR row: {row}")
        runtime.append(dict(id=ident, contract=contract, status=status,
                            evidence=evidence, remaining=remaining))
    language = [{"id": row[0], "columns": row[1:]} for row in rows(
        HERE / "LANGUAGE-PARITY.md", r"^\| (LEX-|TYPE-|GRAM-|CORE-|EXT-|TYPED-|OPFORM-|SEM-CORE-)")]
    candidates = [
        dict(id=f"{row['id']}/OPFORM-{i:02}", operation=row["id"],
             form=f"OPFORM-{i:02}", status="audit")
        for row in language if row["id"].startswith("SEM-CORE-")
        for i in range(3, 11)
    ]
    return dict(schema_version=1, runtime=runtime, language=language,
                operand_candidates=candidates, scalar_cases=existing["scalar_cases"],
                decisions=existing["decisions"], inline_cases=inline_fixtures(existing["scalar_cases"]),
                typed_scalar_cases=typed_scalar_fixtures(existing["scalar_cases"]))


def inline_fixtures(scalar_cases):
    """Literal source sugar cases derived from the reviewed stack oracle."""
    fixtures = []
    for row in scalar_cases:
        values = [part[5:-1] for part in row["body"].splitlines()[:-2]]
        mnemonic = row["mnemonic"].lower()
        forms = [("OPFORM-03" if len(values) == 1 else "OPFORM-04",
                  f"{mnemonic} {', '.join(values)};\nreturn;", "Full")]
        if len(values) == 2:
            forms.append(("OPFORM-05", f"push {values[0]};\n{mnemonic} {values[1]};\nreturn;", "Mixed"))
        for form, body, suffix in forms:
            fixtures.append(dict(id=f"{row['id']}/{form}", operation=row["id"], form=form,
                                 body=body, expected=row["expected"], profile=row["profile"],
                                 test=f"Ubytec.Tests.PortableSelfHostedTemporalTests.GeneratedScalarInline_{row['mnemonic']}_{suffix}"))
    return fixtures


def typed_scalar_fixtures(scalar_cases):
    types = ("Char8", "Char16", "Byte", "SByte", "UInt16", "Int16",
             "UInt32", "Int32", "UInt64", "Int64", "Bool")
    expected = dict(ADD=9, SUB=3, MUL=18, DIV=2, MOD=0, INC=7, DEC=5, NEG=-6,
                    ABS=6, UDIV=2, UMOD=0, AND=2, OR=7, XOR=5, NOT=-7, SHL=48,
                    SHR=0, LSHR=0, EQ=0, NEQ=1, LT=0, LE=0, GT=1, GE=1,
                    ULT=0, ULE=0, UGT=1, UGE=1)
    unsigned_widths = dict(Char8=8, Char16=16, Byte=8, UInt16=16, UInt32=32, UInt64=64)
    cases = []
    for typ in types:
        for row in scalar_cases:
            op = row["mnemonic"]
            if typ == "Bool" and op not in ("EQ", "NEQ"):
                continue
            arity = len(row["body"].splitlines()) - 2
            result = "Bool" if row["id"][9:10] == "4" else typ
            bits = expected[op]
            if result != "Bool" and typ in unsigned_widths:
                bits %= 1 << unsigned_widths[typ]
            cases.append(dict(id=f"{row['id']}/{typ}/evaluated", mnemonic=op,
                              type=typ, result_type=result, arity=arity,
                              expected_bits=str(bits % (1 << 64))))
    return cases


def check_unique(rows_, label):
    ids = [row["id"] for row in rows_]
    if len(ids) != len(set(ids)) or not ids:
        raise ValueError(f"{label}: empty or duplicate IDs")


def exact(label, expected, actual):
    e, a = Counter(expected), Counter(actual)
    if e != a:
        raise ValueError(f"{label} drift: missing={list((e-a).elements())}, extra={list((a-e).elements())}")


def check_catalog(m):
    """Compare inventory to actual source registries; not an execution claim."""
    lang = m["language"]
    def group(prefix):
        return [r for r in lang if r["id"].startswith(prefix)]

    grammar = load(GRAMMAR)["repository"]
    words = []
    for pat in grammar["keywords"]["patterns"]:
        match = re.search(r"\((?:\?:)?([A-Za-z0-9_|]+)\)\\b$", pat["match"])
        if not match:
            raise ValueError(f"unclassified keyword regex {pat['match']}")
        category = pat["name"].removeprefix("keyword.").removesuffix(".ubytec")
        words.extend((word, category) for word in match[1].split("|"))
    exact("grammar keywords", words, [(uncode(r["columns"][0]), r["columns"][1])
                                      for r in group("LEX-KW-")])
    exact("grammar operators", [p["name"].split(".")[1] for p in grammar["operators"]["patterns"]],
          [r["columns"][1] for r in group("LEX-OP-")])
    reg = load(REGISTRY)
    exact("core registry", [("CORE-" + k[2:], v["name"], v["status"]) for k,v in reg["core"].items()],
          [(r["id"], *r["columns"][:2]) for r in group("CORE-")])
    extensions = []
    for k,v in reg["extensionGroups"].items():
        extensions.append(("EXT-"+k, v["name"], v["status"]))
        extensions.extend(("EXT-"+k+":"+op, val["name"], val["status"])
                          for op,val in v.get("opcodes", {}).items())
    exact("extension registry", extensions, [(r["id"], *r["columns"][:2]) for r in group("EXT-")])
    source = read(TYPED)
    linked = []
    for match in re.finditer(r'\[Op\.(\w+)\]\s*=\s*(?:Extension\("([^"]+)"\)|(\w+)\.Resolve\("([^"]+)",\s*"([^"]+)"\)\.Effective)', source):
        op, short, link, package, name = match.groups()
        linked.append((op, f"{package or 'typed-designation'}::{name or short}", link or "Link"))
    exact("typed extension identities", linked,
          [(r["columns"][0], uncode(r["columns"][1]), r["columns"][2]) for r in group("TYPED-")])
    for filename, prefix, value_pattern in [
        ("Types.PrimitiveType.cs", "TYPE-PRIM-", r"0x[0-9A-Fa-f]+"),
        ("Types.TypeModifiers.cs", "TYPE-MOD-", r"0|1 << \d+"),
    ]:
        declared = re.findall(r"^\s*(\w+)\s*=\s*(" + value_pattern + r")\s*,?", read(TYPES / filename), re.M)
        exact(filename, declared, [(r["columns"][0], uncode(r["columns"][1])) for r in group(prefix)])
    scalar = [(r["id"], r["columns"][0]) for r in group("SEM-CORE-")]
    expected_scalar = [("SEM-CORE-"+k[2:], v["name"]) for k,v in reg["core"].items()
                       if 0x20 <= int(k,16) <= 0x2a or 0x30 <= int(k,16) <= 0x36 or 0x40 <= int(k,16) <= 0x49]
    exact("scalar opcode inventory", expected_scalar, scalar)
    exact("scalar stack fixture coverage", scalar, [(r["id"], r["mnemonic"]) for r in m["scalar_cases"]])
    for row in m["scalar_cases"]:
        if row["profile"] != "indexed-direct-only-int64":
            raise ValueError(f"unexpected scalar fixture profile: {row['id']}")
        if row["test"] != "Ubytec.Tests.PortableSelfHostedTemporalTests.GeneratedScalarStack_" + row["mnemonic"]:
            raise ValueError(f"unstable generated test identity: {row['id']}")
        if not re.fullmatch(r"-?\d+", row["expected"]) or not -(2**63) <= int(row["expected"]) < 2**63:
            raise ValueError(f"invalid expected int64: {row['id']}")
        arity = int(next(r["columns"][1] for r in group("SEM-CORE-") if r["id"] == row["id"]))
        parts = row["body"].splitlines()
        if len(parts) != arity + 2 or not all(re.fullmatch(r"push -?\d+;", part) for part in parts[:arity]) or parts[-2:] != [row["mnemonic"].lower()+";", "return;"]:
            raise ValueError(f"invalid generated stack case: {row['id']}")


def generated(m):
    head = """// Generated by runtime/temporal/conformance.py. Do not edit by hand.
using Ubytec.Language.Portable;
using Xunit;

namespace Ubytec.Tests;

public sealed partial class PortableSelfHostedTemporalTests
{
    // One independently identifiable case per scalar opcode. This covers the
    // indexed DirectOnly profile, not all typed widths or inline source forms.
    private static void GeneratedScalarStack(string body, long expected)
    {
        byte[] image = Image(body);
        foreach (int quantum in new[] { 1, 4 })
        {
            var serial = PortableTemporalScalarReference.Run(image, [0], quantum: quantum);
            var parallel = PortableTemporalScalarReference.Run(image, [0], quantum: quantum, parallel: true);
            Assert.Equal((ulong?)unchecked((ulong)expected), Assert.Single(serial.Results));
            Assert.Equal((ulong?)unchecked((ulong)expected), Assert.Single(parallel.Results));
            ulong[] native = RunNative(image, 1, quantum, 128, module: true);
            AssertTemporalLedger(serial, native, 1, 9);
            AssertTemporalLedger(parallel, native, 1, 9);
        }
    }

"""
    body = "\n\n".join("    [Fact]\n    public void " + r["test"].split(".")[-1] +
        "() =>\n        GeneratedScalarStack(" + json.dumps(r["body"]) + ", " + r["expected"] + "L);"
        for r in m["scalar_cases"] + m["inline_cases"])
    return head + body + "\n}\n"


def qualified_test(short):
    # Historical runtime ledger references the shared partial class unless
    # a qualified method is already given. No fuzzy suffix matching.
    if "." in short:
        return short if short.startswith("Ubytec.Tests.") else "Ubytec.Tests." + short
    return "Ubytec.Tests.PortableSelfHostedTemporalTests." + short


def required_tests(m):
    requirements = {}
    for row in m["runtime"]:
        if row["status"] not in STATUSES:
            raise ValueError(f"unknown runtime status: {row['id']}")
        if row["status"] != CLOSED:
            continue
        match = re.fullmatch(chr(96) + r"([A-Za-z0-9_.]+)" + chr(96) + r" \((\d+)\)", row["evidence"])
        if not match or match[1].split(".")[-1] in OPT_IN:
            raise ValueError(f"closed atom without ordinary executable evidence: {row['id']}")
        name, minimum = qualified_test(match[1]), int(match[2])
        if minimum < 1:
            raise ValueError(f"zero-case evidence: {row['id']}")
        requirements[name] = max(minimum, requirements.get(name, 0))
    for row in m["scalar_cases"] + m["inline_cases"]:
        requirements[row["test"]] = max(1, requirements.get(row["test"], 0))
    # Mandatory non-generated expression and denial coverage, not normative
    # closure of all operand/type/profile combinations.
    for name, minimum in {
        "ScalarInlineExpressionsPreserveEvaluationOrder": 4,
        "ScalarInlineMalformedOperandsReject": 6,
        "ScalarInlineArithmeticFaultMatchesLedger": 1,
        "ScalarInlineTypedOracleRetainsDesignationSemantics": 1,
        "ScalarInlineTypedWidthsMatchTemporalRuntime": len(m["typed_scalar_cases"]),
        "ScalarInlineNestedCallsMatchTypedTemporalRuntime": 1,
        "ScalarInlineDeniesUnevaluatedDesignationAndImplicitConversion": 1,
        "ScalarInlineAuthorityListPreservesCategories": 1,
    }.items():
        requirements["Ubytec.Tests.PortableSelfHostedTemporalTests." + name] = minimum
    valid_ids = {row["id"] for row in m["language"] + m["operand_candidates"]}
    for ident, decision in m["decisions"].items():
        if ident not in valid_ids or decision["disposition"] not in {"complete", "reserved", "out_of_scope", "not_applicable"} or not decision.get("reason", "").strip():
            raise ValueError(f"invalid normative disposition: {ident}")
        tests = decision.get("tests", [])
        if decision["disposition"] == "complete" and not tests:
            raise ValueError(f"complete language decision without tests: {ident}")
        for test in tests:
            name, minimum = test["name"], test["minimum"]
            if not name.startswith("Ubytec.Tests.") or name.split(".")[-1] in OPT_IN or type(minimum) is not int or minimum < 1:
                raise ValueError(f"invalid ordinary test requirement: {ident}")
            requirements[name] = max(minimum, requirements.get(name, 0))
    return requirements


def tag(node):
    return node.tag.rsplit("}", 1)[-1]


def trx_results(paths):
    """Map exact UnitTest/TestMethod definitions to individual outcomes.

    A test's name is not proof of execution if NotExecuted/Skipped. Only
    ordinary suite TRX files are accepted here; benchmark env-gated methods
    cannot close a contract through an ordinary-suite pass.
    """
    outcomes = {}
    for path in paths:
        root = ET.parse(path).getroot()
        definitions = {}
        for node in root.iter():
            if tag(node) != "UnitTest":
                continue
            method = next((child for child in node if tag(child) == "TestMethod"), None)
            if method is None:
                continue
            cls = method.attrib.get("className", "").split(",")[0].strip()
            name = method.attrib.get("name", "").split("(", 1)[0].strip()
            if cls and name:
                name = name if name.startswith(cls + ".") else cls + "." + name
                definitions[node.attrib["id"]] = name
        for node in root.iter():
            if tag(node) != "UnitTestResult":
                continue
            name = definitions.get(node.attrib.get("testId", ""))
            if name:
                outcomes.setdefault(name, []).append(node.attrib.get("outcome", "Unknown"))
    return outcomes


def evidence_errors(requirements, outcomes):
    errors = []
    for name, minimum in sorted(requirements.items()):
        results = outcomes.get(name, [])
        passed = results.count("Passed")
        if passed < minimum or any(x != "Passed" for x in results):
            errors.append(f"{name}: required >= {minimum} passes, observed {passed}, outcomes {Counter(results)}")
    return errors


def self_test():
    from tempfile import TemporaryDirectory
    with TemporaryDirectory() as tmp:
        path = Path(tmp) / "fixture.trx"
        path.write_text("""<TestRun xmlns="http://microsoft.com/schemas/VisualStudio/TeamTest/2010">
<TestDefinitions><UnitTest id="a"><TestMethod className="Ubytec.Tests.Example, Ubytec.Tests" name="Exact"/></UnitTest>
<UnitTest id="b"><TestMethod className="Ubytec.Tests.Example" name="ExactSuffix"/></UnitTest></TestDefinitions>
<Results><UnitTestResult testId="a" outcome="Passed"/><UnitTestResult testId="a" outcome="NotExecuted"/>
<UnitTestResult testId="b" outcome="Passed"/></Results></TestRun>""", encoding="utf-8")
        result = trx_results([path])
        assert result["Ubytec.Tests.Example.Exact"] == ["Passed", "NotExecuted"]
        assert evidence_errors({"Ubytec.Tests.Example.Exact": 1}, result)
        assert not evidence_errors({"Ubytec.Tests.Example.ExactSuffix": 1}, result)
        assert evidence_errors({"Ubytec.Tests.Example.ExactSuffix": 2}, result)
        assert evidence_errors({"Ubytec.Tests.Example.Missing": 1}, result)
        assert evidence_errors({"Ubytec.Tests.Example.Exact": 1}, {"Ubytec.Tests.Example.Exact": ["Failed"]})


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--refresh", action="store_true", help="regenerate projection and C# fixture from reviewed ledger and manifest cases")
    parser.add_argument("--trx-dir", type=Path, help="ordinary suite results directory; require exact passing evidence")
    parser.add_argument("--report-dir", type=Path, help="write JSON and Markdown report")
    parser.add_argument("--require-complete", action="store_true", help="strict final gate: reject unresolved runtime/language/operand contracts")
    parser.add_argument("--self-test", action="store_true")
    args = parser.parse_args()
    if args.self_test:
        self_test()
    existing = load(MANIFEST)
    m = projection(existing)
    for key in ("runtime", "language", "operand_candidates", "scalar_cases", "inline_cases", "typed_scalar_cases"):
        check_unique(m[key], key)
    check_catalog(m)
    requirements = required_tests(m)
    fixture = generated(m)
    if args.refresh:
        dump(MANIFEST, m)
        GENERATED.write_text(fixture, encoding="utf-8")
    elif existing != m or read(GENERATED) != fixture:
        raise ValueError("manifest or generated fixtures drift; review ledger then run conformance.py --refresh")
    errors = []
    outcomes = {}
    if args.trx_dir:
        paths = sorted(args.trx_dir.glob("*.trx"))
        if not paths:
            errors.append("no ordinary-suite TRX files found")
        else:
            outcomes = trx_results(paths)
            errors.extend(evidence_errors(requirements, outcomes))
    elif args.require_complete:
        errors.append("strict closure requires --trx-dir")
    runtime_open = [r["id"] for r in m["runtime"] if r["status"] != CLOSED]
    undecided = [r["id"] for r in m["language"] + m["operand_candidates"] if r["id"] not in m["decisions"]]
    if args.require_complete and (runtime_open or undecided):
        errors.append(f"strict closure refused: {len(runtime_open)} runtime rows and {len(undecided)} language/form dispositions remain open")
    report = dict(runtime_status=dict(Counter(r["status"] for r in m["runtime"])),
                  language_rows=len(m["language"]), operand_candidates=len(m["operand_candidates"]),
                  generated_scalar_cases=len(m["scalar_cases"]), generated_inline_cases=len(m["inline_cases"]), typed_scalar_cases=len(m["typed_scalar_cases"]),
                  required_test_methods=len(requirements),
                  evidence_checked=bool(args.trx_dir), open_runtime=runtime_open,
                  undecided_language=undecided, errors=errors,
                  test_results={name: dict(Counter(outcomes.get(name, []))) for name in sorted(requirements)})
    if args.report_dir:
        dump(args.report_dir / "conformance-report.json", report)
        lines = ["# Ubytec conformance report", "", f"Runtime rows: {len(m['runtime'])}",
                 f"Language rows: {len(m['language'])}", f"Inline candidates: {len(m['operand_candidates'])}",
                 f"Generated scalar stack cases: {len(m['scalar_cases'])}",
                 f"Generated scalar inline cases: {len(m['inline_cases'])}",
                 f"Typed scalar width cases: {len(m['typed_scalar_cases'])}",
                 f"Exact required test methods: {len(requirements)}", f"TRX evidence checked: {bool(args.trx_dir)}", "",
                 "| Runtime status | Rows |", "|---|---:|"]
        lines.extend(f"| {k} | {v} |" for k,v in sorted(report["runtime_status"].items()))
        lines.extend(["", f"Open runtime: {len(runtime_open)}; undecided language/forms: {len(undecided)}.", "",
                      "Inventory/evidence gate is not final P1/P2 closure.", ""])
        lines.extend("- " + error for error in errors)
        (args.report_dir / "conformance-report.md").write_text("\n".join(lines)+"\n", encoding="utf-8")
    print(f"conformance: {len(m['runtime'])} runtime rows, {len(m['language'])} language rows, "
          f"{len(m['operand_candidates'])} operand candidates, {len(requirements)} required methods")
    for error in errors:
        print(error, file=sys.stderr)
    return 1 if errors else 0


if __name__ == "__main__":
    try:
        sys.exit(main())
    except (ValueError, KeyError, OSError, ET.ParseError) as error:
        print(f"conformance: {error}", file=sys.stderr)
        sys.exit(1)
