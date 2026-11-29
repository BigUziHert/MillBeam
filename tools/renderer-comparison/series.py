"""Run two counterbalanced rounds, one full-screen application at a time."""

import argparse
import subprocess
import sys
from pathlib import Path


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--exe", type=Path, required=True)
    parser.add_argument("--output", type=Path, required=True)
    parser.add_argument("--seconds", type=int, default=8)
    parser.add_argument("fixtures", nargs="+", metavar="NAME=FILE")
    args = parser.parse_args()
    fixtures = []
    for item in args.fixtures:
        name, separator, filepath = item.partition("=")
        if not separator or not name or Path(name).name != name or name in (".", ".."):
            parser.error("Give each fixture a single folder name followed by = and the file path.")
        fixtures.append((name, Path(filepath).resolve(strict=True)))
    if len({name for name, _ in fixtures}) != len(fixtures):
        parser.error("Each fixture needs a unique name.")
    exe = args.exe.resolve(strict=True)
    runner = Path(__file__).with_name("measure.py")
    for round_number in (1, 2):
        for index, (name, fixture) in enumerate(fixtures):
            arms = ("d3d9", "d3d11") if (round_number + index) % 2 else ("d3d11", "d3d9")
            output = args.output / f"round-{round_number}" / name
            for arm in arms:
                print(f"Round {round_number}, {name}, {arm}", flush=True)
                subprocess.run([
                    sys.executable, str(runner), "--exe", str(exe), "--output", str(output),
                    "--fixture", str(fixture), "--seconds", str(args.seconds), "--arm", arm,
                ], check=True)


if __name__ == "__main__":
    main()
