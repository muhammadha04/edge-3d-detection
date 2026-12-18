#!/usr/bin/env python3
"""Inventory of every tunable parameter in the app (Assets/QuestDetect3D/Runtime), classified static vs not static,
so the changes between development phases can be tracked by diffing two inventories.

Kinds
  STATIC   const               compile-time constant; changes only by editing code
  STATIC   readonly            static readonly value / table (e.g. fitted curves, calibration); fixed for a build
  STATIC   inspector           [SerializeField] value set in the Unity scene; fixed for a build
  DYNAMIC  switch              mutable public static field: changed at runtime (by the menu, a mode, or code)
  DYNAMIC  user setting        AppSettings field saved in PlayerPrefs; changed by the user in the menu

Not captured by the scan (listed by hand in the report): quantities the app ESTIMATES while running (floor height,
track state, point map, ...).

Inline numbers: every tuning number should be a NAMED constant (so this scan sees it and phase diffs track it).
The scan lists decimal literals still written inside formulas, file:line, as candidates to promote. Plain maths is
ignored (0, 0.5, 1, 2, 0.25, 100, 1000, 90/180/360, exponents like 1e-6), as are strings and comments. Numbers in
UI / cosmetic code (Visuals, Annotation) are counted separately and need not be promoted. Data tables (a static
readonly array spanning several lines, the per-category size priors) and attribute slider ranges are not candidates.

    python Tools/params_inventory.py --out Docs/params            # writes params.csv + params.md
    python Tools/params_inventory.py --out Docs/params --compare old/params.csv   # marks NEW / CHANGED / REMOVED
"""
from __future__ import annotations

import argparse
import csv
import re
from pathlib import Path

ROOT = Path(__file__).resolve().parents[1] / "Assets" / "QuestDetect3D" / "Runtime"
NUMERIC = r"(?:float|double|int|long|bool|uint|byte|float\[\]|int\[\]|double\[\]|Vector2|Vector3|Color|string)"
DECL = re.compile(
    rf"^\s*(?P<attr>\[SerializeField\]\s*)?(?P<access>public|private|internal|protected)?\s*"
    rf"(?P<mods>(?:static\s+readonly|readonly\s+static|const|static)\s+)?(?P<type>{NUMERIC})\s+"
    rf"(?P<name>[A-Za-z_][A-Za-z0-9_]*)\s*(?:=\s*(?P<value>[^;]+))?;")
# AppSettings: any public field (enums included)
SETTING = re.compile(r"^\s*public\s+(?P<type>[A-Za-z_][A-Za-z0-9_]*)\s+(?P<name>[A-Z][A-Za-z0-9_]*)\s*(?:=\s*(?P<value>[^;]+))?;")
CLASS = re.compile(r"\b(?:class|struct)\s+([A-Za-z_][A-Za-z0-9_]*)")
# Classes whose public instance fields are tuning knobs (defaults set in code; other classes' fields are state/data).
TUNING_CLASSES = {"DepthBoxFitter", "HybridFuser", "YoloDetector", "ObjectronDetector", "SupportPlaneEstimator",
                  "BackrestEstimator", "BoxSolver", "ObjectTracker", "ConfidenceModel", "DepthCapture", "ChairPointMap"}
TRAILING_COMMENT = re.compile(r";\s*//\s*(.*)$")
SUMMARY = re.compile(r"///\s*<summary>(.*?)</summary>|///\s*(.*)")
INLINE_NUM = re.compile(r"(?<![\w.])(\d+\.\d+)f?\b(?![eE])")
TRIVIAL = {0.0, 0.5, 1.0, 2.0, 0.25, 100.0, 1000.0, 90.0, 180.0, 360.0}
STRING = re.compile(r'"(?:\\.|[^"\\])*"')
COSMETIC = {"Visuals", "Annotation"}
# Data tables: numbers kept together on purpose (one row per category / curve point). Tracked as a whole; a change
# shows up in the "table" lines of the report rather than as inline candidates.
TABLES = {"Core/ObjectCategory.cs": "per-category size priors (CategoryInfo.Get)"}
TABLE_START = re.compile(r"static readonly [\w<>\[\], ]+\s+\w+\s*=\s*(new [^;]*)?$")


