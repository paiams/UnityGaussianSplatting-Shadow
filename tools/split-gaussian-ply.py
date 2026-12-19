#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""Split a binary Gaussian PLY into spatial cells for GaussianSplatStreamingVolume."""

import argparse
from contextlib import ExitStack, contextmanager, suppress
import json
import math
import os
from pathlib import Path
import struct
import tempfile


# Keep in sync with package/Runtime/PLYFileReader.cs.
SCALAR_SIZE = {'float': 4, 'double': 8, 'uchar': 1}
REQUIRED = 'x y z scale_0 scale_1 scale_2 rot_1 rot_2 rot_3 rot_0 f_dc_0 f_dc_1 f_dc_2 opacity'.split()
BATCH_BYTES = 8 * 1024 * 1024
MAX_SPLATS_PER_FILE = 16_000_000  # package/Runtime/GaussianSplatData.cs


def header_line(stream):
    line = stream.readline(4096)
    if not line.endswith(b'\n'):
        raise ValueError('Incomplete PLY header or line too long')
    return line.rstrip(b'\r\n').decode('latin-1')


def read_header(stream):
    if header_line(stream) != 'ply':
        raise ValueError('Invalid PLY magic')
    binary = False
    element = None
    count = None
    properties = {}
    offsets = {}
    stride = 0
    for _ in range(4096):
        line = header_line(stream)
        words = line.split()
        if not words or words[0] in ('comment', 'obj_info'):
            continue
        if words == ['end_header']:
            break
        if words[0] == 'format':
            if binary or line != 'format binary_little_endian 1.0':
                raise ValueError('Expected format binary_little_endian 1.0')
            binary = True
        elif words[0] == 'element' and len(words) == 3:
            element = words[1]
            if not words[2].isdecimal() or int(words[2]) > 2147483647:
                raise ValueError('Invalid PLY element count')
            n = int(words[2])
            if element == 'vertex':
                if count is not None:
                    raise ValueError('Duplicate vertex element')
                count = n
            elif count is None and n:
                raise ValueError('PLY vertices must be the first nonempty element')
        elif words[0] == 'property' and element:
            if element != 'vertex':
                continue
            if len(words) != 3 or words[1] not in SCALAR_SIZE:
                raise ValueError('Unsupported PLY vertex property')
            _, kind, name = words
            if name in properties:
                raise ValueError(f'Duplicate PLY property: {name}')
            properties[name] = kind
            offsets[name] = stride
            stride += SCALAR_SIZE[kind]
        else:
            raise ValueError(f'Invalid PLY header line: {line}')
    else:
        raise ValueError('Missing end_header or too many PLY header lines')
    if not binary or not count:
        raise ValueError('Expected binary_little_endian 1.0 PLY with at least one vertex')
    rest = sum(name.startswith('f_rest_') for name in properties)
    if rest not in (0, 9, 24, 45):
        raise ValueError('PLY SH must contain 0, 9, 24 or 45 properties')
    for name in REQUIRED + [f'f_rest_{i}' for i in range(rest)]:
        if properties.get(name) != 'float':
            raise ValueError(f'Missing float Gaussian PLY property: {name}')
    if os.fstat(stream.fileno()).st_size - stream.tell() < count * stride:
        raise ValueError('Truncated PLY vertex data')
    # Only vertices are split; never copy declarations of faces or other elements.
    fields = ''.join(f'property {kind} {name}\n' for name, kind in properties.items())
    return count, stride, tuple(offsets[c] for c in 'xyz'), fields.encode('latin-1')


def position(row, offsets):
    ox, oy, oz = offsets
    return (struct.unpack_from('<f', row, ox)[0], struct.unpack_from('<f', row, oy)[0],
            struct.unpack_from('<f', row, oz)[0])


