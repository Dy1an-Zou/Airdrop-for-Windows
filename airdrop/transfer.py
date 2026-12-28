# SPDX-License-Identifier: MIT
# Adapted from bin/airdrop-serve.py in omdrop, Copyright (c) 2026 Brent Kearney.
"""Bounded reading, decoding and storing of what an AirDrop sender uploads.
The bytes come from whoever is in radio range, so every step has a ceiling."""
import contextlib
import io
import logging
import os
import re
import shutil
import socket
import stat
import struct
import tempfile
import threading
import time
import unicodedata
import zlib
from functools import lru_cache
from urllib.parse import urlsplit

import cpio

KIB = 1024
MIB = 1024 * KIB
GIB = 1024 * MIB

READ_IDLE_TIMEOUT_SECONDS = 30
# How long to wait for the marker that ends a body once the archive in it is
# complete. An iPhone sends none after a video or a Live Photo.
END_MARKER_WAIT_SECONDS = 2
INITIAL_READ_SECONDS = 60
MIN_READ_BYTES_PER_SECOND = 64 * KIB
MAX_METADATA_BYTES = 1 * MIB
MAX_ARCHIVE_MEMBERS = 512
MIN_FREE_BYTES = 1 * GIB
DISK_CHECK_INTERVAL = 16 * MIB
IO_CHUNK_BYTES = 64 * KIB
# What this side cuts an upload into. A receiver has to take whatever size a
# sender chose, so a small one is the safe one.
DVZIP_BLOCK_BYTES = 16 * KIB
DVZIP_STORED = 0x80000000
# Photos and videos do not shrink, so a higher level only costs time.
DVZIP_LEVEL = 1
MAX_CHUNK_LINE_BYTES = 128
MAX_TRAILER_BYTES = 8 * KIB
MAX_CONCURRENT_UPLOADS = 2
UPLOAD_SLOTS = threading.BoundedSemaphore(MAX_CONCURRENT_UPLOADS)
PUBLISH_LOCK = threading.Lock()
MAX_NAME_UNITS = 255
MAX_NAME_ATTEMPTS = 10000
LIVE_PHOTO_FOLDER_SUFFIX = '.pvt'
LIVE_PHOTO_METADATA = 'metadata.plist'
LIVE_PHOTO_VIDEO_SUFFIX = '.mov'

# Separators, what Windows forbids (a colon selects an alternate data stream),
# control characters, and bidi overrides: "gpj.<U+202E>exe" shows as "exe.jpg".
UNSAFE_CHAR = re.compile(
    r'[/\\\x00<>:"|?*]|[‪-‮⁦-⁩​-‏﻿]|[\x01-\x1f\x7f-\x9f]')
# Windows resolves these to devices whatever extension follows.
DEVICE_NAME = re.compile(r'^(con|prn|aux|nul|com[0-9¹²³]|lpt[0-9¹²³])$',
                         re.IGNORECASE)
# Zone 3 is "Internet": Windows then treats the file like a browser download.
ZONE_MARK = b'[ZoneTransfer]\r\nZoneId=3\r\n'
# A line break inside a stored link would add keys to the shortcut file, such
# as an icon path on a remote share.
LINK_BREAKING_CHAR = re.compile(r'[\x00-\x20\x7f-\x9f]')


class RequestBodyError(ValueError):
    status = 400


class BodyTooLarge(RequestBodyError):
    status = 413


class UploadLimitError(ValueError):
    pass


class ReceiveBudget:
    """Byte budget for one upload, based on current free output-disk space."""

    def __init__(self, dest, percent):
        self.free_bytes = shutil.disk_usage(dest).free
        percent_bytes = self.free_bytes * percent // 100
        reservable = max(0, self.free_bytes - MIN_FREE_BYTES)
        self.byte_limit = min(percent_bytes, reservable)
        self.percent = percent
        if self.byte_limit <= 0:
            raise UploadLimitError(
                f'not enough free space while preserving {MIN_FREE_BYTES} bytes')


class ReadRateTimeout(socket.timeout):
    """The body is still arriving, but slower than the minimum read rate."""


class ReadDeadline:
    """Require sustained progress as well as an idle-socket timeout."""

    def __init__(self):
        self.started = time.monotonic()
        self.transferred = 0
        self.idle_seconds = READ_IDLE_TIMEOUT_SECONDS
        # What the reader was about to read, for stall_report.
        self.awaiting = 'the first byte'
        self.chunks = 0
        # True while the next thing due is a chunk header: every chunk so far
        # arrived whole, so the body may be all there bar its end marker.
        self.between_chunks = False

    def note(self, size):
        self.transferred += size
        allowed = INITIAL_READ_SECONDS + (
            self.transferred / MIN_READ_BYTES_PER_SECOND)
        if time.monotonic() > self.started + allowed:
            raise ReadRateTimeout('request body did not meet minimum read rate')

    def stall_report(self, error, expected):
        """How far a timed-out body got: a stopped transfer and a slow one
        call for different fixes."""
        why = (f'slower than {MIN_READ_BYTES_PER_SECOND} bytes/s'
               if isinstance(error, ReadRateTimeout)
               else f'nothing arrived for {self.idle_seconds} s')
        of = f' of {expected}' if expected is not None else ''
        return (f'request body read timed out, {why}: {self.transferred}{of} '
                f'bytes in {time.monotonic() - self.started:.1f} s, then '
                f'waiting for {self.awaiting} after {self.chunks} chunks')


