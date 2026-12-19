"""Per-case verdicts from the DiscUtils corpus test reports.

Usage: corpus_verdicts.py <report dir> <worktree> <fixture>... > verdicts.md

For each fixture, its intended cases are the cases named by its design's steps. A case with a folder (/cases/<ID>) is judged by the
differences under that folder; a case without one by the differences outside every case folder (the volume). Verdicts:
  success  DiscUtils read it like the kernel did;
  failed   DiscUtils read something differently, or could not open the volume;
  unobserved  nothing in the test compares the case's subject (no regular file, and no symlink or device the test compares, under its
              folder; or no folder): success would only mean the volume opened;
  other    a hang, or a difference that comes from a DiscUtils API limit (symlinks are followed, '\\' in names is replaced), not a misread.
"""
import json, os, re, sys

reports, worktree, fixtures = sys.argv[1], sys.argv[2], sys.argv[3:]
cases = {}
for line in open(os.path.join(worktree, "catalog", "ext4", "cases.jsonl"), encoding="utf-8"):
    c = json.loads(line)
    cases[c["id"]] = c.get("scenario") or ""
for line in open(os.path.join(worktree, "catalog", "ext4", "invariants.jsonl"), encoding="utf-8"):
    c = json.loads(line)
    cases[c["id"]] = c.get("rule") or ""


def unescape(s):
    return re.sub(r"\\(.)", lambda m: {"t": "\t", "n": "\n", "r": "\r"}.get(m.group(1), m.group(1)), s)


def kernel_error(path, errors):
    """The error the kernel reported on the path or one of its parents, if any."""
    p = path
    while p:
        if p in errors:
            return errors[p]
        p = p.rsplit("/", 1)[0]
    return None


UNSUPPORTED_REFUSAL = re.compile(r"Incompatible ext features|Old ext revision", re.I)
LENIENT_EXTRA = "lists entries the index does not reference (linear scan)"
METADATA_KINDS = {"size", "holes", "mode", "owner", "nlink", "time", "target", "rdev", "xattr"}


def classify(kind, path, detail, fixture, errors):
    err = kernel_error(path, errors)
    if err and kind in ("extra", "missing", "type", "content", "length"):
        return "other", f"kernel refuses it ({err}); DiscUtils reads it anyway"
    if kind == "loop":
        return "failed", "loop: " + detail.strip(": ")[:70]
    if kind == "hang":
        return "other", "hang or very slow (" + detail.strip(": ")[:40] + ")"
    if "encrypt" in fixture and kind in ("extra", "missing"):
        return "other", "locked encrypted name: kernel shows its no-key encoding, DiscUtils the raw ciphertext"
    if fixture == "ext4-1k-kernel-6-12-casefold" and kind == "extra":
        return "other", "DiscUtils lists names the 7.3 kernel cannot (the view itself is incomplete)"
    if kind == "crash":
        return "failed", "test process crashed (likely stack overflow)" + (", at " + detail.split("last step:", 1)[-1].strip() if "last step:" in detail and detail.split("last step:", 1)[-1].strip() else "")
    if kind == "open":
        return "failed", "volume does not open" + detail.split("failed", 1)[-1][:80]
    if "Unable to resolve symlink" in detail or (kind == "missing" and "(symlink)" in detail) or (kind == "type" and "view says symlink" in detail):
        return "other", "symlink followed (API limit)"
    if "\\" in path or (kind == "extra" and "_" in path):
        return "other", "'\\' in name replaced (API limit)"
    return "failed", f"{kind}{detail}"[:90]


