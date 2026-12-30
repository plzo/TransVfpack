"""Audit image compatibility using a locally installed official VisionFlow SDK.

Maintenance tool, not an application dependency. Run with Python -I:
  python -I scripts/verify_image_formats.py <new-output-directory> <FramePort.Cli.exe>

Creates only synthetic images in a new directory, converts a generated vfpack,
then independently compares every successfully exported page through the SDK.
Unsupported cases are recorded, not presented as passing compatibility tests.
"""
import argparse
import hashlib
import json
import subprocess
import sys
from pathlib import Path

import numpy as np
import visionflow as vf


DEPTHS = {0: vf.img.Image.kDepthU8, 2: vf.img.Image.kDepthU16, 5: vf.img.Image.kDepthF32}


def image_of(depth, channels, offset=0):
    y, x = np.indices((9, 13))
    values = (x * 13 + y * 29 + offset) % 230
    if channels > 1:
        values = np.stack([(values + c * 41) % 250 for c in range(channels)], axis=-1)
    array = (values.astype(np.uint8) if depth == 0 else
             (values * 257).astype(np.uint16) if depth == 2 else
             (values / 10 - 5).astype(np.float32))
    image = vf.img.Image()
    image.from_buffer(vf.Buffer.FromBytes(array.tobytes()), 9, 13, channels, DEPTHS[depth])
    return image


def multi_image(depth, channels, pages):
    image = vf.img.Image()
    image.from_batch([image_of(depth, channels, i * 19) for i in range(pages)])
    return image