class LimitedWriter:
    """Count writes, enforce a byte ceiling, and preserve free disk space on
    the volume holding `disk`; None skips that check for in-memory targets."""

    def __init__(self, target, limit, label, limit_error=UploadLimitError,
                 disk=None):
        self.target = target
        self.limit = limit
        self.label = label
        self.limit_error = limit_error
        self.disk = disk
        self.total = 0
        self._until_disk_check = 0

    @property
    def remaining(self):
        return self.limit - self.total

    def write(self, data):
        if not data:
            return 0
        size = len(data)
        if size > self.remaining:
            raise self.limit_error(
                f'{self.label} exceeds {self.limit}-byte limit')
        if self.disk and size >= self._until_disk_check:
            if shutil.disk_usage(self.disk).free < MIN_FREE_BYTES + DISK_CHECK_INTERVAL:
                raise UploadLimitError(
                    f'{self.label} stopped to preserve {MIN_FREE_BYTES} bytes free')
            self._until_disk_check = DISK_CHECK_INTERVAL
        written = self.target.write(data)
        if written != size:
            raise OSError(f'short write for {self.label}: {written} of {size} bytes')
        self.total += written
        self._until_disk_check -= written
        return written


def body_plan(headers, limit):
    """Validate framing before sending 100 Continue or reading any body."""
    transfer = headers.get('Transfer-Encoding', '')
    if transfer:
        encodings = [part.strip().lower() for part in transfer.split(',')]
        if encodings != ['chunked']:
            raise RequestBodyError(f'unsupported Transfer-Encoding: {transfer!r}')
        return 'chunked', None
    value = headers.get('Content-Length')
    if value is None:
        raise RequestBodyError('request body needs Content-Length or chunked encoding')
    try:
        length = int(value)
    except (TypeError, ValueError):
        raise RequestBodyError(f'invalid Content-Length: {value!r}') from None
    if length < 0:
        raise RequestBodyError(f'invalid Content-Length: {value!r}')
    if length > limit:
        raise BodyTooLarge(f'request body exceeds {limit}-byte limit')
    return 'length', length


def _copy_exact(source, writer, size, truncated, deadline):
    # read1 returns what has arrived instead of waiting for a full chunk, so a
    # stalled body is counted to the byte.
    read = getattr(source, 'read1', source.read)
    left = size
    while left:
        deadline.awaiting = f'the last {left} of {size} bytes'
        data = read(min(left, IO_CHUNK_BYTES))
        if not data:
            raise RequestBodyError(truncated)
        deadline.note(len(data))
        writer.write(data)
        left -= len(data)


def _read_chunked(rfile, writer, deadline):
    while True:
        deadline.awaiting = 'a chunk header'
        deadline.between_chunks = deadline.chunks > 0
        line = rfile.readline(MAX_CHUNK_LINE_BYTES + 1)
        deadline.between_chunks = False
        deadline.note(len(line))
        if not line or len(line) > MAX_CHUNK_LINE_BYTES or not line.endswith(b'\n'):
            raise RequestBodyError('invalid or overlong chunk-size line')
        token = line.split(b';', 1)[0].strip()
        try:
            size = int(token, 16)
        except ValueError:
            raise RequestBodyError(f'invalid chunk size: {token[:40]!r}') from None
        if size < 0:
            raise RequestBodyError('negative chunk size')
        if size == 0:
            trailers = 0
            while True:
                deadline.awaiting = 'the line that ends the body'
                line = rfile.readline(MAX_CHUNK_LINE_BYTES + 1)
                deadline.note(len(line))
                trailers += len(line)
                if (not line or len(line) > MAX_CHUNK_LINE_BYTES
                        or trailers > MAX_TRAILER_BYTES):
                    raise RequestBodyError('invalid or overlong chunk trailers')
                if line in (b'\r\n', b'\n'):
                    return
        if size > writer.remaining:
            raise BodyTooLarge(
                f'request body exceeds {writer.limit}-byte limit')
        _copy_exact(rfile, writer, size, 'truncated chunk data', deadline)
        deadline.awaiting = 'the line break after a chunk'
        ending = rfile.read(2)
        deadline.note(len(ending))
        if ending != b'\r\n':
            raise RequestBodyError('chunk data missing CRLF')
        deadline.chunks += 1


def read_request_body(rfile, headers, target, limit, *, disk=None, plan=None,
                      deadline=None):
    """Stream one framed request body into target under byte and time limits."""
    mode, length = plan or body_plan(headers, limit)
    deadline = deadline or ReadDeadline()
    writer = LimitedWriter(target, limit, 'request body', BodyTooLarge, disk)
    if mode == 'chunked':
        _read_chunked(rfile, writer, deadline)
    else:
        _copy_exact(rfile, writer, length, 'truncated request body', deadline)
    return writer.total