def partition(stream, count, stride, offsets, cell_size, scratch):
    # Batch by byte size, not total cell count. Spool first-seen order on disk too,
    # so even a sparse input needs neither a handle nor a resident entry per cell.
    batch_size = max(1, BATCH_BYTES // stride)
    with (scratch / 'cells').open('w', encoding='ascii') as index:
        for start in range(0, count, batch_size):
            cells = {}
            for i in range(start, min(start + batch_size, count)):
                row = stream.read(stride)
                if len(row) != stride:
                    raise ValueError('Truncated PLY vertex data')
                x, y, z = position(row, offsets)
                if not (math.isfinite(x) and math.isfinite(y) and math.isfinite(z)):
                    raise ValueError(f'Non-finite position at vertex {i}')
                cell = (math.floor(x / cell_size), math.floor(y / cell_size), math.floor(z / cell_size))
                if cell not in cells:
                    cells[cell] = bytearray()
                cells[cell].extend(row)
            for (x, y, z), data in cells.items():
                name = f'cell_{x}_{y}_{z}'
                with (scratch / name).open('ab') as raw:
                    if raw.tell() == 0:
                        index.write(name + '\n')
                    raw.write(data)


def write_chunk(raw, stride, offsets, fields, create, prefix, distances):
    count = raw.stat().st_size // stride
    if count > MAX_SPLATS_PER_FILE:
        raise ValueError(f'{raw.name} has {count:,} splats at LOD0, exceeding the Unity limit of '
                         f'{MAX_SPLATS_PER_FILE:,} per file. Reduce --cell-size or thin coincident splats.')
    lower = [math.inf] * 3
    upper = [-math.inf] * 3
    lods = []
    with raw.open('rb') as stream, ExitStack() as files:
        writers = []
        # Nested subsets stop at one record. An Int32 vertex count bounds this
        # to at most 32 open writers, regardless of the number of cells.
        size = count
        for level in range(len(distances) + 1):
            name = f'{raw.name}_lod{level}.ply'
            writer = files.enter_context(create(name, 'xb'))
            writer.write(f'ply\nformat binary_little_endian 1.0\nelement vertex {size}\n'.encode('ascii'))
            writer.write(fields)
            writer.write(b'end_header\n')
            writers.append(writer)
            lods.append({'source': (prefix / name).as_posix(), 'splatCount': size})
            if size == 1 or level == len(distances):
                break
            lods[-1]['maxDistance'] = distances[level]
            size = (size + 1) // 2
        for i in range(count):
            row = stream.read(stride)
            for axis, value in enumerate(position(row, offsets)):
                if value < lower[axis]:
                    lower[axis] = value
                if value > upper[axis]:
                    upper[axis] = value
            for level, writer in enumerate(writers):
                if i % (1 << level):
                    break
                writer.write(row)
    return {'name': raw.name, 'boundsMin': lower, 'boundsMax': upper, 'lods': lods}


@contextmanager
def new_output(output):
    # Claim a new directory, never an existing one. Log exclusive creates on disk
    # so rollback does not remove unrelated files or retain all names in memory.
    output.mkdir(parents=True)
    try:
        with tempfile.TemporaryFile(mode='w+', dir=output, encoding='ascii') as created:
            def create(name, mode, **kwargs):
                path = output / name
                handle = path.open(mode, **kwargs)
                try:
                    created.write(name + '\n')
                except BaseException:
                    handle.close()
                    path.unlink()
                    raise
                return handle

            try:
                yield create
            except BaseException:
                created.seek(0)
                for line in created:
                    (output / line.strip()).unlink(missing_ok=True)
                raise
    except BaseException:
        with suppress(OSError):  # Leave any unrelated files intact.
            output.rmdir()
        raise


def split(source, output, cell_size, distances, streaming_assets):
    prefix = output.resolve()
    if streaming_assets is not None:
        prefix = prefix.relative_to(streaming_assets.resolve())
    with source.open('rb') as stream:
        count, stride, offsets, fields = read_header(stream)
        with new_output(output) as create, tempfile.TemporaryDirectory(dir=output) as temp:
            scratch = Path(temp)
            partition(stream, count, stride, offsets, cell_size, scratch)
            chunks = assets = 0
            with (scratch / 'cells').open(encoding='ascii') as index, \
                    create('manifest.json', 'x', encoding='utf-8', newline='\n') as manifest:
                manifest.write('{"version": 1, "chunks": [\n')
                for line in index:
                    raw = scratch / line.strip()
                    chunk = write_chunk(raw, stride, offsets, fields, create, prefix, distances)
                    raw.unlink()
                    if chunks:
                        manifest.write(',\n')
                    manifest.write(json.dumps(chunk, allow_nan=False))
                    chunks += 1
                    assets += len(chunk['lods'])
                manifest.write('\n]}\n')
    print(f'{count} splats, {chunks} chunks, {assets} PLY files: {output / "manifest.json"}')


def float32(value):
    return struct.unpack('<f', struct.pack('<f', value))[0]


def positive_float(text):
    # Reject values that would overflow or round to zero in Unity.
    value = float(text)
    try:
        single = float32(value)
    except OverflowError:
        single = math.inf
    if not math.isfinite(single) or single <= 0:
        raise argparse.ArgumentTypeError('expected a positive, finite 32-bit float')
    return value


def main():
    parser = argparse.ArgumentParser(
        description=__doc__,
        epilog='Example: %(prog)s room.ply StreamingAssets/room --cell-size 4 '
               '--lod-distance 10 25 --streaming-assets StreamingAssets')
    parser.add_argument('input', type=Path, help='binary little-endian Gaussian PLY')
    parser.add_argument('output', type=Path, help='new directory for PLY files and manifest.json')
    parser.add_argument('--cell-size', type=positive_float, required=True, metavar='SIZE',
                        help='positive cubic cell width in local units')
    parser.add_argument('--lod-distance', type=positive_float, required=True, nargs='+', action='extend',
                        metavar='D', help='increasing world distances; keep every second record '
                        'per cell at each step, stopping at one. Last LOD is unlimited')
    parser.add_argument('--streaming-assets', type=Path, metavar='ROOT',
                        help='write sources relative to this root (default: absolute paths)')
    args = parser.parse_args()
    # Unity stores maxDistance as a float, not the double used for offline grid math.
    cutoffs = [float32(d) for d in args.lod_distance]
    if any(a >= b for a, b in zip(cutoffs, cutoffs[1:])):
        parser.error('--lod-distance values must be strictly increasing at 32-bit precision')
    try:
        split(args.input, args.output, args.cell_size, args.lod_distance, args.streaming_assets)
    except (ValueError, OSError) as error:
        parser.error(str(error))


if __name__ == '__main__':
    main()
