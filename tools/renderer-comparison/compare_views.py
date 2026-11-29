"""Compare the cyan toolpath footprint in two settled, equally sized viewport captures."""

import argparse
import json
from pathlib import Path

import numpy as np
from PIL import Image
from scipy.ndimage import distance_transform_edt


def cut_mask(path):
    with Image.open(path) as source:
        channels = np.asarray(source.convert("RGB"), dtype=np.int16)
    red, green, blue = channels.transpose(2, 0, 1)
    # The standard cut color is RGB(0, 140, 173). Include strong antialiased
    # coverage over the pale viewport while excluding gray travel and grid lines.
    return (green - red >= 65) & (blue - green >= 14) & (blue - green <= 58) & (red < 126)


def coverage(mask, other):
    distances = distance_transform_edt(~other)[mask]
    return {
        "cut_pixels": int(mask.sum()),
        "exact_match_percent": round(100 * float(np.mean(distances == 0)), 3),
        "within_one_pixel_percent": round(100 * float(np.mean(distances <= 1)), 3),
        "within_two_pixels_percent": round(100 * float(np.mean(distances <= 2)), 3),
        "p95_distance_px": round(float(np.percentile(distances, 95)), 3),
    }


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("current", type=Path)
    parser.add_argument("candidate", type=Path)
    args = parser.parse_args()
    current, candidate = cut_mask(args.current), cut_mask(args.candidate)
    if current.shape != candidate.shape:
        parser.error("The viewport captures must have identical pixel dimensions.")
    if not current.any() or not candidate.any():
        parser.error("Both viewport captures must contain visible cyan toolpath pixels.")
    print(json.dumps({
        "width": current.shape[1], "height": current.shape[0],
        "current_to_candidate": coverage(current, candidate),
        "candidate_to_current": coverage(candidate, current),
    }, indent=2))


if __name__ == "__main__":
    main()
