# SPDX-License-Identifier: MIT
"""Checks for the desktop's private engine and its on-disk handoff."""
import contextlib
import io
import json
from pathlib import Path
import plistlib
import sys
import tempfile
import threading
from types import SimpleNamespace
import unittest
from unittest.mock import patch

import cpio
import engine
import receiver
import sender
import transfer


class RepairTests(unittest.TestCase):
    def setUp(self):
        self.sink = io.StringIO()
        self.events = engine.Events(self.sink)
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.folder = Path(tmp.name)

    def messages(self):
        return [json.loads(line) for line in self.sink.getvalue().splitlines()]

    def test_open_handle_identity_matches_desktop(self):
        cmd = json.loads(Path(self.handoff).read_text(encoding='utf-8'))
        files = sender.outgoing(cmd['files'], cmd['identities'])
        self.assertEqual(b''.join(sender._blocks(files[0])), b'again')
        self.assertEqual(files[0].identity, cmd['identities'][0])

    def test_cancel_and_upload_receipt_order(self):
        from unittest.mock import MagicMock
        for point, expected in [('connect', 'cancelled'), ('ask', 'cancelled'),
                                ('stream', 'cancelled'), ('receipt', 'sent'),
                                ('after', 'sent'), ('close', 'sent'), ('timeout', 'unknown'),
                                ('disconnect', 'unknown'), ('rejected', 'refused')]:
            with self.subTest(point=point):
                path = self.folder / 'note.txt'
                path.write_bytes(b'data')
                files = sender.outgoing([str(path)])
                watch = engine.SendWatch(self.events, point, sender.archive_bytes(files))
                sending = engine.Sending(self.events, SimpleNamespace(name='PC'), None, None)
                connection = MagicMock()
                if point == 'connect':
                    connection.connect.side_effect = watch.cancel
                def ask(*args):
                    if point == 'ask':
                        watch.cancel()
                    return 200, plistlib.dumps({}, fmt=plistlib.FMT_BINARY)
                def upload(*args, **kwargs):
                    if point == 'stream':
                        watch.cancel()
                    list(kwargs['body'])
                def response():
                    if point == 'receipt':
                        watch.cancel()
                        connection.sock.shutdown.assert_not_called()
                    if point == 'timeout':
                        raise TimeoutError()
                    if point == 'disconnect':
                        watch.cancel(stopping=True)
                        raise ConnectionError()
                    return SimpleNamespace(status=422 if point == 'rejected' else 200, read=lambda: b'')
                connection.request.side_effect = upload
                connection.getresponse.side_effect = response
                if point == 'after':
                    connection.close.side_effect = lambda: watch.cancel(stopping=True)
                if point == 'close':
                    connection.close.side_effect = OSError('peer closed after receipt')
                warning = self.assertLogs(level='WARNING') if point == 'rejected' else contextlib.nullcontext()
                with warning, patch.object(sender, 'Connection', return_value=connection), patch.object(sender, 'post_plist', ask):
                    sending._run(watch, engine.Peer('::1', 1), files, 0)
                states = [m['state'] for m in self.messages() if m['id'] == point]
                self.assertEqual(states[-1], expected)
                self.assertEqual(sum(s in ('sent', 'unknown', 'refused', 'cancelled', 'failed') for s in states), 1)
                self.assertEqual('finishing' in states, expected != 'cancelled')

    def test_replaced_before_command(self):
        path = self.folder / 'input.txt'
        path.write_bytes(b'one')
        original, = sender.outgoing([str(path)])
        path.rename(self.folder / 'other.txt')
        path.write_bytes(b'two')
        with self.assertRaises(sender.Unsendable) as refused:
            sender.outgoing([str(path)], [original.identity])
        self.assertEqual(refused.exception.kind, 'changed')

    @unittest.skipUnless(sys.platform == 'win32', 'Windows share semantics')
    def test_upload_keeps_its_own_read_lock(self):
        path = self.folder / 'stream.txt'
        path.write_bytes(b'a' * (sender.IO_BLOCK_BYTES + 7))
        queued, = sender.outgoing([str(path)])
        blocks = sender._blocks(queued)
        try:
            self.assertEqual(len(next(blocks)), sender.IO_BLOCK_BYTES)
            with self.assertRaises(PermissionError):
                path.write_bytes(b'b' * (sender.IO_BLOCK_BYTES + 7))
            self.assertEqual(b''.join(blocks), b'a' * 7)
        finally:
            blocks.close()
        path.write_bytes(b'after')

    def test_replaced_after_offer(self):
        path = self.folder / 'input.txt'
        path.write_bytes(b'one')
        offered, = sender.outgoing([str(path)])
        path.rename(self.folder / 'other.txt')
        path.write_bytes(b'two')
        with self.assertRaises(sender.FileChanged):
            next(sender._blocks(offered))

    def test_file_limit(self):
        path = self.folder / 'limit.txt'
        path.write_bytes(b'12345')
        with patch.object(cpio, 'MAX_PORTABLE_BYTES', 5):
            try:
                accepted, = sender.outgoing([str(path)])
            except sender.Unsendable as error:
                self.fail(f'A file exactly at the member limit was rejected: {error.kind}')
            self.assertEqual(accepted.size, 5)
        with patch.object(cpio, 'MAX_PORTABLE_BYTES', 4):
            with self.assertRaises(sender.Unsendable) as refused:
                sender.outgoing([str(path)])
            self.assertEqual(refused.exception.kind, 'too_large')
        self.assertEqual(cpio.MAX_PORTABLE_BYTES, (1 << 33) - 1)
        ok = sender.Outgoing('unused', 'ok.txt', (1 << 33) - 1, 0)
        self.assertGreater(sender.archive_bytes([ok]), 1 << 33)

    def test_archive_error_is_per_send(self):
        looking = SimpleNamespace(peer=lambda key: SimpleNamespace(address='::1', port=0))
        sending = engine.Sending(self.events, None, looking, None)
        control = SimpleNamespace(sending=sending, scope=0, events=self.events)
        command = dict(do='send', peer='fixture', id='too-large', files=['a.txt'])
        invalid = sender.Outgoing('unused', 'big.txt', 1 << 33, 0)
        with patch.object(sender, 'outgoing', return_value=[invalid]):
            self.assertTrue(engine.Engine.handle(control, command))
        self.assertEqual(self.messages()[-1]['reason'], 'too_large')
        self.assertFalse(sending._watches)
        control.scope = None
        self.assertTrue(engine.Engine.handle(control, dict(command, id='next')))
        self.assertEqual(self.messages()[-1]['reason'], 'gone')

    def ask(self, count):
        settings = SimpleNamespace(ask=False, require_offer=True, dest=str(self.folder), redact=True)
        watcher = engine.Incoming(self.events, settings)
        server = SimpleNamespace(settings=settings, watcher=watcher, ask_gate=receiver.AskGate())
        answers = []
        handler = SimpleNamespace(server=server, client_address=('::1', 0), sender_left=lambda: False,
                                  identity_plist=lambda: b'', answer=lambda _: answers.append(200),
                                  reject=lambda code, _: answers.append(code))
        body = plistlib.dumps(dict(TransferType=dict(links=True), SenderComputerName='Private Device',
                                    Items=[f'https://example.invalid/secret-{n}' for n in range(count)]))
        with self.assertLogs(level='INFO') as log:
            receiver.Handler.handle_ask(handler, body)
        self.assertNotIn('Private Device', str(log.output))
        self.assertNotIn('secret-', str(log.output))
        self.assertEqual(len(answers), 1)
        self.assertFalse(watcher._waiting)
        return answers[0]

    def test_link_limit(self):
        self.assertEqual(self.ask(17), 413)
        self.assertEqual([m['event'] for m in self.messages()], ['link_limit'])
        self.assertEqual(list(self.folder.iterdir()), [])
        self.assertEqual(self.ask(16), 200)
        self.assertEqual(len(list(self.folder.glob('*.url'))), 16)
        terminal = self.messages()[-1]
        self.assertEqual(terminal['event'], 'stored')
        self.assertEqual(len(terminal['identities']), 16)
        for name, identity in zip(terminal['names'], terminal['identities']):
            with (self.folder / name).open('rb') as stream:
                self.assertEqual(identity, sender.file_identity(stream))

    def test_first_link_failure_ends_request(self):
        with patch.object(transfer, 'store_link', side_effect=OSError('unavailable')):
            self.assertEqual(self.ask(2), 507)
        offered, answered, terminal = self.messages()
        self.assertEqual((offered['id'], answered['id']), (terminal['id'], terminal['id']))
        self.assertEqual((terminal['event'], terminal['total'], terminal['names']), ('link_failed', 2, []))

    def test_partial_link_failure_records_only_completed_files(self):
        save = transfer.store_link
        def second_fails(url, folder):
            if url.endswith('-1'):
                raise OSError('full')
            return save(url, folder)
        with patch.object(transfer, 'store_link', side_effect=second_fails):
            self.assertEqual(self.ask(3), 507)
        terminal = self.messages()[-1]
        self.assertEqual((terminal['event'], terminal['total']), ('link_failed', 3))
        self.assertEqual(terminal['names'], [p.name for p in self.folder.iterdir()])
        self.assertEqual(len(terminal['names']), 1)

    def test_publication_cannot_bind_a_replacement(self):
        write_mark = transfer.mark_as_downloaded
        def switch_before_notice(path):
            target = Path(path)
            original = target.with_suffix('.moved')
            target.rename(original)
            target.write_bytes(b'x' * original.stat().st_size)
            write_mark(path)
        with patch.object(transfer, 'mark_as_downloaded', side_effect=switch_before_notice):
            self.assertEqual(self.ask(1), 200)
        self.assertEqual(self.messages()[-1]['identities'], [None])

    def test_link_write_failure_removes_incomplete_file(self):
        name = 'empty.url'
        target = self.folder / name
        target.touch()
        with patch.object(transfer, 'open_new', return_value=(name, target.open('rb'))):
            with self.assertRaises(OSError):
                transfer.store_link('https://example.invalid/', self.folder)
        self.assertFalse(target.exists())

    def test_discovery_recovers_on_second_attempt(self):
        looking = engine.Looking(self.events, None, None)
        looking.link(1)
        running = threading.Event()
        def poll():
            running.set()
            looking._stop.wait(0.01)
        browser = SimpleNamespace(poll=poll, close=lambda: None, instances=SimpleNamespace(devices=lambda _: {}))
        beacon = contextlib.nullcontext(SimpleNamespace(on=False, said='test'))
        with patch.object(engine.mdns, 'Browser', side_effect=[OSError('offline'), browser]), \
                patch.object(sender, 'Beacon', return_value=beacon):
            try:
                with self.assertLogs(level='WARNING'):
                    looking.look(True)
                    looking._thread.join(3)
                looking.look(True)
                self.assertTrue(running.wait(3))
                self.assertEqual([m['on'] for m in self.messages()], [False, True])
            finally:
                looking.look(False)

    def test_reconnect_waits_for_the_desktop(self):
        looking = engine.Looking(self.events, None, {})
        with patch.object(looking, '_begin') as begin:
            looking.link(1)
            looking.look(True)
            looking.link(None)
            looking.link(2)
            self.assertEqual(begin.call_count, 1)
            self.assertFalse(looking.wanted.is_set())
            looking.look(True)
            self.assertEqual(begin.call_count, 2)
            looking.look(False)

    def test_discovery_can_retry_immediately(self):
        looking = engine.Looking(self.events, None, None)
        looking.link(1)
        with patch.object(engine.mdns, 'Browser', side_effect=OSError('offline')) as create:
            with self.assertLogs(level='WARNING'):
                for _ in range(2):
                    looking.look(True)
                    looking._thread.join(3)
                    self.assertFalse(looking._thread.is_alive())
                    self.assertFalse(looking.wanted.is_set())
        self.assertEqual(create.call_count, 2)
        self.assertEqual([m['why'] for m in self.messages()], ['search_unavailable'] * 2)
        looking.look(False)


if __name__ == '__main__':
    RepairTests.handoff = sys.argv.pop(1)
    unittest.main()
