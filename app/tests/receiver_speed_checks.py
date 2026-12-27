"""Offline checks for DVZip, batch publication and the confirmation queue."""
import gzip
import json
import os
from pathlib import Path
import random
import sys
import tempfile
import threading
import unittest
from concurrent.futures import ThreadPoolExecutor
from types import SimpleNamespace
from unittest.mock import patch

import cpio
import engine
import sender
import transfer


def archive(members=None):
    if members is None:
        members = [('clip.pvt/clip.jpg', b'photo'), ('clip.pvt/clip.mov', b'video')]
    return gzip.compress(b''.join(cpio.write_archive(
        (name, cpio.FILE_MODE, len(data), 0, [data]) for name, data in members)))


def emit_live_fixture(folder):
    """Hand the real receiver event to the desktop checks, including its identities."""
    folder.mkdir(parents=True, exist_ok=True)
    dest = Path(tempfile.mkdtemp(prefix='pair-', dir=folder))
    (dest / 'clip.mov').write_bytes(b'keep')
    receiver = transfer.StreamExtractor(str(dest), 4096)
    payload = archive()
    for offset in range(0, len(payload), 17):
        receiver.write(payload[offset:offset+17])
    names = receiver.finish()
    def emit(event, **fields):
        (folder / 'stored.json').write_text(json.dumps(dict(event=event, **fields)), encoding='utf-8')
    incoming = engine.Incoming(SimpleNamespace(say=emit), SimpleNamespace(dest=str(dest)))
    incoming.stored(engine.Accepted('live-receipt', 10), names)