def read_small_body(rfile, headers, limit=MAX_METADATA_BYTES):
    body = io.BytesIO()
    read_request_body(rfile, headers, body, limit)
    return body.getvalue()


def _inflate(decoder, data, writer):
    while data:
        output = decoder.decompress(
            data, min(IO_CHUNK_BYTES, writer.remaining + 1))
        writer.write(output)
        if decoder.unconsumed_tail:
            data = decoder.unconsumed_tail
        else:
            return


def _decode_compressed_block(source, size, writer):
    decoder = zlib.decompressobj()
    left = size
    while left:
        data = source.read(min(left, IO_CHUNK_BYTES))
        if not data:
            raise ValueError(f'truncated compressed block: {left} bytes missing')
        left -= len(data)
        _inflate(decoder, data, writer)
        if decoder.unused_data:
            raise ValueError('compressed block has trailing data')
    writer.write(decoder.flush())
    if not decoder.eof:
        raise ValueError('truncated compressed block')


def outline(value):
    """A plist value with each run of bytes replaced by its length."""
    if isinstance(value, bytes):
        return f'<{len(value)} bytes>'
    if isinstance(value, dict):
        return {key: outline(item) for key, item in value.items()}
    if isinstance(value, list):
        return [outline(item) for item in value]
    return value


def _looks_packed(data):
    """Cheap hint for a full 16 KiB media block."""
    # Random data normally has ~102 distinct bytes in this 130-byte sample.
    # Repeated high-entropy records can pass that test. Check for repeated
    # runs at the ends and in the middle before choosing the stored format.
    middle = DVZIP_BLOCK_BYTES // 2
    return (len(set(data[::127])) >= 86
            and data.find(data[:32], 32) < 0
            and data.find(data[-32:], 0, -32) < 0
            and data.find(data[middle:middle + 32]) == middle)


def _dvzip_block(data, media=False):
    if not media or not _looks_packed(data):
        packed = zlib.compress(data, DVZIP_LEVEL)
        if len(packed) < len(data):
            return len(packed).to_bytes(4, 'big') + packed
    return b''.join(((len(data) | DVZIP_STORED).to_bytes(4, 'big'), data))


def _archive_blocks(pieces):
    """Join only the fragments that straddle two reads, never the whole stream."""
    held = bytearray()
    for piece in pieces:
        start = 0
        if held:
            start = DVZIP_BLOCK_BYTES - len(held)
            held.extend(piece[:start])
            if len(held) < DVZIP_BLOCK_BYTES:
                continue
            yield bytes(held)
            held.clear()
        end = start + DVZIP_BLOCK_BYTES
        while end <= len(piece):
            # The input may be a view into a source's reusable buffer.
            yield bytes(piece[start:end])
            start, end = end, end + DVZIP_BLOCK_BYTES
        if start < len(piece):
            held.extend(piece[start:])
    if held:
        yield bytes(held)


def encode_dvzip(pieces, *, media=False):
    """Yield complete, independent DVZip blocks in original order."""
    previous = None
    shrinking = False
    for index, block in enumerate(_archive_blocks(pieces)):
        # Reuse only an exact repeat from this stream (e.g. padding). Each
        # source read, cancellation check and progress update still happens.
        if block != previous:
            # Always try the header, the tail and at least every 2 MiB.
            frame = _dvzip_block(block, media and not shrinking and
                                 index % 128 != 0 and len(block) == DVZIP_BLOCK_BYTES)
            shrinking = len(frame) * 100 <= DVZIP_BLOCK_BYTES * 99
            previous = block if shrinking else None
        yield frame


def decode_dvzip(source, target, byte_limit, disk):
    """Stream a gzip or block-framed DVZip body into a bounded CPIO stream."""
    writer = LimitedWriter(target, byte_limit, 'decompressed archive', disk=disk)
    source.seek(0)
    magic = source.read(2)
    source.seek(0)
    if magic == b'\x1f\x8b':
        decoder = zlib.decompressobj(zlib.MAX_WBITS | 16)
        while True:
            data = source.read(IO_CHUNK_BYTES)
            if not data:
                break
            _inflate(decoder, data, writer)
            if decoder.unused_data:
                raise ValueError('gzip body has trailing data')
        writer.write(decoder.flush())
        if not decoder.eof:
            raise ValueError('truncated gzip body')
        return writer.total

    # DVZip framing: a 4-byte big-endian length per block, whose top bit marks
    # a block stored as is; the others are zlib streams.
    while True:
        header = source.read(4)
        if not header:
            return writer.total
        if len(header) != 4:
            raise ValueError(f'truncated DVZip block header: {len(header)} bytes')
        value = int.from_bytes(header, 'big')
        size = value & 0x7fffffff
        if value & 0x80000000:
            left = size
            while left:
                data = source.read(min(left, IO_CHUNK_BYTES))
                if not data:
                    raise ValueError(f'truncated stored block: {left} bytes missing')
                writer.write(data)
                left -= len(data)
        else:
            _decode_compressed_block(source, size, writer)