rank = {"success": 0, "lenient": 1, "unobserved": 2, "other": 3, "failed": 4}
rows = []
unsupported = {}  # fixture -> properties DiscUtils cannot return
for fixture in fixtures:
    if not os.path.exists(os.path.join(worktree, "catalog", "ext4", "designs", fixture + ".json")):
        continue  # an extra view of another fixture's image (the -unlocked views), with no design of its own
    design = json.load(open(os.path.join(worktree, "catalog", "ext4", "designs", fixture + ".json"), encoding="utf-8"))
    intended = []
    for step in design.get("steps", []):
        for case in step.get("case", []) or []:
            if case not in intended:
                intended.append(case)

    view_paths, errors, refused = set(), {}, False
    case_types = {}  # case ID -> types of the entries under its folder
    for line in open(os.path.join(worktree, "images", "ext4", fixture + ".view.jsonl"), encoding="utf-8"):
        e = json.loads(line)
        if "volume" in e:
            refused = e["volume"].get("state") == "refused"
        view_paths.add(e.get("path"))
        parts = (e.get("path") or "").split("/")
        if len(parts) > 3 and parts[1] == "cases":
            case_types.setdefault(parts[2], set()).add(e.get("type"))
        if e.get("errors"):
            errors[e["path"]] = ", ".join(sorted(set(e["errors"].values())))

    problems, compared = [], set()
    report = os.path.join(reports, fixture + ".tsv")
    if not os.path.exists(report):
        problems.append(("hang", "/", ": no report (test did not finish)"))
    else:
        for line in open(report, encoding="utf-8"):
            if line.strip():
                kind, path, detail = (line.rstrip("\n").split("\t") + ["", ""])[:3]
                if kind == "compared":
                    compared.update(x.strip() for x in unescape(detail).strip(": ").split(","))
                elif kind == "unsupported":
                    props = unsupported.setdefault(fixture, [])
                    prop = unescape(detail).strip(": ")
                    if prop not in props:
                        props.append(prop)
                else:
                    problems.append((kind, unescape(path), unescape(detail)))

    opened = not any(k in ("open", "crash") or (k == "hang" and p == "/") for k, p, _ in problems)
    for case in intended:
        folder = f"/cases/{case}"
        if not opened:
            mine = [p for p in problems if p[1] == "/"]
        elif folder in view_paths:
            mine = [p for p in problems if p[1] == folder or p[1].startswith(folder + "/")]
        else:
            # a volume-level case is not judged by one entry's metadata (the root's atime says nothing about a journal case)
            mine = [p for p in problems if not p[1].startswith("/cases/") and p[0] not in METADATA_KINDS]
        verdict, notes = "success", []
        is_break = case.startswith("EXT4-INV-")
        if refused and opened:
            verdict, notes, mine = "lenient", ["kernel refuses the volume; DiscUtils opens it"], [p for p in mine if p[0] in ("hang", "loop", "error")]
        elif refused:
            notes, mine = ["both refuse the volume"], []
            reason = " ".join(p[2] for p in problems if p[0] in ("open", "volume"))
            if UNSUPPORTED_REFUSAL.search(reason):
                verdict, notes = "failed", ["DiscUtils refuses for an unsupported feature, not for the break"]
        htree_extra = bool(mine) and case.startswith(("EXT4-HTREE-", "EXT4-INV-HTREE-")) and all(p[0] == "extra" for p in mine)
        for p in mine:
            v, note = classify(*p, fixture, errors)
            if htree_extra:
                v, note = "lenient", LENIENT_EXTRA
            elif is_break and v == "other" and note.startswith("kernel refuses"):
                v = "lenient"
            elif is_break and p[0] == "hang":
                v, note = "failed", "hang on the broken structure (" + p[2].strip(": ")[:40] + ")"
            if rank[v] > rank[verdict]:
                verdict = v
            if note not in notes:
                notes.append(note)
        if verdict == "success" and not refused:
            types = case_types.get(case, set())
            observed = ("file" in types or ("symlink" in types and "target" in compared)
                        or (bool(types & {"chardev", "blockdev"}) and "rdev" in compared))
            if not observed:
                verdict = "unobserved"
                notes = ["no folder in the view" if folder not in view_paths else "nothing the test compares under the folder"]
        rows.append((fixture, case, verdict, "; ".join(notes[:2]), cases.get(case, "")))

print("| Fixture | Case | Verdict | Note | Scenario |")
print("|---|---|---|---|---|")
for fixture, case, verdict, note, scenario in rows:
    print(f"| {fixture} | {case} | {verdict} | {note.replace('|', '/')} | {scenario[:110].replace('|', '/').replace('\n', ' ')} |")

def totals_line(label, rs):
    t = {v: sum(1 for r in rs if r[2] == v) for v in rank}
    return f"{label}: {len(rs)} cases; " + ", ".join(f"{n} {v}" for v, n in t.items())


print()
print(totals_line("Totals", rows))
print(totals_line("Totals, cases (not EXT4-INV-*)", [r for r in rows if not r[1].startswith("EXT4-INV-")]))
print(totals_line("Totals, breaks (EXT4-INV-*)", [r for r in rows if r[1].startswith("EXT4-INV-")]))
if unsupported:
    print()
    print("## Not comparable with DiscUtils' API")
    print()
    for fixture, props in unsupported.items():
        print(f"- {fixture}: {', '.join(props)}")