def inline_numbers(line: str) -> list[str]:
    code = STRING.sub('""', line.split("//", 1)[0])
    return [n for n in INLINE_NUM.findall(code) if float(n) not in TRIVIAL]
SKIP_NAMES = re.compile(r"^(s_|k_)?(Key|Tag|Name|Path|Log|m_log)", re.I)


def set_root(path: str) -> None:
    global ROOT
    ROOT = Path(path).resolve()


def subsystem(path: Path) -> str:
    parts = path.relative_to(ROOT).parts
    return parts[0] if len(parts) > 1 else "App"


def short(value: str) -> str:
    v = " ".join(value.split())
    if v.startswith("{") or "new[]" in v or v.startswith("new "):
        nums = re.findall(r"-?\d+(?:\.\d+)?", v)
        if len(nums) > 4:
            vals = [float(x) for x in nums]
            return f"table[{len(vals)}] {min(vals):g}..{max(vals):g}"
    return v if len(v) <= 60 else v[:57] + "..."


def scan():
    rows, inline = [], {}  # inline: file -> [(line number, literals)]
    for path in sorted(ROOT.rglob("*.cs")):
        text = path.read_text(encoding="utf-8", errors="replace").splitlines()
        cls, doc = "", ""
        found, in_table = [], False
        for ln, line in enumerate(text, 1):
            if in_table:
                in_table = "};" not in line
                continue
            if TABLE_START.search(line.strip()):
                in_table = True
            m = CLASS.search(line)
            if m and not line.strip().startswith("//"):
                cls = m.group(1)
            ds = SUMMARY.search(line)
            if ds and line.strip().startswith("///"):
                t = (ds.group(1) or ds.group(2) or "").strip()
                if t and not t.startswith("<"):
                    doc = (doc + " " + t).strip()
                continue
            d = DECL.match(line) or (SETTING.match(line) if cls == "AppSettings" else None)
            if not d:
                skip = line.strip().startswith(("//", "[")) or str(path.relative_to(ROOT)) in TABLES
                nums = [] if skip else inline_numbers(line)
                if nums:
                    found.append((ln, nums))
                # keep the summary only across blank or attribute-only lines ("[Tooltip(...)]"), not across an
                # unparsed declaration such as "[SerializeField] private ModelAsset m_model;"
                st = line.strip()
                doc = doc if not st or (st.startswith("[") and st.endswith("]")) else ""
                continue
            gd = d.groupdict()
            name, mods = gd["name"], (gd.get("mods") or "").strip()
            access = gd.get("access") or ("public" if d.re is SETTING else "private")
            typ = gd["type"]
            value = gd.get("value") or "(default)"
            if gd.get("attr") is None and mods != "static" and d.re is not SETTING and gd.get("value") is None:
                doc = ""
                continue
            if SKIP_NAMES.match(name) or (typ == "string" and "Key" in name):
                doc = ""
                continue
            if gd.get("attr"):
                kind, status = "inspector", "STATIC"
            elif mods == "const":
                kind, status = "const", "STATIC"
            elif "readonly" in mods:
                kind, status = "readonly", "STATIC"
            elif mods == "static" and access == "public":
                kind, status = "switch", "DYNAMIC"
            elif cls == "AppSettings" and access == "public":
                kind, status = "user setting", "DYNAMIC"
            elif access == "public" and not mods and cls in TUNING_CLASSES and gd.get("value"):
                kind, status = "default", "STATIC"
            else:
                doc = ""
                continue  # instance state / private scratch, not a parameter
            if typ == "string" and kind != "user setting":
                doc = ""
                continue
            # several declarators on one line: "float A = 1f, B = 2f;"
            parts = [(name, value)]
            if "," in value and "(" not in value and "{" not in value:
                bits = [b.strip() for b in value.split(",")]
                parts = [(name, bits[0])] + [tuple(x.strip() for x in b.split("=", 1)) for b in bits[1:] if "=" in b]
            for nm, val in parts:
                rows.append({"subsystem": subsystem(path), "file": str(path.relative_to(ROOT)), "class": cls, "name": nm,
                             "type": typ, "value": short(val), "kind": kind, "status": status,
                             "doc": (" ".join(doc.split()) or (TRAILING_COMMENT.search(line).group(1)
                                  if TRAILING_COMMENT.search(line) else ""))[:160]})
            doc = ""
        if found:
            inline[str(path.relative_to(ROOT))] = found
    return rows, inline


