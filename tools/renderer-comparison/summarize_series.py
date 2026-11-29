"""Pool valid desktop frame intervals and retain per-round results from series.py."""

import argparse
import csv
import json
import math
from collections import defaultdict
from pathlib import Path


def read(path):
    return json.loads(path.read_text(encoding="utf-8-sig"))


def write_csv(path, rows):
    with path.open("w", newline="", encoding="utf-8") as stream:
        writer = csv.DictWriter(stream, fieldnames=list(rows[0]))
        writer.writeheader()
        writer.writerows(rows)


def percentile(values, fraction):
    return sorted(values)[math.ceil(len(values) * fraction) - 1]


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("output", type=Path)
    args = parser.parse_args()
    groups = defaultdict(list)
    overview = defaultdict(lambda: {"ages": [], "intervals": [], "seconds": 0, "cpu_seconds": 0, "phase_runs": 0})
    rounds = []
    for pair in sorted(args.output.glob("round-*/*/paired-checks.json")):
        fixture = pair.parent.name
        checks = read(pair)
        if not checks["camera_and_workload_match"]:
            raise ValueError(f"Camera or fixture comparison failed in {pair.parent}")
        for backend in ("d3d9", "d3d11"):
            folder = pair.parent / backend
            frequency = read(folder / "stamp.json")["qpcHz"]
            with (folder / "stamp.csv").open() as stream:
                samples = list(csv.DictReader(stream))
            for phase in read(folder / "metrics.json"):
                gesture = phase["phase"]
                window = read(folder / (gesture + ".json"))
                sequence = []
                for sample in samples:
                    tick = int(sample["presentQpc"])
                    if sample["valid"] == "1" and window["start"] <= tick <= window["end"]:
                        if not sequence or sequence[-1][1] != sample["view"]:
                            sequence.append((tick, sample["view"]))
                gaps = [(b[0] - a[0]) * 1000 / frequency for a, b in zip(sequence, sequence[1:])]
                if not gaps:
                    raise ValueError(f"No distinct frames for {gesture} in {folder}")
                commands = {}
                with (folder / (gesture + "-input.csv")).open() as stream:
                    for event in csv.DictReader(stream):
                        commands.setdefault(event["view"], (int(event["commandStartQpc"]), int(event["qpc"])))
                totals = overview[backend]
                for tick, view in sequence:
                    timing = commands.get(view)
                    if timing and tick >= timing[1] and int(view) > window["firstView"]:
                        totals["ages"].append(1000 * (tick - timing[0]) / frequency)
                totals["intervals"].extend(gaps)
                totals["seconds"] += phase["seconds"]
                totals["cpu_seconds"] += window["cpuSeconds"]
                totals["phase_runs"] += 1
                groups[fixture, gesture, backend].append((phase, gaps))
                rounds.append(dict(fixture=fixture, round=pair.parent.parent.name, **phase))
    if not rounds:
        parser.error("No completed rounds found.")
    combined = []
    for (fixture, gesture, backend), runs in groups.items():
        measurements = [phase for phase, _ in runs]
        gaps = [gap for _, intervals in runs for gap in intervals]
        seconds = sum(m["seconds"] for m in measurements)
        combined.append({
            "fixture": fixture, "gesture": gesture, "backend": backend, "rounds": len(runs),
            "seconds": round(seconds, 3), "distinct_per_s": round(len(gaps) / seconds, 3),
            "min_round_per_s": round(min(m["distinct_displayed_s"] for m in measurements), 2),
            "max_round_per_s": round(max(m["distinct_displayed_s"] for m in measurements), 2),
            "p95_interval_ms": round(percentile(gaps, .95), 3),
            "p99_interval_ms": round(percentile(gaps, .99), 3),
            "average_cpu_cores": round(sum(m["average_cpu_cores"] * m["seconds"] for m in measurements) / seconds, 3),
            "min_selected_cuts": min(m["min_cut_count"] for m in measurements),
            "max_selected_cuts": max(m["max_cut_count"] for m in measurements),
            "missed_desktop_images": sum(m["missed_images"] for m in measurements),
            "invalid_desktop_images": sum(m["invalid_samples"] for m in measurements),
        })
    write_csv(args.output / "per-round.csv", rounds)
    write_csv(args.output / "pooled.csv", combined)
    overall = {}
    for backend, totals in overview.items():
        intervals = totals["intervals"]
        ages = totals["ages"]
        seconds = totals["seconds"]
        overall[backend] = {
            "phase_runs": totals["phase_runs"], "total_seconds": round(seconds, 3),
            "observed_intervals": len(intervals), "distinct_per_s": round(len(intervals) / seconds, 3),
            "p95_interval_ms": round(percentile(intervals, .95), 3),
            "p99_interval_ms": round(percentile(intervals, .99), 3),
            "exact_id_command_age_samples": len(ages),
            "p50_command_to_desktop_ms": round(percentile(ages, .5), 3),
            "p95_command_to_desktop_ms": round(percentile(ages, .95), 3),
            "average_cpu_cores": round(totals["cpu_seconds"] / seconds, 3),
        }
    (args.output / "overview.json").write_text(json.dumps(overall, indent=2), encoding="utf-8")


if __name__ == "__main__":
    main()