class ArchiveEndWatcher:
    """Decodes an upload as it arrives, keeping none of it, to tell when its
    archive is complete. A body it cannot follow is left to the idle timeout."""

    DVZIP_HEADER_BYTES = 4

    def __init__(self):
        self._scanner = cpio.TrailerScanner()
        self._gave_up = False
        self._feed = self._first_bytes
        self._held = b''
        self._inflater = None
        self._block_left = 0
        self.decoded = 0  # bytes of the archive seen so far

    @property
    def gave_up(self):
        return self._gave_up

    def feed(self, wire):
        """Take the next bytes of the body; True once the archive is whole."""
        if self._gave_up:
            return False
        try:
            self._feed(self._held + wire)
        except (ValueError, zlib.error):
            self._gave_up = True
            return False
        return self._block_left == 0 and self._scanner.complete

    def _first_bytes(self, data):
        if len(data) < 2:
            self._held = data
            return
        self._held = b''
        if data[:2] == b'\x1f\x8b':
            self._inflater = zlib.decompressobj(zlib.MAX_WBITS | 16)
            self._feed = self._inflate
        else:
            self._feed = self._blocks
        self._feed(data)

    def _inflate(self, data):
        while data:
            plain = self._inflater.decompress(data, IO_CHUNK_BYTES)
            self.decoded += len(plain)
            self._scanner.feed(plain)
            data = self._inflater.unconsumed_tail

    def _blocks(self, data):
        view = memoryview(data)
        while len(view):
            if self._block_left == 0:
                if len(view) < self.DVZIP_HEADER_BYTES:
                    self._held = bytes(view)
                    return
                header = int.from_bytes(view[:self.DVZIP_HEADER_BYTES], 'big')
                view = view[self.DVZIP_HEADER_BYTES:]
                self._block_left = header & 0x7fffffff
                stored = header & 0x80000000
                self._inflater = None if stored else zlib.decompressobj()
            piece = view[:self._block_left]
            view = view[len(piece):]
            self._block_left -= len(piece)
            if self._inflater:
                self._inflate(bytes(piece))
            else:
                self.decoded += len(piece)
                self._scanner.feed(piece)
        self._held = b''


class EndWatchingFile:
    """Writes an upload to `target` and calls `on_complete`, once, when what
    has been written holds a complete archive. `on_progress` is told how many
    bytes of the archive have arrived, or of the body if that cannot be read."""

    def __init__(self, target, on_complete, on_progress=None):
        self._target = target
        self._on_complete = on_complete
        self._on_progress = on_progress
        self._watcher = ArchiveEndWatcher()
        self._complete = False
        self._wire = 0

    def write(self, data):
        written = self._target.write(data)
        self._wire += len(data)
        if not self._complete and self._watcher.feed(data):
            self._complete = True
            self._on_complete()
        if self._on_progress:
            self._on_progress(self._wire if self._watcher.gave_up else self._watcher.decoded)
        return written


def safe_name(name, fallback):
    """Return one safe component. Ordinary ._ files keep their Windows name."""
    name = unicodedata.normalize('NFC', name.replace('\\', '/').rsplit('/', 1)[-1])
    # Windows drops trailing dots and spaces itself, which would let two
    # different names land on one file.
    name = UNSAFE_CHAR.sub('', name).strip().rstrip('. ')
    if not name.startswith('._'):
        name = name.lstrip('.')
    stem, ext = os.path.splitext(name)
    if DEVICE_NAME.match(stem.split('.', 1)[0]):
        stem = '_' + stem
    while len((stem + ext).encode('utf-16-le')) // 2 > MAX_NAME_UNITS and stem:
        stem = stem[:-1]
    return (stem + ext) or fallback


def open_new(dest, name):
    """Create dest/name atomically without clobbering an existing file."""
    flags = os.O_WRONLY | os.O_CREAT | os.O_EXCL | getattr(os, 'O_BINARY', 0)
    for i in range(MAX_NAME_ATTEMPTS):
        cand = numbered(name, i)
        try:
            fd = os.open(os.path.join(dest, cand), flags, 0o644)
        except FileExistsError:
            continue
        return cand, os.fdopen(fd, 'wb')
    raise FileExistsError(name)


def mark_as_downloaded(path):
    """Tag a stored file as coming from an untrusted zone. Only NTFS has the
    stream this lives in; elsewhere there is nothing to tag."""
    if os.name != 'nt':
        return
    try:
        with open(path + ':Zone.Identifier', 'wb') as mark:
            mark.write(ZONE_MARK)
    except OSError:
        pass


class ExtractionBudget:
    def __init__(self, byte_limit):
        self.byte_limit = byte_limit
        self.members = 0
        self.output_bytes = 0

    def count_member(self):
        self.members += 1
        if self.members > MAX_ARCHIVE_MEMBERS:
            raise UploadLimitError(
                f'archive exceeds {MAX_ARCHIVE_MEMBERS}-member limit')