def compare(rows, old_csv: Path):
    old = {(r["class"], r["name"]): r for r in csv.DictReader(old_csv.open(encoding="utf-8"))}
    for r in rows:
        o = old.pop((r["class"], r["name"]), None)
        r["change"] = "NEW" if o is None else ("CHANGED (was " + o["value"] + ")" if o["value"] != r["value"] else "")
    for o in old.values():
        rows.append({**o, "change": "REMOVED"})
    return rows


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--out", default="Docs/params")
    ap.add_argument("--compare", help="previous params.csv")
    ap.add_argument("--root", help="Runtime folder to scan (default: this checkout)")
    a = ap.parse_args()
    if a.root:
        set_root(a.root)
    rows, inline = scan()
    if a.compare:
        rows = compare(rows, Path(a.compare))
    out = Path(a.out)
    out.mkdir(parents=True, exist_ok=True)
    cols = ["subsystem", "file", "class", "name", "type", "value", "kind", "status", "doc"] + (["change"] if a.compare else [])
    with (out / "params.csv").open("w", newline="", encoding="utf-8") as f:
        w = csv.DictWriter(f, fieldnames=cols)
        w.writeheader()
        for r in rows:
            w.writerow({k: r.get(k, "") for k in cols})
    md = ["# Parameter inventory (generated by Tools/params_inventory.py)", "",
          "UI colours are in params.csv only.", ""]
    order = ["App", "Core", "Detection", "Geometry", "Tracking", "Visuals", "Recording", "Annotation"]
    for sub in sorted({r["subsystem"] for r in rows}, key=lambda x: order.index(x) if x in order else 99):
        md += [f"## {sub}", "", "| status | kind | class.name | value | meaning |" + (" change |" if a.compare else ""),
               "|---|---|---|---|---|" + ("---|" if a.compare else "")]
        for r in sorted([r for r in rows if r["subsystem"] == sub and r["type"] != "Color"],
                        key=lambda r: (r["status"], r["class"], r["name"])):
            md.append(f"| {r['status']} | {r['kind']} | {r['class']}.{r['name']} | `{r['value']}` | {r['doc']} |"
                      + (f" {r.get('change', '')} |" if a.compare else ""))
        md.append("")
    count = lambda f: sum(len(n) for _, n in inline[f])
    pipeline = [f for f in inline if f.split("/")[0] not in COSMETIC]
    cosmetic = [f for f in inline if f.split("/")[0] in COSMETIC]
    md += ["## Inline numbers: candidates to turn into named constants", "",
           "Decimal literals still written inside pipeline formulas (plain maths ignored). Promote each to a named",
           "constant with a one-line `/// <summary>` so it appears in the tables above and in phase diffs.", ""]
    if pipeline:
        md += ["| file | count | lines (literals) |", "|---|---|---|"]
        for f in sorted(pipeline, key=lambda f: -count(f)):
            where = "; ".join(f"{ln}: {', '.join(n)}" for ln, n in inline[f])
            md.append(f"| {f} | {count(f)} | {where if len(where) <= 400 else where[:397] + '...'} |")
    else:
        md.append("None.")
    md += ["", "Data tables (tracked as a whole): " + "; ".join(f"{f}: {d}" for f, d in TABLES.items()) +
           "; static readonly curves (see the readonly rows above).", ""]
    md += ["UI / cosmetic code (layout, colours, animation; not promoted): " +
           (", ".join(f"{f} ({count(f)})" for f in sorted(cosmetic, key=lambda f: -count(f))) or "none"), ""]
    (out / "params.md").write_text("\n".join(md) + "\n", encoding="utf-8")
    n_static = sum(r["status"] == "STATIC" for r in rows)
    print(f"{len(rows)} parameters: {n_static} static, {len(rows) - n_static} dynamic -> {out}/params.csv, params.md")
    print(f"inline candidates in pipeline code: {sum(count(f) for f in pipeline)} in {len(pipeline)} files"
          f" (cosmetic: {sum(count(f) for f in cosmetic)})")


if __name__ == "__main__":
    main()