class StreamTests(unittest.TestCase):
    def test_block_boundaries_and_reused_source_buffers(self):
        block = transfer.DVZIP_BLOCK_BYTES
        repeated = b'\x00' * block
        variable = random.Random(7925).randbytes(2 * block + 17)
        buf = bytearray(repeated)

        def pieces():
            yield memoryview(buf)
            yield b''
            yield buf[:7]
            yield buf[7:]
            buf[5] = 1
            yield buf
            yield variable[:13]
            yield variable[13:]

        with patch.object(transfer.zlib, 'compress', wraps=transfer.zlib.compress) as pack:
            frames = list(transfer.encode_dvzip(pieces()))
        self.assertEqual(len(frames), 6)
        self.assertEqual(pack.call_count, 5)
        def unpack(frame):
            return frame[4:] if frame[0] & 128 else transfer.zlib.decompress(frame[4:])
        self.assertEqual(b''.join(map(unpack, frames)), repeated * 2 + bytes(buf) + variable)
        self.assertFalse(list(transfer.encode_dvzip([])))

    def test_media_keeps_framing_progress_and_mixed_content(self):
        block = transfer.DVZIP_BLOCK_BYTES
        gen = random.Random(321)
        # High entropy by byte frequency alone, but strongly compressible.
        repeated = gen.randbytes(block // 4) * 12
        payload = gen.randbytes(block * 12) + repeated + b' ' * (block * 3) + gen.randbytes(111)
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            source = root / 'clip.MOV'
            source.write_bytes(payload)
            dest = root / 'saved'
            dest.mkdir()
            files = sender.outgoing([str(source)])
            progress = sender.Progress(len(payload))
            with patch.object(transfer.zlib, 'compress', wraps=transfer.zlib.compress) as pack:
                frames = list(sender.archive_body(files, progress))
            self.assertLess(pack.call_count, len(frames) - 6)
            self.assertEqual(progress.done, sender.archive_bytes(files))
            for frame in frames:
                size = int.from_bytes(frame[:4], 'big') & ~transfer.DVZIP_STORED
                self.assertEqual(size, len(frame) - 4)
                self.assertLessEqual(size, block)
            body = b''.join(frames)
            self.assertLess(len(body), block * 14)
            seen = []
            completed = []
            receiver = transfer.StreamExtractor(str(dest), progress.done, seen.append,
                                                lambda: completed.append(True))
            try:
                # Split a length word and both raw and compressed payloads.
                for start, end in ((0, 1), (1, 3), (3, 153), (153, 8000)):
                    receiver.write(body[start:end])
                for offset in range(8000, len(body), 3097):
                    receiver.write(body[offset:offset + 3097])
                names = receiver.finish()
            finally:
                receiver.abort()
            self.assertEqual(seen, sorted(seen))
            self.assertEqual(seen[-1], progress.done)
            self.assertEqual(completed, [True])
            self.assertEqual(names, [source.name])
            with (dest / names[0]).open('rb') as stored:
                self.assertEqual(transfer.file_identity(stored), names[0].identity)
                self.assertEqual(stored.read(), payload)

    def test_cancelled_media_stops_before_the_next_piece(self):
        class Stop(sender.Watch):
            def checkpoint(self):
                if progress.done >= sender.IO_BLOCK_BYTES:
                    raise sender.Cancelled()

        with tempfile.TemporaryDirectory() as folder:
            source = Path(folder) / 'large.mov'
            source.write_bytes(b'A' * (sender.IO_BLOCK_BYTES * 3))
            files = sender.outgoing([str(source)])
            progress = sender.Progress(source.stat().st_size, Stop())
            with self.assertRaises(sender.Cancelled):
                list(sender.archive_body(files, progress))
            self.assertLess(progress.done, sender.IO_BLOCK_BYTES * 2)
            source.unlink()

    def test_stored_block_budget_and_truncation(self):
        raw = b''.join(cpio.write_archive([('item.bin', cpio.FILE_MODE, 3, 0, [b'abc'])]))
        body = (len(raw) | transfer.DVZIP_STORED).to_bytes(4, 'big') + raw
        for limit, data, expected in ((len(raw) - 1, body, transfer.UploadLimitError),
                                      (len(raw), body[:-1], ValueError)):
            with self.subTest(limit=limit), tempfile.TemporaryDirectory() as folder:
                receiver = transfer.StreamExtractor(folder, limit)
                try:
                    with self.assertRaises(expected):
                        receiver.write(data)
                        receiver.finish()
                finally:
                    receiver.abort()
                self.assertFalse(list(Path(folder).iterdir()))


class BatchTests(unittest.TestCase):
    def test_one_snapshot_includes_ordinary_and_previous_live_names(self):
        members = [('one.pvt/snap.v1.jpg', b'still'), ('one.pvt/snap.v1.mov', b'video'),
                   ('SNAP.v1-2.txt', b'plain'),
                   ('two.pvt/snap.v1.mov', b'next'), ('two.pvt/snap.v1.jpg', b'last')]
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / 'Snap.v1.old').write_bytes(b'keep')
            receiver = transfer.StreamExtractor(folder, 4096)
            try:
                receiver.write(archive(members))
                with patch.object(os, 'listdir', wraps=os.listdir) as scans:
                    names = receiver.finish()
                self.assertEqual(scans.call_count, 1)
            finally:
                receiver.abort()
            self.assertEqual(transfer.live_photos(names), [
                ['snap.v1-1.jpg', 'snap.v1-1.mov'], ['snap.v1-3.jpg', 'snap.v1-3.mov']])
            self.assertEqual((root / 'Snap.v1.old').read_bytes(), b'keep')
            self.assertEqual([(root / name).read_bytes() for name in names], [d for _, d in members])

    def test_real_collision_after_snapshot_preserves_both_originals(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            receiver = transfer.StreamExtractor(folder, 4096)
            publish = receiver._publish

            def collide(temporary, wanted):
                if wanted == 'clip.jpg':
                    (root / wanted).write_bytes(b'other')
                return publish(temporary, wanted)

            try:
                receiver.write(archive())
                with patch.object(receiver, '_publish', side_effect=collide):
                    names = receiver.finish()
            finally:
                receiver.abort()
            self.assertEqual(transfer.live_photos(names), [['clip-1.jpg', 'clip-1.mov']])
            self.assertEqual((root / 'clip.jpg').read_bytes(), b'other')
            self.assertEqual((root / names[0]).read_bytes(), b'photo')
            self.assertEqual((root / names[1]).read_bytes(), b'video')

    def test_names_appear_only_after_complete_validation(self):
        with tempfile.TemporaryDirectory() as folder:
            root = Path(folder)
            (root / 'clip.mov').write_bytes(b'already here')
            receiver = transfer.StreamExtractor(folder, 4096)
            receiver.write(archive())
            self.assertEqual([p.name for p in root.iterdir() if p.suffix != '.part'], ['clip.mov'])
            names = receiver.finish()
            self.assertEqual(list(names), ['clip-1.jpg', 'clip-1.mov'])
            self.assertEqual((root / names[0]).read_bytes(), b'photo')
            self.assertEqual((root / names[1]).read_bytes(), b'video')
            self.assertEqual((root / 'clip.mov').read_bytes(), b'already here')
            self.assertFalse(list(root.glob('*.part')))

    def test_incomplete_compressor_leaves_no_output(self):
        with tempfile.TemporaryDirectory() as folder:
            receiver = transfer.StreamExtractor(folder, 4096)
            receiver.write(archive()[:-5])
            with self.assertRaises(ValueError):
                receiver.finish()
            receiver.abort()
            self.assertFalse(list(Path(folder).iterdir()))

    def test_confirmation_slot_exists_before_notifying_ui(self):
        class Events:
            def say(self, event, **fields):
                if event == 'asked':
                    self.accepted = incoming.answer(fields['id'], True)

        events = Events()
        settings = SimpleNamespace(ask=True, require_offer=False)
        incoming = engine.Incoming(events, settings)
        offer = {'TransferType': {'links': True}, 'Items': ['https://example.invalid/']}
        self.assertIsNotNone(incoming.asked(offer, 'local', lambda: True))
        self.assertTrue(events.accepted)

    def test_only_three_confirmations_are_reserved(self):
        barrier = threading.Barrier(8)
        incoming = engine.Incoming(SimpleNamespace(say=lambda *args, **kwargs: None),
                                   SimpleNamespace(ask=True))

        def reserve(_):
            barrier.wait(timeout=5)
            return incoming._open(None, None, [], 0, True)

        with ThreadPoolExecutor(max_workers=8) as pool:
            accepted = [slot for slot in pool.map(reserve, range(8)) if slot]
        self.assertEqual(len(accepted), 3)
        for slot in accepted:
            self.assertTrue(incoming.answer(slot.key, False))
            self.assertEqual(incoming._decision(slot.key, lambda: False), 'declined')
        self.assertIsNotNone(incoming._open(None, None, [], 0, True))


if __name__ == '__main__':
    if len(sys.argv) == 3 and sys.argv[1] == '--emit-live':
        emit_live_fixture(Path(sys.argv[2]))
    else:
        unittest.main()
