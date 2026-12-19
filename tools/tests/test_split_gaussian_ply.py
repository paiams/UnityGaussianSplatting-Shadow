# SPDX-License-Identifier: MIT
import json
from pathlib import Path
import runpy
import struct
import subprocess
import sys
import tempfile
import unittest
from unittest.mock import patch


SCRIPT = Path(__file__).resolve().parents[1] / 'split-gaussian-ply.py'
# Unaligned, out-of-order XYZ with additional fields of all supported types.
FIELDS = ['uchar label', 'float z', 'double weight', 'float x', 'float nx', 'float y']
FIELDS += ['float ' + name for name in (
    'opacity', 'rot_3', 'rot_2', 'rot_1', 'rot_0', 'scale_0', 'scale_1', 'scale_2',
    'f_dc_0', 'f_dc_1', 'f_dc_2')]


def properties(rest):
    return ['property ' + name for name in FIELDS] + [
        f'property float f_rest_{i}' for i in reversed(range(rest))]


def vertex(label, x, y, z, rest=9):
    return struct.pack(f'<Bfdfff11f{rest}f', label, z, label + 0.125, x, -0.0, y,
                       -2, 0, 0, 0, 1, -1, -1, -1, 0.1, 0.2, 0.3, *range(rest))


def ply(rows, rest=9):
    header = ['ply', 'format binary_little_endian 1.0', 'comment test', 'obj_info test',
              'element edge 0', f'element vertex {len(rows)}', *properties(rest),
              'element face 1', 'property list uchar int vertex_indices', 'end_header']
    return ('\r\n'.join(header) + '\r\n').encode('ascii') + b''.join(rows) + b'\x00'


class SplitPlyTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name).resolve()
        self.source = self.root / 'source.ply'
        self.output = self.root / 'split'

    def run_cli(self, *args):
        return subprocess.run([sys.executable, str(SCRIPT), self.source, self.output, *args],
                              capture_output=True, text=True)

    def split(self, *args):
        result = self.run_cli('--cell-size', '2', '--lod-distance', '10', *args)
        self.assertEqual(result.returncode, 0, result.stderr)
        manifest = json.loads((self.output / 'manifest.json').read_text(encoding='utf-8'))
        self.assertEqual(manifest['version'], 1)
        chunks = manifest['chunks']
        self.assertEqual(len({c['name'] for c in chunks if c['name']}), len(chunks))
        return chunks

    def assert_ply(self, path, lod, rows, rest=9):
        self.assertEqual(lod['splatCount'], len(rows))
        with path.open('rb') as stream:
            lines = []
            for line in stream:
                lines.append(line.decode('ascii').strip())
                if lines[-1] == 'end_header':
                    break
            self.assertEqual(lines, ['ply', 'format binary_little_endian 1.0',
                                     f'element vertex {len(rows)}', *properties(rest), 'end_header'])
            self.assertEqual(stream.read(), b''.join(rows))

    def test_round_trip_interleaved_cells(self):
        a = [vertex(1, -2, 0, 1), vertex(2, -0.25, 1, 0), vertex(3, -1, 0, 0)]
        b = [vertex(4, 0, -0.5, 2), vertex(5, 1, -2, 3)]
        original = ply([b[0], a[0], a[1], b[1], a[2]])
        self.source.write_bytes(original)
        chunks = self.split()
        self.assertEqual(self.source.read_bytes(), original)
        self.assertEqual(len(chunks), 2)
        expected = {(-2, 0, 0): ([-0.25, 1, 1], a), (0, -2, 2): ([1, -0.5, 3], b)}
        for chunk in chunks:
            upper, rows = expected.pop(tuple(chunk['boundsMin']))
            self.assertEqual(chunk['boundsMax'], upper)
            full, coarse = chunk['lods']
            self.assertEqual(full['maxDistance'], 10)
            self.assertNotIn('maxDistance', coarse)
            for lod, subset in [(full, rows), (coarse, rows[::2])]:
                path = Path(lod['source'])
                self.assertTrue(path.is_absolute())
                self.assertEqual(path.parent, self.output)
                self.assert_ply(path, lod, subset)

    def test_progressive_lods_and_deterministic_streaming_assets_paths(self):
        rows = [vertex(i, i / 8, 0, 0, 24) for i in range(7)]
        self.source.write_bytes(ply(rows, 24))
        snapshots = []
        for directory in ('first', 'second'):
            root = self.root / directory / 'StreamingAssets'
            self.output = root / 'some folder' / 'scene'
            chunk, = self.split('--lod-distance', '25', '50', '--streaming-assets', root)
            self.assertEqual([lod.get('maxDistance') for lod in chunk['lods']], [10, 25, 50, None])
            for level, lod in enumerate(chunk['lods']):
                self.assertTrue(lod['source'].startswith('some folder/scene/'))
                self.assert_ply(root / lod['source'], lod, rows[::2**level], 24)
            snapshots.append({path.name: path.read_bytes() for path in self.output.iterdir()})
        self.assertEqual(snapshots[0], snapshots[1])

    def test_singletons_have_only_one_unlimited_lod(self):
        rows = [vertex(1, -0.25, 0, 0, 0), vertex(2, 0, 0, 0, 0),
                vertex(3, 0, 2, 0, 0), vertex(4, 0, 0, -2.25, 0)]
        self.source.write_bytes(ply(rows, 0))
        chunks = self.split()
        self.assertEqual(len(chunks), len(rows))
        for chunk, row in zip(chunks, rows):
            lod, = chunk['lods']
            self.assertNotIn('maxDistance', lod)
            self.assertEqual(chunk['boundsMin'], chunk['boundsMax'])
            self.assert_ply(Path(lod['source']), lod, [row], 0)

    def test_revisited_cells_across_batches_keep_input_order(self):
        a = vertex(1, 0, 0, 0, 45)
        b = vertex(2, 2, 0, 1, 45)
        c = vertex(3, 1, 0, 0, 45)
        self.source.write_bytes(ply([a, b] * 18000 + [c, b], 45))
        first, second = self.split()
        for chunk, rows in [(first, [a] * 18000 + [c]), (second, [b] * 18001)]:
            for level, lod in enumerate(chunk['lods']):
                self.assert_ply(Path(lod['source']), lod, rows[::2**level], 45)

    def test_unity_limit_applies_per_cell_not_per_input(self):
        split = runpy.run_path(str(SCRIPT))['split']
        a, b = vertex(1, 2, 0, 0), vertex(2, 0, 0, 0)
        # Scale the limit down and spool one vertex per batch to revisit each cell.
        with patch.dict(split.__globals__, MAX_SPLATS_PER_FILE=2, BATCH_BYTES=len(a)):
            original = ply([a, b, b, b])
            self.source.write_bytes(original)
            with self.assertRaisesRegex(ValueError, 'cell_0_0_0.*--cell-size'):
                split(self.source, self.output, 2, [10], None)
            self.assertFalse(self.output.exists())  # Roll back the first, valid cell too.
            self.assertEqual(self.source.read_bytes(), original)

            self.source.write_bytes(ply([a, b, a, b]))
            split(self.source, self.output, 2, [10], None)
            manifest = json.loads((self.output / 'manifest.json').read_text(encoding='utf-8'))
            self.assertEqual([[lod['splatCount'] for lod in c['lods']] for c in manifest['chunks']],
                             [[2, 1], [2, 1]])
        self.assertEqual(split.__globals__['MAX_SPLATS_PER_FILE'], 16_000_000)

    def assert_rejected(self, data, *args):
        self.source.write_bytes(data)
        result = self.run_cli('--cell-size', '2', '--lod-distance', '10', *args)
        self.assertNotEqual(result.returncode, 0, result.stdout)
        self.assertIn('error:', result.stderr)
        self.assertNotIn('Traceback', result.stderr)
        self.assertEqual(self.source.read_bytes(), data)
        self.assertFalse(self.output.exists())

    def test_invalid_headers_and_truncated_data(self):
        data = ply([vertex(1, 0, 0, 0)])
        for old, new in [
            (b'ply', b'not_ply'), (b'binary_little_endian', b'ascii'),
            (b'binary_little_endian', b'binary_big_endian'), (b'edge 0', b'edge 1'),
            (b'vertex 1', b'vertex 0'), (b'vertex 1', b'vertex -1'),
            (b'vertex 1', b'vertex 2147483648'), (b'face 1', b'vertex 1'),
            (b'float y', b'double y'), (b'float opacity', b'float x'),
            (b'float rot_3', b'float rotation'), (b'uchar label', b'int label'),
            (b'double weight', b'list uchar float values'), (b'f_rest_0', b'f_rest_9'),
            (b'f_rest_1', b'extra'), (b'float f_rest_2', b'double f_rest_2'),
            (b'comment test', b'comment ' + b'a' * 4096),
            (b'comment test', b'\n' * 4096), (b'end_header', b'comment missing end'),
        ]:
            with self.subTest(field=old, replacement=new[:32]):
                self.assert_rejected(data.replace(old, new, 1))
        self.assert_rejected(data[:-2])  # Remove the face and the last byte of the vertex.

    def test_nonfinite_positions_clean_up_partial_output(self):
        first = vertex(1, 0, 0, 0)
        for xyz in [(float('nan'), 0, 0), (0, float('inf'), 0), (0, 0, -float('inf'))]:
            with self.subTest(xyz=xyz):
                self.output = self.root / str(xyz)
                self.assert_rejected(ply([first, vertex(2, *xyz)]))

    def test_invalid_grid_distances_and_root(self):
        data = ply([vertex(1, 0, 0, 0), vertex(2, 1, 0, 0)])
        for index, args in enumerate([
            ('--cell-size', '0'), ('--cell-size', '-1'), ('--cell-size', 'inf'),
            ('--lod-distance', 'nan'), ('--lod-distance', '1e40'),
            ('--lod-distance', '10'), ('--lod-distance', '5'),
            ('--streaming-assets', self.root / 'elsewhere'),
        ]):
            with self.subTest(args=args):
                self.output = self.root / f'invalid_{index}'
                self.assert_rejected(data, *args)

    def test_distances_must_remain_distinct_in_unity(self):
        data = ply([vertex(i, 0, 0, 0) for i in range(4)])
        # The first cutoff is 10. The next number rounds back to 10 as a float32.
        self.assert_rejected(data, '--lod-distance', '10.0000001')
        chunk, = self.split('--lod-distance', '10.000001')
        self.assertEqual(len(chunk['lods']), 3)

    def test_refuses_any_existing_output(self):
        data = ply([vertex(1, 0, 0, 0)])
        self.source.write_bytes(data)
        self.output.mkdir()
        for marker in (None, self.output / 'manifest.json', self.source):
            if marker == self.source:
                self.output = self.source
            elif marker:
                marker.write_bytes(b'keep me')
            result = self.run_cli('--cell-size', '2', '--lod-distance', '10')
            self.assertNotEqual(result.returncode, 0)
            self.assertEqual(self.source.read_bytes(), data)
            if self.output.is_dir():
                self.assertEqual(list(self.output.iterdir()), [marker] if marker else [])
                if marker:
                    self.assertEqual(marker.read_bytes(), b'keep me')

    def test_write_failure_removes_only_owned_files(self):
        self.source.write_bytes(ply([vertex(1, 0, 0, 0), vertex(2, 1, 0, 0)]))
        split = runpy.run_path(str(SCRIPT))['split']
        marker = self.output / 'unrelated.txt'

        def fail_write(*args, **kwargs):
            marker.write_bytes(b'keep me')
            raise OSError('simulated write failure')

        with patch.object(json, 'dumps', fail_write), self.assertRaisesRegex(OSError, 'simulated'):
            split(self.source, self.output, 2, [10], None)
        self.assertEqual(list(self.output.iterdir()), [marker])
        self.assertEqual(marker.read_bytes(), b'keep me')


if __name__ == '__main__':
    unittest.main()
