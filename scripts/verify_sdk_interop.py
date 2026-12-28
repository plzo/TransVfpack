"""Read-only interoperability verification using an installed official VisionFlow SDK.
Run with Python -I and pass the input vfpack and conversion directory explicitly.
This is an optional maintenance check, not an end-user dependency.
"""
import json
import sys
from collections import Counter
from pathlib import Path

import cv2
import numpy as np
import visionflow as vf

source, output = map(Path, sys.argv[1:3])
report = json.loads((output / "report.json").read_text(encoding="utf-8"))
assert report["Success"]
pack = vf.datapack.DataPack(str(source.resolve()), False, True)
truth = pack.label_column_const("分割_copy/truth")
region_count = hole_count = 0


def ring_key(ring):
    return tuple((p.x, p.y) for p in ring)


def region_key(region):
    polygon = region.polygon()
    return (region.name(), region.score(), ring_key(polygon.outer),
            tuple(ring_key(h) for h in polygon.inners))


def area(points):
    return abs(sum(points[i][0] * points[(i + 1) % len(points)][1]
                   - points[(i + 1) % len(points)][0] * points[i][1]
                   for i in range(len(points)))) / 2


for sample in report["Samples"]:
    sid = sample["SampleId"]
    original = truth.get(sid)
    original_keys = [original.at(k) for k in original.keys()]
    label_paths = [output / p for p in sample["LabelPaths"]]
    aq = vf.compatible.Aqlabel(str(next(p for p in label_paths if p.suffix == ".aqlabel")))
    restored = aq.regions()
    restored_keys = [restored.at(k) for k in restored.keys()]
    assert aq.tool_type() == "Segmentation"
    assert Counter(map(region_key, original_keys)) == Counter(map(region_key, restored_keys)), sid
    region_count += original.size()
    hole_count += sum(len(r.polygon().inners) for r in original_keys)

    js = json.loads(next(p for p in label_paths if p.suffix == ".json").read_text(encoding="utf-8"))
    shapes = js["shapes"]
    for region in original_keys:
        matched = [s for s in shapes if s["vfpack_region_id"] in original.keys()
                   and s["vfpack_region_id"] == next(k for k in original.keys() if region_key(original.at(k)) == region_key(region))]
        assert matched
        expected_area = area(ring_key(region.polygon().outer)) - sum(area(ring_key(h)) for h in region.polygon().inners)
        assert abs(sum(area(s["points"]) for s in matched) - expected_area) < 0.01, (sid, "hole area")
        assert all(s["label"] == region.name() for s in matched)
    assert len(set(s["vfpack_region_id"] for s in shapes)) == original.size()
    image_path = output / sample["ImagePath"]
    assert image_path.name == Path(pack.get_image_info(sid).file_path().replace("\\", "/")).name
    assert (next(p for p in label_paths if p.suffix == ".json").parent / js["imagePath"]).resolve() == image_path.resolve()
    decoded = cv2.imdecode(np.frombuffer(image_path.read_bytes(), dtype=np.uint8), -1)
    assert decoded is not None and decoded.dtype == np.uint16 and decoded.shape == (3072, 3072)
    print(f"PASS sample {sid}: {original.size()} regions, original filename + image linkage + holes")
pack.close()
assert region_count == 39 and hole_count == 3
print(f"PASS official SDK interoperability: {len(report['Samples'])} samples, {region_count} regions, {hole_count} holes")