class ExtractedFileWriter(LimitedWriter):
    def __init__(self, target, budget, name, disk):
        super().__init__(target, budget.byte_limit, f'file {name!r}', disk=disk)
        self.budget = budget

    def write(self, data):
        if self.budget.output_bytes + len(data) > self.budget.byte_limit:
            raise UploadLimitError(
                f'archive output exceeds {self.budget.byte_limit}-byte limit')
        written = super().write(data)
        self.budget.output_bytes += written
        return written


def live_photo_folder(pathname):
    """The folder a Live Photo's member sits in, or None for any other file:
    a Live Photo arrives as a folder named *.pvt."""
    for part in pathname.split('/')[:-1]:
        if part.lower().endswith(LIVE_PHOTO_FOLDER_SUFFIX):
            return part
    return None


class FileChanged(OSError):
    pass


@lru_cache(maxsize=1)
def windows_file_api():
    """Cache only the Windows function bindings, never a handle or identity."""
    import ctypes
    kernel = ctypes.WinDLL('kernel32', use_last_error=True)
    ptr, dword = ctypes.c_void_p, ctypes.c_uint32
    kernel.CreateFileW.restype = ptr
    kernel.CreateFileW.argtypes = [ctypes.c_wchar_p, dword, dword, ptr, dword, dword, ptr]
    kernel.CloseHandle.argtypes = [ptr]
    kernel.GetFileInformationByHandle.argtypes = [ptr, ptr]
    kernel.GetFileInformationByHandleEx.argtypes = [ptr, ctypes.c_int, ptr, dword]
    return kernel


def file_identity(source):
    """Same open-handle identity and version fields as FileIdentity.Read."""
    if os.name != 'nt':
        st = os.fstat(source.fileno())
        return f'{st.st_dev}:{st.st_ino}:{st.st_ctime_ns}:{st.st_mtime_ns}:{st.st_size}'
    import ctypes
    import msvcrt
    kernel = windows_file_api()
    handle = ctypes.c_void_p(msvcrt.get_osfhandle(source.fileno()))
    info = (ctypes.c_uint32 * 13)()  # BY_HANDLE_FILE_INFORMATION
    basic = (ctypes.c_uint64 * 5)()  # FILE_BASIC_INFO incl. attributes and padding
    if (not kernel.GetFileInformationByHandle(handle, ctypes.byref(info)) or
            not kernel.GetFileInformationByHandleEx(handle, 0, ctypes.byref(basic), ctypes.sizeof(basic))):
        raise ctypes.WinError(ctypes.get_last_error())
    if (not (info[11] or info[12])) or info[0] & 0x410:
        raise FileChanged('unverifiable file')
    return (f'{info[7]:08x}:{info[11]:08x}{info[12]:08x}:{basic[0]:016x}:'
            f'{basic[2]:016x}:{basic[3]:016x}:{info[8]:08x}{info[9]:08x}')


def _file_key(source):
    try:
        info = os.fstat(source.fileno())
        if info.st_ino:
            return info.st_dev, info.st_ino
    except OSError:
        pass
    return None


def _published_identity(path, created):
    """Only bind a receipt to the file created by this transfer."""
    if created is not None:
        try:
            with open(path, 'rb') as current:
                if _file_key(current) == created:
                    return file_identity(current)
        except OSError:
            pass
    return None


class Stored(str):
    """The name a file was stored under. `live_photo` is the folder the two
    files of a Live Photo came in, and None for any other file."""

    def __new__(cls, name, live_photo=None, identity=None):
        stored = super().__new__(cls, name)
        stored.live_photo = live_photo
        stored.identity = identity
        return stored


def live_photos(names):
    """[still, video] for each Live Photo whose two files are among these
    stored names. Two files that only share a stem are not one."""
    folders = {}
    for name in names:
        folder = getattr(name, 'live_photo', None)
        if folder:
            folders.setdefault(folder, []).append(name)
    pairs = []
    for files in folders.values():
        videos = [name for name in files if name.lower().endswith(LIVE_PHOTO_VIDEO_SUFFIX)]
        stills = [name for name in files if name not in videos]
        if len(videos) == 1 and len(stills) == 1:
            pairs.append([stills[0], videos[0]])
    return pairs


class _BatchNames:
    """Pick one suffix per Live Photo from a batch-local directory snapshot.

    The snapshot is only a naming hint. open_new and _publish still arbitrate
    actual collisions atomically, even if another process creates a file.
    """
    def __init__(self, dest):
        self.dest = dest
        self._taken = None
        self._suffixes = {}

    def choose(self, wanted, live_photo):
        if not live_photo:
            return wanted
        if self._taken is None:
            self._taken = {os.path.splitext(name)[0].casefold() for name in os.listdir(self.dest)}
        stem, ext = os.path.splitext(wanted)
        if live_photo in self._suffixes:
            return stem + self._suffixes[live_photo] + ext
        stem = stem.casefold()
        for number in range(MAX_NAME_ATTEMPTS):
            candidate = f'{stem}-{number}' if number else stem
            if candidate not in self._taken:
                return numbered(wanted, number)
        raise FileExistsError(wanted)

    def published(self, actual, wanted, live_photo):
        if self._taken is not None:
            stem = os.path.splitext(actual)[0]
            self._taken.add(stem.casefold())
            if live_photo and live_photo not in self._suffixes:
                # Use the actual suffix if the first member raced a new file.
                self._suffixes[live_photo] = stem[len(os.path.splitext(wanted)[0]):]


