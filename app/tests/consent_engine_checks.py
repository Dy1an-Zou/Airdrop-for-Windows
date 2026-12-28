# SPDX-License-Identifier: MIT
"""Consent checks using the desktop engine's JSON commands and real /Ask handler.

No radio, socket or key material is needed. The companion loopback checks
exercise the transport separately.
"""
from concurrent.futures import ThreadPoolExecutor
import contextlib
import gzip
import io
import struct
from pathlib import Path
import plistlib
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


FILE = dict(SenderComputerName='Phone', Files=[dict(FileName='report.txt', FileSize=3)])
LINK = dict(SenderComputerName='Phone', Items=['https://example.invalid/doc'],
            TransferType={'links': {}})


class ConsentTests(unittest.TestCase):
    def setUp(self):
        temp = tempfile.TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.dest = Path(temp.name)
        self.events = []
        self.on_event = lambda event, key: None
        self.arg = ['--loopback', '--name', 'Local test', '--outdir', temp.name]
        with patch.object(receiver, 'tls_context'), patch.object(sender, 'client_context'):
            self.control = engine.Engine(engine.parse_args(self.arg + ['--ask-offers']),
                                         SimpleNamespace(say=self.emit))
        self.incoming = self.control.incoming
        self.addCleanup(self.incoming.invalidate, 'test end', close=True)

    def emit(self, event, **fields):
        self.events.append(dict(event=event, **fields))
        self.on_event(event, fields.get('id'))

    def answer(self, accept):
        def reply(event, key):
            if event == 'asked':
                self.control.handle(dict(do='answer', id=key, accept=accept))
        self.on_event = reply

    def policy(self, ask):
        self.control.handle(dict(do='set', id='change', ask=ask))
        response = next(x for x in reversed(self.events) if x['event'] == 'settings')
        self.assertEqual((response['id'], response['refused']), ('change', {}))
        self.assertIs(response['ask'], ask)

    def ask(self, payload, left=lambda: False):
        replies = []
        handler = SimpleNamespace(
            server=SimpleNamespace(watcher=self.incoming, settings=self.control.settings,
                                   ask_gate=receiver.AskGate()),
            client_address=('::1', 0), sender_left=left, identity_plist=lambda: b'',
            answer=lambda body: replies.append(200), reject=lambda code, why: replies.append(code))
        receiver.Handler.handle_ask(handler, plistlib.dumps(payload))
        self.assertEqual(len(replies), 1)
        return replies[0], handler.accepted

    def no_upload(self, token):
        replies = []
        handler = SimpleNamespace(
            server=SimpleNamespace(watcher=self.incoming, settings=self.control.settings),
            headers={'Content-Type': 'application/x-dvzip', 'Expect': '100-continue'},
            accepted=token, reject=lambda code, why: replies.append(code))
        with patch.object(transfer, 'StreamExtractor') as extractor:
            receiver.Handler.handle_upload(handler)
        self.assertEqual(replies, [receiver.DECLINED_STATUS])
        extractor.assert_not_called()

    def test_cli_modes(self):
        modes = [([], True, False), (['--take-all'], False, False),
                 (['--ask-offers'], True, True), (['--auto-accept-offers'], False, True)]
        for args, ask, require_offer in modes:
            settings = engine.Settings(engine.parse_args(self.arg + args))
            self.assertEqual((settings.ask, settings.require_offer), (ask, require_offer))
        with contextlib.redirect_stderr(io.StringIO()), self.assertRaises(SystemExit):
            engine.parse_args(self.arg + ['--ask-offers', '--auto-accept-offers'])
        self.assertEqual(engine.OFFER_DECISION_SECONDS, 30)

    def receive(self, offered, members, expected=200):
        self.answer(True)
        code, token = self.ask(dict(Files=[dict(FileName=name) for name in offered]))
        self.assertEqual(code, 200)
        raw = b''.join(cpio.write_archive((path, cpio.FILE_MODE, len(data), 0, [data])
                                         for path, data in members))
        wire = gzip.compress(raw)
        replies = []
        h = SimpleNamespace(
            server=SimpleNamespace(watcher=self.incoming, settings=self.control.settings),
            headers={'Content-Type': 'application/x-dvzip', 'Content-Length': str(len(wire))},
            request=SimpleNamespace(settimeout=lambda value: None), rfile=io.BytesIO(wire),
            accepted=token, reject=lambda code, why: replies.append(code),
            send_response=replies.append, send_header=lambda *args: None, end_headers=lambda: None)
        h.receive_archive = lambda *args: receiver.Handler.receive_archive(h, *args)
        receiver.Handler.handle_upload(h)
        self.assertEqual(replies, [expected], self.events[-1])
        self.assertEqual(self.events[-1]['event'], 'stored' if expected == 200 else 'lost')
        self.assertFalse(list(self.dest.glob('*.part')))
        return self.events[-1]

    def test_dot_underscore_is_not_automatically_metadata(self):
        plain = b'my notes'
        self.receive(['._MyNote.txt'], [('._MyNote.txt', plain)])
        self.assertEqual((self.dest / '._MyNote.txt').read_bytes(), plain)
        self.receive(['one.txt', '._MyNote.txt'], [('one.txt', plain), ('._MyNote.txt', b'next')])
        self.assertEqual((self.dest / '._MyNote-1.txt').read_bytes(), b'next')
        self.assertEqual((self.dest / '._MyNote.txt').read_bytes(), plain)

    def test_metadata_is_structural_and_respects_explicit_selection(self):
        header = struct.pack('>II16sHIII', 0x51607, 0x20000, b'Mac OS X', 1, 9, 38, 32)
        full = header + b'x' * 32
        batch = [('._doc', full), ('doc', b'data')]
        self.assertEqual(self.receive(['doc'], batch)['names'], ['doc'])
        self.receive(['doc', '._doc'], batch)
        self.assertEqual((self.dest / '._doc').read_bytes(), full)
        self.receive(['book'], [('book', b'data'), ('._book', header)])
        self.assertEqual((self.dest / '._book').read_bytes(), header)

    def test_spooled_upload_uses_the_same_member_rules(self):
        members = [('._doc', b'notes'), ('doc', b'content')]
        raw = b''.join(cpio.write_archive((path, cpio.FILE_MODE, len(data), 0, [data])
                                         for path, data in members))
        spool = io.BytesIO(gzip.compress(raw))
        saved = transfer.store_upload(spool, self.dest, 'batch', SimpleNamespace(byte_limit=1024))
        self.assertEqual(list(saved), ['._doc', 'doc'])
        self.assertEqual((self.dest / '._doc').read_bytes(), b'notes')
        self.assertFalse(list(self.dest.glob('*.part')))

    def test_missing_and_substituted_entries_never_ack_a_partial_batch(self):
        for offered, members in [
                (['one.txt', 'two.txt'], [('one.txt', b'x')]),
                (['one.txt', 'two.txt'], [('one.txt', b'x'), ('other.txt', b'y')]),
                (['one.txt', 'one.txt'], [('one.txt', b'x')]),
                (['snap.HEIC', 'snap.jpg'], [('snap.jpg', b'x')]),
                (['clip.pvt'], [('clip.pvt/clip.jpg', b'photo')]),
                (['clip.jpg', 'clip.pvt'], [('clip.pvt/clip.jpg', b'photo'), ('clip.pvt/clip.mov', b'mov')]),
                (['clip.pvt'], [('a/clip.pvt/img.jpg', b'photo'), ('b/clip.pvt/img.mov', b'mov')])]:
            with self.subTest(offered=offered):
                event = self.receive(offered, members, 422)
                self.assertEqual(event['reason'], 'incomplete offer')
                self.assertFalse(list(self.dest.iterdir()))

    def test_converted_media_and_live_photo_count_as_offered(self):
        event = self.receive(['snap.HEIC', 'clip.pvt'], [
            ('./snap.JPG', b'converted'), ('clip.pvt/metadata.plist', b'plist'),
            ('clip.pvt/clip.jpg', b'still'), ('clip.pvt/clip.mov', b'video')])
        self.assertEqual(event['names'], ['snap.JPG', 'clip.jpg', 'clip.mov'])
        self.assertEqual(event['live'], [['clip.jpg', 'clip.mov']])
        self.assertEqual(len(event['identities']), 3)

    def test_offers_required_in_both_desktop_modes(self):
        for ask in [True, False]:
            self.policy(ask)
            self.no_upload(None)
            self.answer(True)
            for body in [{}, {'Files': [{}]}, {'Files': [{'FileName': ' '}]},
                         dict(LINK, Files=FILE['Files']), dict(LINK, Items=['file:///local']),
                         {'Files': 'not a list'}, {'Items': LINK['Items']}]:
                with self.subTest(body=body):
                    self.assertNotEqual(self.ask(body)[0], 200)
            self.assertFalse(any(x['event'] == 'asked' for x in self.events))
            self.assertEqual(list(self.dest.iterdir()), [])

    def test_decline_blocks_files_and_links(self):
        self.answer(False)
        with patch.object(transfer, 'store_link') as save:
            self.assertEqual(self.ask(LINK), (receiver.DECLINED_STATUS, None))
            save.assert_not_called()
        self.assertEqual(self.ask(FILE), (receiver.DECLINED_STATUS, None))
        self.no_upload(None)
        self.assertEqual([x['how'] for x in self.events if x['event'] == 'answered'],
                         ['declined', 'declined'])

    def test_allow_only_one_file_upload(self):
        self.answer(True)
        status, token = self.ask(FILE)
        self.assertEqual(status, 200)
        self.assertTrue(self.events[0]['waits'])
        self.assertFalse(self.incoming.links_started(token))
        self.assertIs(self.incoming.upload_started(token, 'file', 3), token)
        self.no_upload(token)
        self.no_upload(None)

    def test_approved_link_written_once_and_never_opens_an_upload(self):
        self.answer(True)
        self.assertEqual(self.ask(LINK), (200, None))
        self.assertEqual(len(list(self.dest.glob('*.url'))), 1)
        self.assertEqual([x['event'] for x in self.events], ['asked', 'answered', 'stored'])
        self.no_upload(None)

    def test_automatic_mode_still_requires_an_offer(self):
        self.policy(False)
        self.assertEqual(self.ask(LINK), (200, None))
        self.assertEqual(len(list(self.dest.glob('*.url'))), 1)
        status, token = self.ask(FILE)
        self.assertEqual(status, 200)
        self.assertIs(self.incoming.upload_started(token, 'file', 3), token)
        self.assertFalse(any(x.get('waits') for x in self.events))
        self.no_upload(None)

    def test_unanswered_expires_and_late_answer_is_ignored(self):
        with patch.object(engine, 'OFFER_DECISION_SECONDS', 0.01):
            self.assertEqual(self.ask(LINK), (receiver.DECLINED_STATUS, None))
        self.assertEqual(self.events[-1]['how'], 'expired')
        self.assertFalse(self.incoming.answer(self.events[0]['id'], True))
        self.assertEqual(list(self.dest.iterdir()), [])

    def test_cancelled_sender_wins_against_an_approval(self):
        self.answer(True)
        self.assertEqual(self.ask(LINK, left=lambda: True), (receiver.DECLINED_STATUS, None))
        self.assertEqual(self.events[-1]['how'], 'left')
        self.assertEqual(list(self.dest.iterdir()), [])

    def test_unanswered_sender_leaves(self):
        with patch.object(engine, 'ASK_POLL_SECONDS', 0.01):
            self.assertEqual(self.ask(FILE, left=lambda: True), (receiver.DECLINED_STATUS, None))
        self.assertEqual(self.events[-1]['how'], 'left')
        self.assertFalse(self.incoming.answer(self.events[0]['id'], True))

    def test_switch_does_not_approve_waiting_or_accept_late_answer(self):
        notified = threading.Event()
        self.on_event = lambda event, key: notified.set() if event == 'asked' else None
        with ThreadPoolExecutor(max_workers=1) as worker:
            result = worker.submit(self.ask, LINK)
            try:
                self.assertTrue(notified.wait(2))
                key = self.events[0]['id']
                self.policy(False)
                self.assertFalse(self.incoming.answer(key, True))
                self.assertEqual(result.result(timeout=2), (receiver.DECLINED_STATUS, None))
            finally:
                if not result.done():
                    self.incoming.invalidate('test end')
        self.assertEqual([x['how'] for x in self.events if x['event'] == 'answered'], ['declined'])
        self.assertEqual(list(self.dest.iterdir()), [])

    def test_change_during_link_handoff_prevents_shortcut(self):
        self.policy(False)
        claim = self.incoming.links_started

        def switch(token):
            self.policy(True)
            return claim(token)

        with patch.object(self.incoming, 'links_started', side_effect=switch), \
                patch.object(transfer, 'store_link') as save:
            self.assertEqual(self.ask(LINK), (receiver.DECLINED_STATUS, None))
            save.assert_not_called()

    def test_policy_switch_round_trip_revokes_an_unused_approval(self):
        self.policy(False)
        status, token = self.ask(FILE)
        self.assertEqual(status, 200)
        self.policy(True)
        self.policy(False)
        self.no_upload(token)
        self.assertEqual([x['id'] for x in self.events if x['event'] == 'lost'], [token.key])

    def test_switch_after_answer_before_grant_is_published(self):
        self.policy(False)
        self.on_event = lambda event, key: self.policy(True) if event == 'answered' else None
        self.assertEqual(self.ask(LINK), (receiver.DECLINED_STATUS, None))
        self.assertEqual(list(self.dest.iterdir()), [])

    def test_invalid_command_and_duplicate_answer_cannot_change_decision(self):
        self.control.handle(dict(do='set', id='bad', ask='false'))
        self.assertTrue(self.control.settings.ask)
        self.assertEqual(self.events[-1]['event'], 'error')

        def answer(event, key):
            if event != 'asked':
                return
            self.control.handle(dict(do='answer', id=key, accept='true'))
            self.assertEqual(self.events[-1]['event'], 'error')
            self.assertFalse(self.incoming.answer('different-id', True))
            self.assertTrue(self.incoming.answer(key, False))
            self.assertFalse(self.incoming.answer(key, True))

        self.on_event = answer
        self.assertEqual(self.ask(LINK), (receiver.DECLINED_STATUS, None))
        self.assertEqual(list(self.dest.iterdir()), [])

    def test_parallel_prompts_remain_distinct(self):
        first = self.incoming._open('first', None, engine.announced_files(FILE), 0, True)
        second = self.incoming._open('second', None, engine.announced_files(FILE), 0, True)
        self.assertTrue(self.incoming.answer(second.key, True))
        self.assertTrue(self.incoming.answer(first.key, False))
        self.assertEqual(self.incoming._decision(first.key, lambda: False), 'declined')
        self.assertEqual(self.incoming._decision(second.key, lambda: False), 'accepted')

    def test_old_link_or_old_receiver_cannot_authorize_new_session(self):
        self.answer(True)
        status, token = self.ask(FILE)
        self.assertEqual(status, 200)
        self.incoming.invalidate('link changed')
        self.no_upload(token)
        other = engine.Incoming(self.control.events, self.control.settings)
        self.on_event = lambda event, key: None
        current = other._open('new', None, [], 0, True)
        self.assertNotEqual(current.key, token.key)
        self.assertFalse(other.answer(token.key, True))
        other.invalidate('link changed', close=True)
        self.assertEqual(other._decision(current.key, lambda: False), 'declined')
        self.assertIsNone(other.asked(FILE, 'local', lambda: False))

    def test_already_started_file_can_finish_after_policy_change(self):
        self.answer(True)
        _, token = self.ask(FILE)
        self.assertIs(self.incoming.upload_started(token, 'file', 3), token)
        self.policy(False)
        self.incoming.stored(token, [])
        self.assertEqual(self.events[-1]['event'], 'stored')
        self.assertFalse(any(x['event'] == 'lost' for x in self.events))


if __name__ == '__main__':
    unittest.main()
