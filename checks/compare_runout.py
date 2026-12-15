# /// script
# requires-python = ">=3.12,<3.13"
# dependencies = ["runout[boolean,step]==0.1.0"]
# ///
"""Compare a Runout SW JSON report with Runout on assembly-space STEP files.

Run with uv run compare_runout.py <step-folder> <report.json> [-o result.json].
The folder contains index.json with {"components":{"component-id":"part.step"}}.
Include one already-positioned STEP file per instance. This checks static pairs
and ordered linear sweeps only. Runout can extend travel and reports a blocking
position, which need not coincide with the add-in's first contact.
Exit codes are 0 for agreement, 1 for differences, 2 for incomplete comparisons.
"""
import argparse
import json
import math
import sys
from dataclasses import asdict
from importlib.metadata import version
from itertools import combinations
from pathlib import Path

import runout


def read_json(path):
    def unique(pairs):
        data = {}
        for key, value in pairs:
            if key in data:
                raise ValueError(f"Duplicate JSON field: {key!r}")
            data[key] = value
        return data
    return json.loads(path.read_text(encoding="utf-8-sig"), object_pairs_hook=unique)


def nonnegative(value):
    if not math.isfinite(value) or value < 0:
        raise ValueError(f"Expected a finite non-negative value, got {value!r}")
    return value


def load_parts(folder, plan, precision):
    index = read_json(folder / "index.json")["components"]
    ids = plan.get("Include") or list(index)
    if not ids or len(set(ids)) != len(ids):
        raise ValueError("Expected nonempty, distinct component IDs")
    parts = {}
    for name in ids:
        path = (folder / index[name]).resolve()
        if not path.is_relative_to(folder.resolve()) or path.suffix.lower() not in (".step", ".stp"):
            raise ValueError(f"Expected a STEP file inside the fixture folder for {name!r}")
        part = runout.load_part_from_file(
            path, name=name, device="numpy",
            linear_deflection_mm=precision.linear_deflection_mm,
            angular_deflection_rad=precision.angular_deflection_rad,
        )
        if not part.n_tris or not part.watertight:
            raise ValueError(f"Cannot compare solids for {name!r}: missing or open STEP mesh")
        parts[name] = part
    return parts


def static_pair(a, b, clearance):
    volume = nonnegative(runout.overlap_volume_mm3(a, b))
    distance = 0.0 if volume > 0 else nonnegative(
        runout.pair_distance_gpu(a, b, check_penetration=False).min_distance_mm
    )
    return {
        "Verdict": "Fail" if volume > 0 or distance < clearance else "Pass",
        "DistanceMm": distance,
        "VolumeMm3": volume,
    }


def sweep(parts, step, placed, clearance, initial):
    moving = step["Moving"]
    outward = tuple(step[axis] for axis in "XYZ")
    travel = step["TravelMm"]
    query = runout.check_removable_gpu(
        parts, moving, outward, placed=placed, device="numpy", travel_mm=travel,
        min_clearance_mm=clearance, overlap_tol_mm3=0.0, chord_penetration_guard=False,
    )
    at = query.failure_t_mm
    data = {
        "Verdict": "Pass" if query.passed else "Fail",
        "Second": query.blocked_by,
        "FailurePositionMm": at if at is not None and math.isfinite(at) else None,
        "Reason": query.reason,
        "Placed": list(placed),
    }
    issue = None
    if query.status not in ("pass", "fail") or query.reason == "unresolved":
        issue = query.note or query.status
    elif not query.passed and (at is None or not 0 <= at <= travel):
        issue = "Runout did not locate the failure inside the requested travel"
    elif query.passed:
        for target in placed:
            seat = initial[frozenset((moving, target))]
            if seat["Verdict"] == "Unknown":
                issue = "Initial separation is unknown"
                break
            touching = seat["DistanceMm"] <= 1e-5
            if seat["VolumeMm3"] > 0 or (
                (touching or seat["DistanceMm"] < clearance)
                and target != step.get("AllowStartContactWith")
            ):
                issue = f"Runout permits seat lift at {target!r}, check the initial contact policy"
                break
    if issue:
        data["Verdict"] = "Unknown"
        data["Issue"] = issue
    return data


def compare_row(kind, stage, first, second, native, reference, tolerances):
    result = {
        "Kind": kind, "Stage": stage, "First": first, "Second": second,
        "Native": native, "Reference": reference, "Differences": [], "Unknown": [],
    }
    if not native:
        result["Unknown"].append("Missing add-in finding")
        return result
    if any(entry.get("Verdict") not in ("Pass", "Fail") for entry in (native, reference)):
        result["Unknown"].append("Verdict")
        return result
    if native["Verdict"] != reference["Verdict"]:
        result["Differences"].append("Verdict")
    if kind == "Static":
        for field, tolerance in tolerances.items():
            value = native.get(field)
            if value is None or not math.isfinite(value) or value < 0:
                result["Unknown"].append(field)
            elif abs(reference[field] - value) > tolerance:
                result["Differences"].append(field)
    elif reference["Verdict"] == native["Verdict"] == "Fail":
        if not native.get("Second") or not reference.get("Second"):
            result["Unknown"].append("Second")
        elif native["Second"] != reference["Second"]:
            result["Differences"].append("Second")
    return result