def numbered(name, number):
    stem, ext = os.path.splitext(name)
    return name if number == 0 else f'{stem}-{number}{ext}'


def store_upload(raw, dest, tid, receive_budget):
    """Stored and streaming requests must apply the same member rules."""
    extractor = StreamExtractor(dest, receive_budget.byte_limit)
    try:
        raw.seek(0)
        while chunk := raw.read(IO_CHUNK_BYTES):
            extractor.write(chunk)
        raw.seek(0)
        raw.truncate(0)
        return extractor.finish()
    finally:
        extractor.abort()


def is_web_link(item):
    return (isinstance(item, str) and item.startswith(('http://', 'https://'))
            and not LINK_BREAKING_CHAR.search(item))


def store_link(url, dest):
    """Write a received URL into dest as an inert .url shortcut and return the
    stored name. The URL is written as a value and never opened here."""
    parts = urlsplit(url)
    stem = '-'.join(p for p in (parts.netloc, parts.path.rstrip('/').rsplit('/', 1)[-1]) if p)
    name, f = open_new(dest, safe_name(stem, 'link') + '.url')
    try:
        with f:
            created = _file_key(f)
            f.write(f'[InternetShortcut]\r\nURL={url}\r\n'.encode())
    except OSError:
        with contextlib.suppress(OSError):
            os.unlink(os.path.join(dest, name))
        raise
    target = os.path.join(dest, name)
    mark_as_downloaded(target)
    return Stored(name, identity=_published_identity(target, created))


class IncompleteOffer(ValueError):
    """An accepted item is missing. No part of the batch may be published."""


def _apple_double(file):
    """Validate a bounded AppleDouble entry table, not just the ._ prefix."""
    size = file.tell()
    if size < 38:
        return False
    file.seek(0)
    header = file.read(26)
    if header[:8] not in (b'\x00\x05\x16\x07\x00\x02\x00\x00',
                          b'\x00\x05\x16\x07\x00\x01\x00\x00'):
        return False
    count = int.from_bytes(header[24:26], 'big')
    start = 26 + 12 * count
    if not 1 <= count <= 64 or start > size:
        return False
    entries = list(struct.iter_unpack('>III', file.read(12 * count)))
    # Finder information or a resource fork is expected, never a data fork.
    ids = {entry[0] for entry in entries}
    if not ids.intersection((2, 9)) or 1 in ids or len(ids) != count:
        return False
    for _, offset, length in sorted(entries, key=lambda e: (e[1], e[2])):
        if offset < start or offset + length > size:
            return False
        start = offset + length
    return True


def _key(name):
    return unicodedata.normalize('NFC', name).casefold()


def _offered_leaf(item):
    return _key(item['FileName'].rsplit('/', 1)[-1])


def _validate_offer(offered, paths):
    """Match before Windows renaming. Each ordinary file can satisfy one item."""
    if not paths:
        raise IncompleteOffer()
    if not offered:
        return
    # Consume complete folders first. A component inside a Live Photo
    # cannot also stand in for a separately offered file of the same name.
    members = [_key(path).split('/') for path in paths]
    ordinary = []
    for item in offered:
        name = _offered_leaf(item)
        if item.get('FileIsDirectory') or name.endswith('.pvt'):
            folder = next((p[:p.index(name) + 1] for p in members if name in p[:-1]), None)
            if folder is not None:
                contents = [p[-1] for p in members if p[:len(folder)] == folder and len(p) > len(folder)]
                if name.endswith('.pvt') and not (any(f.endswith('.mov') for f in contents)
                        and any(f.endswith(('.jpeg', '.jpg', '.heic', '.heif', '.png', '.dng')) for f in contents)):
                    raise IncompleteOffer()
                members = [p for p in members if p[:len(folder)] != folder or len(p) == len(folder)]
                continue
            if item.get('FileIsDirectory'):
                raise IncompleteOffer()
        ordinary.append(name)
    remaining = [p[-1] for p in members]
    unmatched = []
    for name in ordinary:
        if name in remaining:
            remaining.remove(name)
        else:
            unmatched.append(name)
    # iOS can convert camera media for the receiving device. Reserve exact
    # matches first, so a single JPEG cannot also cover a missing HEIC.
    for name in unmatched:
        stem, suffix = os.path.splitext(name)
        if suffix in ('.heic', '.heif', '.jpg', '.jpeg', '.png', '.dng'):
            formats = ('.jpg', '.jpeg', '.png', '.heic', '.heif')
        elif suffix in ('.mov', '.mp4', '.m4v'):
            formats = ('.mov', '.mp4', '.m4v')
        else:
            raise IncompleteOffer()
        match = next((stem + ext for ext in formats if stem + ext in remaining), None)
        if match is None:
            raise IncompleteOffer()
        remaining.remove(match)


