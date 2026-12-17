"""Summarize four-column corpus reports without inferring case conformance.

Usage: corpus_verdicts.py <report dir> <worktree> <fixture>... > verdicts.md

The fixture row includes every failure. Case rows cover only descendants of
/cases/<id>/, never the container's own metadata. A verified field establishes
only that observation. The raw report retains paths, operations and evidence.
"""
from collections import Counter, defaultdict
import json
from pathlib import Path
import re
import sys


class Evidence:
    def __init__(self):
        self.failures = Counter()
        self.fields = set()
        self.gaps = Counter()

    def add(self, kind, detail, status):
        if status == "failure":
            self.failures[kind] += 1
        elif kind == "verified":
            self.fields.update(detail.split(","))
        elif kind in ("blocked", "unobserved", "unsupported"):
            self.gaps[detail if kind == "unsupported" else kind] += 1

    def summary(self):
        def counts(items):
            return ", ".join(f"{key} ({n})" for key, n in sorted(items.items()))

        return counts(self.failures), ", ".join(sorted(self.fields)), counts(self.gaps)


def summarize(path, intended):
    total = Evidence()
    cases = defaultdict(Evidence)
    if not path.is_file():
        return "missing report", total, cases

    state = "unknown"
    completed = False
    invalid = False
    with path.open(encoding="utf-8-sig") as source:
        for line in source:
            columns = line.rstrip("\r\n").split("\t")
            if completed or len(columns) != 4 or columns[-1] not in ("failure", "observation"):
                invalid = True
                continue
            kind, name, detail, status = columns
            total.add(kind, detail, status)
            if kind == "reference":
                state = detail
            elif kind == "refused":
                state = "both refused"
            elif kind == "result":
                match = re.fullmatch(r"differences=(\d+) entries=\d+ blocked=\d+", detail)
                completed = bool(match and int(match[1]) == sum(total.failures.values()))
                invalid |= not completed
            elif name.startswith("/cases/"):
                parts = name.split("/", 3)
                if len(parts) == 4 and parts[2] in intended:
                    cases[parts[2]].add(kind, detail, status)

    if invalid:
        return "invalid or legacy report", total, cases
    if not completed:
        return "incomplete report", total, cases
    return state, total, cases


def row(*cells):
    print("| " + " | ".join(s.replace("|", r"\|").replace("\n", " ") for s in cells) + " |")


def main(reports, worktree, *fixtures):
    catalog = Path(worktree) / "catalog" / "ext4"
    scenarios = {}
    for name in ("cases", "invariants"):
        with (catalog / (name + ".jsonl")).open(encoding="utf-8") as source:
            for line in source:
                case = json.loads(line)
                scenarios[case["id"]] = case.get("scenario") or case.get("rule") or ""

    row("Fixture", "Scope", "Observation", "Failures", "Verified fields", "Gaps", "Scenario")
    row(*(["---"] * 7))
    for fixture in fixtures:
        design = catalog / "designs" / (fixture + ".json")
        intended = {}
        if design.is_file():
            for step in json.loads(design.read_text(encoding="utf-8"))["steps"]:
                for case in step.get("case") or []:
                    intended[case] = scenarios.get(case, "")
        state, total, cases = summarize(Path(reports) / (fixture + ".tsv"), intended)
        row(fixture, "fixture", state, *total.summary(), "" if intended else "No case mapping")
        for case, scenario in intended.items():
            observations = cases[case]
            scope = "unobserved"
            if observations.failures:
                scope = "differences"
            elif observations.fields:
                scope = "partial" if observations.gaps or observations.fields == {"presence"} else "observed"
            row(fixture, case, scope, *observations.summary(), scenario[:110])


if __name__ == "__main__":
    main(*sys.argv[1:])