def run(root, executable):
    root.mkdir(parents=True, exist_ok=False)
    pack_path = root / 'sdk-format-matrix.vfpack'
    pack = vf.datapack.DataPack(str(pack_path), True)
    pack.extra_fields()['from-tool_type_map'] = json.dumps({'segment': 'Segmentation'})
    pack.label_column('segment/truth')
    cases = []

    def add(name, image, storage_ext='', reload_before_pack=False):
        row = {'name': name, 'pages': image.page_size(), 'storage_extension': storage_ext,
               'source_depths': [int(image.depth(i)) for i in range(image.page_size())],
               'source_channels': [image.channels(i) for i in range(image.page_size())]}
        try:
            data = image.dump(storage_ext)
            if reload_before_pack:
                # Some encoders (e.g. BMP) discard alpha. A real import records
                # metadata from the decoded file, not from the pre-encoding array.
                image = vf.img.Image.Load(data)
            row['declared_depths'] = [int(image.depth(i)) for i in range(image.page_size())]
            row['declared_channels'] = [image.channels(i) for i in range(image.page_size())]
            info = vf.datapack.ImageInfo()
            info.set_file_path('D:/format-audit/' + name)
            info.set_image_size(vf.geometry.Size2f(13, 9))
            info.set_channels_and_depth(row['declared_channels'], [image.depth(i) for i in range(image.page_size())])
            info.set_image_fingerprint('format-audit-' + str(len(cases)))
            info.set_thumbnail_image(image.page_at(0))
            sid = pack.create_sample(info)
            pack.set_image(sid, data)
            label = vf.datapack.Label()
            label.set_type('visionflow::props::PolygonRegionList')
            pack.label_column('segment/truth').set(sid, label)
            row['sample_id'] = sid
        except Exception as exc:
            row['sdk_generation_error'] = str(exc)
        cases.append(row)

    try:
        for extension in ['png', 'jpg', 'bmp', 'tif']:
            for channels in [1, 3, 4]:
                if extension == 'jpg' and channels == 4:
                    continue
                add(f'{extension}_u8_c{channels}.{extension}', image_of(0, channels), '.' + extension)
        add('jpg_original_png_storage.jpg', image_of(0, 3), '.png')
        for depth in [2, 5]:
            for channels in [1, 3, 4]:
                add(f'tif_d{depth}_c{channels}.tif', image_of(depth, channels))
        for depth in [0, 2, 5]:
            add(f'two_pages_d{depth}.tif', multi_image(depth, 1, 2))
            if depth != 5:
                add(f'two_pages_original_png_d{depth}.png', multi_image(depth, 1, 2))
        add('three_pages_color.png', multi_image(0, 3, 3))
        for channels in [1, 3, 4]:
            add(f'png_u16_c{channels}.png', image_of(2, channels))
            add(f'bmp_original_png_storage_c{channels}.bmp', image_of(0, channels), '.png')
        add('bmp_alpha_decoded_before_pack.bmp', image_of(0, 4), '.bmp', True)
        add('two_pages_gray8.aqimg', multi_image(0, 1, 2))
        add('two_pages_gray16.aqimg', multi_image(2, 1, 2))
        add('two_pages_color8.aqimg', multi_image(0, 3, 2))
        add('two_pages_color8.tif', multi_image(0, 3, 2))
        add('four_pages_gray8.tif', multi_image(0, 1, 4))
    finally:
        pack.close()

    output = root / 'converted'
    process = subprocess.run([str(executable), 'convert', str(pack_path), str(output), 'both'],
                             stdout=subprocess.PIPE, stderr=subprocess.STDOUT, check=False)
    (root / 'conversion.log').write_bytes(process.stdout)
    report = json.loads((output / 'report.json').read_text(encoding='utf-8'))
    success = {s['SampleId']: s for s in report['Samples']}
    errors = {}
    for issue in report['Errors']:
        errors.setdefault(issue['SampleId'], []).append(issue['Message'])
    source = vf.datapack.DataPack(str(pack_path), False, True)
    verified = failures = 0
    try:
        for case in cases:
            sid = case.get('sample_id')
            if sid is None:
                continue
            original = source.get_image(sid)
            actual_channels = [original.channels(i) for i in range(original.page_size())]
            actual_depths = [int(original.depth(i)) for i in range(original.page_size())]
            case['stored_channels'] = actual_channels
            case['stored_depths'] = actual_depths
            case['metadata_matches_encoded_image'] = (actual_channels == case['declared_channels'] and
                                                       actual_depths == case['declared_depths'])
            if sid not in success:
                case['status'] = 'unsupported'
                case['errors'] = errors.get(sid, ['No converted sample was reported.'])
                continue
            sample = success[sid]
            try:
                exported = vf.img.Image.FromFile(str(output / sample['ImagePath']), -1)
                if exported.page_size() != original.page_size():
                    raise AssertionError('Page count changed.')
                for i in range(original.page_size()):
                    before, after = original.page_at(i), exported.page_at(i)
                    if (before.channels(), int(before.depth()), before.to_buffer().to_bytes()) != (
                            after.channels(), int(after.depth()), after.to_buffer().to_bytes()):
                        raise AssertionError(f'Page {i}: channels, bit depth or pixel values changed.')
                labels = [output / name for name in sample['LabelPaths']]
                if not all(label.exists() for label in labels) or len(labels) != 2:
                    raise AssertionError('Missing paired annotation files.')
                labelme = json.loads(next(p for p in labels if p.suffix == '.json').read_text(encoding='utf-8'))
                if (next(p for p in labels if p.suffix == '.json').parent / labelme['imagePath']).resolve() != (output / sample['ImagePath']).resolve():
                    raise AssertionError('LabelMe imagePath does not reference the corresponding image.')
                case['status'] = 'verified'
                verified += 1
            except Exception as exc:
                case['status'] = 'verification_failed'
                case['verification_error'] = str(exc)
                failures += 1
        sdk_version = source.sdk_version()
    finally:
        source.close()
    result = {'sdk_version': sdk_version, 'converter_exit_code': process.returncode,
              'generated_samples': report['TotalSamples'], 'converted_samples': report['ConvertedSamples'],
              'independently_verified': verified, 'verification_failures': failures,
              'pack_sha256': hashlib.sha256(pack_path.read_bytes()).hexdigest(), 'cases': cases}
    (root / 'format-audit.json').write_text(json.dumps(result, ensure_ascii=False, indent=2), encoding='utf-8')
    for case in cases:
        print(case.get('sample_id', 'SDK-FAIL'), case['name'], case.get('status', 'generation_failed'),
              '; '.join(case.get('errors', [])))
    print(f"Generated {result['generated_samples']}; converted {result['converted_samples']}; "
          f"verified {verified}; pixel/association verification failures {failures}.")
    print(root / 'format-audit.json')
    return 2 if failures else 1 if not report['Success'] else 0


if __name__ == '__main__':
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument('output_directory', type=Path, help='A new directory; existing directories are refused.')
    parser.add_argument('converter', type=Path, help='Path to the actual FramePort.Cli.exe to audit.')
    args = parser.parse_args()
    executable = args.converter.resolve(strict=True)
    sys.exit(run(args.output_directory.resolve(), executable))
