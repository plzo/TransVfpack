"""Read-only official-SDK verification of BOTH-format preserve/split exports.
Usage: python -I scripts/verify_multi_page_interop.py input.vfpack conversion-output
Optional --report NEW.json refuses existing files. Requires visionflow and NumPy.
Split pages share one sample's annotations; this does not imply per-page truth.
"""
import argparse
import hashlib
import json
import sys
from collections import Counter
from pathlib import Path

import numpy as np
import visionflow as vf

SPECIAL = {'VFLOW:Without-Training', 'VFLOW:Hard-Case'}


def require(condition, message):
    if not condition:
        raise AssertionError(message)


def polygon(region):
    p = region.polygon()
    return [np.array([(v.x, v.y) for v in ring], dtype=float).reshape(-1, 2)
            for ring in [p.outer, *p.inners]]


def equivalent(a, b, special=False):
    pa, pb = polygon(a), polygon(b)
    angle = (a.angle().radian - b.angle().radian + np.pi) % (2 * np.pi) - np.pi
    return (a.name() == b.name() and len(pa) == len(pb)
            and (special or (np.isclose(a.score(), b.score(), rtol=0, atol=1e-6)
                            and abs(angle) < 1e-5))
            and all(x.shape == y.shape and np.allclose(x, y, rtol=0, atol=1e-5)
                    for x, y in zip(pa, pb)))


def compare_regions(expected, restored, context, special=False):
    remaining = [restored.at(k) for k in restored.keys()]
    require(len(expected) == len(remaining), context + ': region count differs')
    for region in expected:
        match = next((i for i, r in enumerate(remaining) if equivalent(region, r, special)), None)
        require(match is not None, context + ': name/score/angle/rings/holes differ')
        remaining.pop(match)  # SDK-generated region identifiers need not match.