class StreamExtractor:
    """Decodes an upload (gzip, or DVZip blocks, around a CPIO archive) and
    stores its regular files while the body arrives. Nothing is staged on
    disk first, so the files are ready as soon as the last byte is in, and
    each byte is written once. Used as the target of read_request_body."""

    def __init__(self, dest, byte_limit, on_progress=None, on_complete=None, *, offered=()):
        self.dest = dest
        self.byte_limit = byte_limit
        self.on_progress = on_progress
        self.on_complete = on_complete
        self.budget = ExtractionBudget(byte_limit)
        self._staged = []
        self._offered = offered
        self._companions = set()
        self.decoded = 0    # bytes of the archive so far
        self.wire = 0
        self._framing = None
        self._held = b''
        self._inflater = None
        self._gzip_done = False
        self._block_left = 0
        self._block_stored = False
        # CPIO state
        self._layout = None
        self._want = cpio.MAGIC_BYTES
        self._buf = bytearray()
        self._stage = self._on_magic
        self._skip = 0
        self._pending = None
        self._entry_left = 0
        self._data_pad = 0
        self._output = None
        self._sink = None
        self._header = None
        self._trailer_seen = False
        self._said_complete = False

    @property
    def complete(self):
        """The archive's trailer and the zeros after it are all here."""
        return (self._trailer_seen and self.decoded % cpio.RECORD_BYTES == 0
                and self._block_left == 0 and not self._held and self._output is None)

    def write(self, data):
        size = len(data)
        self.wire += size
        if self._framing is None:
            self._held += data
            if len(self._held) < 2:
                return size
            data, self._held = self._held, b''
            if data[:2] == b'\x1f\x8b':
                self._framing = 'gzip'
                self._inflater = zlib.decompressobj(zlib.MAX_WBITS | 16)
            else:
                self._framing = 'dvzip'
        if self._framing == 'gzip':
            self._gzip(data)
        else:
            self._dvzip(data)
        if self.on_progress:
            self.on_progress(self.decoded)
        if not self._said_complete and self.complete:
            self._said_complete = True
            if self.on_complete:
                self.on_complete()
        return size

    def finish(self):
        """The stored names, once the body has ended; raises if the archive
        is not whole."""
        if self._framing is None:
            raise ValueError('empty upload')
        if self._framing == 'gzip' and not self._gzip_done:
            self._archive(self._inflater.flush())
            if not self._inflater.eof:
                raise ValueError('truncated gzip body')
        if self._block_left or self._held:
            raise ValueError('truncated DVZip block')
        if not self._trailer_seen or self._output is not None:
            raise cpio.CpioError('truncated archive: no trailer')
        # All members and the enclosing compressor have now been validated.
        # Only completed files ever acquire a user-visible final name.
        # Only omit a positively identified *companion* of a file in this
        # archive. A standalone or explicitly selected ._ file is user data.
        requested = {_offered_leaf(item) for item in self._offered}
        paths = {path for _, path, _ in self._staged}
        publish = []
        for temporary, path, created in self._staged:
            folder, sep, leaf = path.rpartition('/')
            if (temporary in self._companions and _key(leaf) not in requested
                    and folder + sep + leaf[2:] in paths):
                os.unlink(temporary)
                continue
            publish.append((temporary, path, created))
        _validate_offer(self._offered, [path for _, path, _ in publish])
        written = []
        names = _BatchNames(self.dest)
        with PUBLISH_LOCK:
            try:
                for temporary, path, created in publish:
                    wanted = safe_name(path, 'file')
                    live_photo = live_photo_folder(path)
                    target = names.choose(wanted, live_photo)
                    mark_as_downloaded(temporary)
                    stored = self._publish(temporary, target)
                    stamp = _published_identity(os.path.join(self.dest, stored), created)
                    written.append(Stored(stored, live_photo, stamp))
                    names.published(stored, wanted, live_photo)
            except BaseException:
                for name in reversed(written):
                    with contextlib.suppress(FileNotFoundError):
                        os.unlink(os.path.join(self.dest, name))
                raise
        self._staged.clear()
        return written

    def _publish(self, temporary, wanted):
        for index in range(MAX_NAME_ATTEMPTS):
            name = numbered(wanted, index)
            target = os.path.join(self.dest, name)
            try:
                if os.name == 'nt':
                    os.rename(temporary, target)  # Windows never overwrites here.
                else:
                    os.link(temporary, target)
            except FileExistsError:
                continue
            if os.name != 'nt':
                os.unlink(temporary)
            return name
        raise FileExistsError(wanted)

    def abort(self):
        """Close and remove everything this upload stored."""
        if self._output:
            with contextlib.suppress(OSError):
                self._output.close()
            self._output = None
        for temporary, _, _ in self._staged:
            with contextlib.suppress(OSError):
                os.unlink(temporary)
        self._staged.clear()

    # Framing

    def _gzip(self, data):
        if self._gzip_done:
            if data:
                raise ValueError('gzip body has trailing data')
            return
        while True:
            out = self._inflater.decompress(data, IO_CHUNK_BYTES)
            if out:
                self._archive(out)
            if self._inflater.eof:
                if self._inflater.unused_data:
                    raise ValueError('gzip body has trailing data')
                self._gzip_done = True
                return
            data = self._inflater.unconsumed_tail
            if not data and len(out) < IO_CHUNK_BYTES:
                return

    def _dvzip(self, data):
        view = memoryview(data)
        while len(view):
            if self._block_left == 0:
                need = 4 - len(self._held)
                self._held += bytes(view[:need])
                view = view[need:]
                if len(self._held) < 4:
                    return
                value = int.from_bytes(self._held, 'big')
                self._held = b''
                self._block_left = value & 0x7fffffff
                self._block_stored = bool(value & DVZIP_STORED)
                self._inflater = None if self._block_stored else zlib.decompressobj()
                if self._block_left == 0:
                    if not self._block_stored:
                        raise ValueError('empty compressed block')
                    continue
            piece = view[:self._block_left]
            view = view[len(piece):]
            self._block_left -= len(piece)
            if self._block_stored:
                self._archive(piece)
                continue
            self._inflate_block(piece)
            if self._block_left == 0:
                self._archive(self._inflater.flush())
                if not self._inflater.eof:
                    raise ValueError('truncated compressed block')
                self._inflater = None

    def _inflate_block(self, data):
        while True:
            out = self._inflater.decompress(data, IO_CHUNK_BYTES)
            if self._inflater.unused_data:
                raise ValueError('compressed block has trailing data')
            if out:
                self._archive(out)
            data = self._inflater.unconsumed_tail
            if not data and len(out) < IO_CHUNK_BYTES:
                return

    # CPIO

    def _archive(self, data):
        if not data:
            return
        self.decoded += len(data)
        if self.decoded > self.byte_limit:
            raise UploadLimitError(f'decompressed archive exceeds {self.byte_limit}-byte limit')
        # Most calls are wholly inside a single regular file, with no header,
        # padding or end-of-file work. Keep the same bounded writer.
        if self._sink and len(data) < self._entry_left:
            self._sink.write(data)
            self._entry_left -= len(data)
            return
        view = memoryview(data)
        while len(view):
            if self._skip:
                step = min(self._skip, len(view))
                self._skip -= step
                view = view[step:]
                continue
            if self._pending is not None:
                self._start_entry()
                continue
            if self._entry_left:
                piece = view[:self._entry_left]
                view = view[len(piece):]
                self._entry_left -= len(piece)
                if self._sink:
                    self._sink.write(piece)
                if not self._entry_left:
                    self._finish_entry()
                continue
            if self._trailer_seen:
                if any(view):
                    raise cpio.CpioError('data after the archive trailer')
                return
            take = min(self._want - len(self._buf), len(view))
            self._buf += view[:take]
            view = view[take:]
            if len(self._buf) == self._want:
                held = bytes(self._buf)
                self._buf.clear()
                self._stage(held)

    def _expect(self, size, stage):
        self._want = size
        self._stage = stage

    def _on_magic(self, magic):
        self._layout = cpio._format_for(magic)
        self._expect(self._layout.rest_bytes, self._on_header)

    def _on_header(self, rest):
        mode, name_bytes, size = self._layout.fields(rest)
        cpio._check_name_bytes(name_bytes)
        self._header = (mode, name_bytes, size)
        self._expect(name_bytes, self._on_name)

    def _on_name(self, raw):
        mode, name_bytes, size = self._header
        layout = self._layout
        name = cpio._name_from(raw)
        self._skip = layout.padding(layout.header_bytes + name_bytes)
        self._expect(cpio.MAGIC_BYTES, self._on_magic)
        if name == cpio.TRAILER:
            self._trailer_seen = True
            return
        self._pending = (name, mode, size, layout.padding(size))

    def _start_entry(self):
        name, mode, size, data_pad = self._pending
        self._pending = None
        self.budget.count_member()
        self._entry_left = size
        self._data_pad = data_pad
        logging.debug('archive member %r, %d bytes', name, size)
        leaf = name.rsplit('/', 1)[-1]
        live_photo = live_photo_folder(name)
        if stat.S_ISREG(mode) and not (live_photo and leaf == LIVE_PHOTO_METADATA):
            if self.budget.output_bytes + size > self.budget.byte_limit:
                raise UploadLimitError(
                    f'archive declares more than {self.budget.byte_limit} output bytes')
            wanted = safe_name(name, 'file')
            output = tempfile.NamedTemporaryFile(mode='w+b', dir=self.dest,
                                                 prefix='.airdrop-', suffix='.part', delete=False)
            self._staged.append((output.name, name, _file_key(output)))
            self._output = output
            self._sink = ExtractedFileWriter(output, self.budget, wanted, self.dest)
        if size == 0:
            self._finish_entry()

    def _finish_entry(self):
        if self._output:
            if self._staged[-1][1].rsplit('/', 1)[-1].startswith('._') and _apple_double(self._output):
                self._companions.add(self._output.name)
            self._output.close()
            self._output = None
        self._sink = None
        self._skip = self._data_pad
        self._data_pad = 0