def compare(folder, report, precision, tolerances):
    plan = report["Plan"]
    if plan.get("QuickInterference"):
        raise ValueError("Quick interference omits distances and volumes. Run the full inspection with all distances.")
    if plan.get("Version", 1) != 1 or runout.__version__ != "0.1.0":
        raise ValueError("Expected plan version 1 and Runout 0.1.0")
    for key in ("Document", "Configuration"):
        if plan.get(key) and plan[key] != report.get(key):
            raise ValueError(f"Report and plan disagree on {key}")
    verdicts = {row["Verdict"] for row in report["Findings"]}
    if not verdicts or not verdicts <= {"Pass", "Fail", "Unknown"}:
        raise ValueError("Invalid or missing findings")
    overall = "Fail" if "Fail" in verdicts else "Unknown" if "Unknown" in verdicts else "Pass"
    if report.get("Verdict") != overall:
        raise ValueError(f"Overall verdict disagrees with findings (expected {overall})")
    clearance = nonnegative(plan["ClearanceMm"])
    parts = load_parts(folder, plan, precision)
    steps = plan["Steps"]
    moving = {step["Moving"] for step in steps}
    if not moving <= parts.keys() or len(moving) != len(steps) or len({s["Id"] for s in steps}) != len(steps):
        raise ValueError("Steps require distinct IDs and distinct, included movers")

    stationary, sweeps, excluded = {}, {}, []
    for row in report["Findings"]:
        if row["Kind"] == "Static":
            key = frozenset((row["First"], row["Second"]))
            if key in stationary:
                raise ValueError(f"Duplicate static finding for {sorted(key)}")
            stationary[key] = row
        elif row["Kind"] == "Sweep":
            sweeps.setdefault(row["Stage"], []).append(row)
        else:
            excluded.append(row["Kind"])

    checks, initial = [], {}
    for a, b in combinations(parts, 2):
        key = frozenset((a, b))
        try:
            reference = static_pair(parts[a], parts[b], clearance)
        except Exception as error:
            reference = {"Verdict": "Unknown", "Issue": str(error)}
        initial[key] = reference
        checks.append(compare_row("Static", None, a, b, stationary.pop(key, None), reference, tolerances))

    placed = [name for name in parts if name not in moving]
    for step in steps:
        stage, name = step["Id"], step["Moving"]
        required = nonnegative(step["ClearanceMm"]) if step.get("ClearanceMm") is not None else clearance
        rows = sweeps.pop(stage, [])
        if any(row["First"] != name or (row.get("Second") and row["Second"] not in placed) for row in rows):
            raise ValueError(f"Incorrect mover or blocker in step {stage!r}")
        if placed:
            pairs = {row["Second"]: row for row in rows}
            if len(pairs) != len(rows) or not pairs.keys() <= set(placed):
                raise ValueError(f"Invalid per-pair sweep findings for {stage!r}")
            cases = [([target], pairs.get(target)) for target in placed]
        else:
            if len(rows) > 1:
                raise ValueError(f"Duplicate initial sweep finding for {stage!r}")
            cases = [([], rows[0] if rows else None)]
        for targets, native in cases:
            try:
                reference = sweep(parts, step, targets, required, initial)
            except Exception as error:
                reference = {"Verdict": "Unknown", "Issue": str(error)}
            second = targets[0] if len(targets) == 1 else (native or {}).get("Second")
            checks.append(compare_row("Sweep", stage, name, second, native, reference, tolerances))
        placed.append(name)
    if stationary or sweeps:
        raise ValueError("Report contains pairs or stages absent from the plan")
    if not checks:
        raise ValueError("No static pairs or linear sweeps to compare")

    differences = sum(bool(c["Differences"]) for c in checks)
    unknown = sum(bool(c["Unknown"]) for c in checks)
    incomplete = unknown or set(excluded) - {"Pose", "Thickness"}
    return {
        "Status": "Different" if differences else "Incomplete" if incomplete else "Match",
        "Scope": ["Static", "Sweep"], "ExcludedKinds": sorted(set(excluded)),
        "Checks": len(checks), "Differences": differences, "Unknown": unknown,
        "Runout": runout.__version__, "Device": "numpy", "Python": sys.version.split()[0],
        "Libraries": {lib: version(lib) for lib in ("numpy", "manifold3d", "nanocct")},
        "Precision": asdict(precision), "AbsoluteTolerances": tolerances,
        "Document": report.get("Document"), "Configuration": report.get("Configuration"),
        "Triangles": {name: part.n_tris for name, part in parts.items()},
        "Results": checks,
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__, formatter_class=argparse.RawDescriptionHelpFormatter)
    parser.add_argument("folder", type=Path)
    parser.add_argument("report", type=Path)
    parser.add_argument("-o", "--output", type=Path)
    parser.add_argument("--precision", choices=("fine", "strict", "metrology"), default="fine")
    parser.add_argument("--distance-tol-mm", type=float, default=0.02)
    parser.add_argument("--volume-tol-mm3", type=float, default=0.001)
    args = parser.parse_args()
    try:
        result = compare(args.folder, read_json(args.report), runout.resolve_precision_preset(args.precision), {
            "DistanceMm": nonnegative(args.distance_tol_mm),
            "VolumeMm3": nonnegative(args.volume_tol_mm3),
        })
        text = json.dumps(result, ensure_ascii=False, allow_nan=False, indent=2)
    except Exception as error:
        text = json.dumps({"Status": "Incomplete", "Error": str(error)}, ensure_ascii=False)
        result = {"Status": "Incomplete"}
    if args.output:
        if args.output.resolve() in (args.report.resolve(), (args.folder / "index.json").resolve()):
            parser.error("Use a separate output file")
        args.output.write_text(text + "\n", encoding="utf-8")
    else:
        print(text)
    return {"Match": 0, "Different": 1, "Incomplete": 2}[result["Status"]]


if __name__ == "__main__":
    sys.exit(main())