def verify(source, output):
    report = json.loads((output / 'report.json').read_text(encoding='utf-8'))
    require(report['Success'] and not report['Cancelled'] and not report['Errors'], 'Conversion failed')
    pack = vf.datapack.DataPack(str(source), False, True)
    registered, snapshots = set(), {}
    counts = Counter()
    try:
        ids, rows = pack.sample_ids(), report['Samples']
        require(Counter(r['SampleId'] for r in rows) == Counter(ids), 'Sample index missing/duplicated')
        require(report['TotalSamples'] == report['ConvertedSamples'] == len(ids), 'Report counts differ')
        columns = sorted(pack.label_column_ids())
        tools = {c.rpartition('/')[0] for c in columns} or {''}
        for row in rows:
            sid = row['SampleId']
            require(Path(row['Package']).resolve() == source, f'{sid}: wrong input package')
            info, original = pack.get_image_info(sid), pack.get_image(sid)
            n = original.page_size()
            require(n > 0 and row['Pages'] == info.page_size() == n, f'{sid}: page metadata differs')
            require(row['OriginalPath'] == info.file_path(), f'{sid}: original path differs')
            base = Path(info.file_path().replace('\\', '/')).stem
            images, labels = row['Images'], row['LabelPaths']
            require(images and labels, f'{sid}: missing images/labels')
            require(row['ImagePath'] == images[0]['Path'] and row['Sha256'] == images[0]['Sha256'],
                    f'{sid}: legacy first-image fields differ')
            split = len(images) > 1 or Path(images[0]['Path']).stem == base + '__page-1'
            require(len(images) == (n if split else 1), f'{sid}: wrong output image count')
            require(Counter(p for image in images for p in image['SourcePages']) == Counter(range(1, n + 1)),
                    f'{sid}: source pages missing/duplicated')
            source_labels = {}
            for c in columns:
                column = pack.label_column_const(c)
                label = column.get(sid) if column.has(sid) else None
                source_labels[c] = (label, [] if label is None else [label.at(k) for k in label.keys()])
            used_labels = set()
            for image_index, entry in enumerate(images):
                pages = entry['SourcePages']
                require(pages == ([image_index + 1] if split else list(range(1, n + 1)))
                        and all(type(p) is int for p in pages), f'{sid}: incorrect page order')
                image_path = checked_path(output, entry['Path'], registered, 'source')
                expected_stem = base + (f'__page-{pages[0]}' if split else '')
                require(image_path.stem == expected_stem, f'{sid}: original basename changed')
                if split:
                    extension = '.tif' if int(original.depth(pages[0] - 1)) == 5 else '.png'
                    require(image_path.suffix.lower() == extension, f'{sid}: wrong split extension')
                else:
                    old_ext = Path(info.file_path().replace('\\', '/')).suffix.lower()
                    allowed = {old_ext, '.tif', '.tiff'}
                    if old_ext in {'.jpg', '.jpeg', '.jpe', '.jfif'}:
                        allowed.add('.png')  # Original JPEG name may have been stored losslessly as PNG.
                    require(image_path.suffix.lower() in allowed, f'{sid}: wrong extension')
                require(hashlib.sha256(image_path.read_bytes()).hexdigest().lower() == entry['Sha256'].lower(),
                        f'{sid}: image SHA256 differs')
                decoded = vf.img.Image.FromFile(str(image_path), -1)
                require(decoded.page_size() == len(pages), f'{sid}: exported page count differs')
                for j, p in enumerate(pages):
                    before, after = original.page_at(p - 1), decoded.page_at(j)
                    require(info.channels()[p - 1] == before.channels()
                            and int(info.depth()[p - 1]) == int(before.depth()), f'{sid}: source metadata differs')
                    require((before.width(), before.height()) == (info.image_size().w, info.image_size().h),
                            f'{sid}: source size metadata differs')
                    require((before.width(), before.height(), before.channels(), int(before.depth()),
                             before.to_buffer().to_bytes()) ==
                            (after.width(), after.height(), after.channels(), int(after.depth()),
                             after.to_buffer().to_bytes()), f'{sid}/page-{p}: decoded pixels/format differ')
                    counts['pages'] += 1
                paired = [name for name in labels if Path(name).stem == image_path.stem]
                require(len(paired) == 2 * len(tools), f'{sid}: missing per-image/tool BOTH labels')
                seen_tools = set()
                for name in paired:
                    if Path(name).suffix != '.json':
                        continue
                    js_path = checked_path(output, name, registered, 'label')
                    aq_name = str(Path(name).with_suffix('.aqlabel'))
                    aq_matches = [p for p in paired if Path(p) == Path(aq_name)]
                    require(len(aq_matches) == 1, f'{sid}: missing/duplicate AQLABEL partner')
                    aq_path = checked_path(output, aq_matches[0], registered, 'label')
                    used_labels.update([name, aq_matches[0]])
                    js = json.loads(js_path.read_text(encoding='utf-8'))
                    require((js_path.parent / js['imagePath']).resolve() == image_path,
                            f'{sid}: LabelMe imagePath differs')
                    require((js['imageWidth'], js['imageHeight']) == (original.width(), original.height()),
                            f'{sid}: LabelMe size differs')
                    payload = js['vfpack']['columns']
                    names = [c['Name'] for c in payload]
                    group = {c.rpartition('/')[0] for c in names} or {''}
                    require(len(group) == 1, f'{sid}: mixed tools in label')
                    tool = next(iter(group))
                    require(tool in tools and tool not in seen_tools, f'{sid}: missing/duplicate/unknown tool')
                    seen_tools.add(tool)
                    require(Counter(names) == Counter(c for c in columns if c.rpartition('/')[0] == tool),
                            f'{sid}: missing/unknown annotation columns')
                    expected, special = [], []
                    for c in payload:
                        label, regions = source_labels[c['Name']]
                        require(c['Present'] == (label is not None), f'{sid}: missing-column state differs')
                        if label is not None:
                            require(c['Type'] == label.type(), f'{sid}: label type differs')
                        role = c['Name'].rsplit('/', 1)[-1]
                        if role != 'tagged_polygons':
                            special.extend(r for r in regions if r.name() in SPECIAL)
                            if role == 'truth':
                                expected.extend(r for r in regions if r.name() not in SPECIAL)
                    aq = vf.compatible.Aqlabel(str(aq_path))
                    require(aq.tool_type() in {'Segmentation', 'Detection', 'Classification', 'Location'},
                            f'{sid}: unknown AQLABEL tool type')
                    compare_regions(expected, aq.regions(), f'{sid}/{tool}/truth')
                    # Mask/hardcase protobufs preserve polygon/name, not truth score/angle.
                    compare_regions(special, aq.specific_regions(), f'{sid}/{tool}/special', True)
                    key = (sid, tool)
                    snapshot = (aq.tool_type(), js['shapes'])
                    require(key not in snapshots or snapshots[key] == snapshot,
                            f'{sid}/{tool}: split pages must share equivalent sample annotations')
                    snapshots[key] = snapshot
                    counts['aqlabels'] += 1
                require(seen_tools == tools, f'{sid}: tool labels missing')
                counts['images'] += 1
            require(used_labels == set(labels) and len(labels) == len(used_labels), f'{sid}: unpaired labels')
            counts['samples'] += 1
            print(f'PASS sample {sid}: {n} pages, {len(images)} images, all tools/shared labels')
        actual = {p.resolve() for directory in ['source', 'label'] for p in (output / directory).rglob('*') if p.is_file()}
        require(actual == registered, 'Unreported or missing source/label files')
        return {'success': True, 'sdk_version': pack.sdk_version(), **counts}
    finally:
        pack.close()


def checked_path(root, name, registered, folder):
    path = (root / name).resolve(strict=True)
    require(not Path(name).is_absolute() and path.is_relative_to(root / folder) and path.is_file(),
            'Invalid/missing output path: ' + name)
    require(path not in registered, 'Duplicated output path: ' + name)
    registered.add(path)
    return path


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('input', type=Path)
    parser.add_argument('output', type=Path)
    parser.add_argument('--report', type=Path, help='Optional NEW JSON report; parent must exist.')
    args = parser.parse_args()
    try:
        if args.report and args.report.exists():
            raise FileExistsError(args.report)
        result = verify(args.input.resolve(strict=True), args.output.resolve(strict=True))
        text = json.dumps(result, ensure_ascii=False, indent=2)
        if args.report:
            with args.report.open('x', encoding='utf-8') as handle:
                handle.write(text + '\n')
        print(text)
    except Exception as exc:
        print(f'FAIL: {exc}', file=sys.stderr)
        sys.exit(1)
