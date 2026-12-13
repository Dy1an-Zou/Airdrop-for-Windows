"""Targeted checks for batch publication and the confirmation queue."""
import gzip
from pathlib import Path
import tempfile
import threading
import unittest
from concurrent.futures import ThreadPoolExecutor
from types import SimpleNamespace

import cpio
import engine
import transfer


def archive():
    members = [('clip.pvt/clip.jpg', b'photo'), ('clip.pvt/clip.mov', b'video')]
    return gzip.compress(b''.join(cpio.write_archive(
        (name, cpio.FILE_MODE, len(data), 0, [data]) for name, data in members)))


class BatchTests(unittest.TestCase):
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
    unittest.main()
