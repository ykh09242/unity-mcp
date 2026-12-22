"""Resumable bounded filesystem fingerprinting; no file inventory grows with file count."""

from hashlib import blake2b, sha256 as content_digest
import os
from pathlib import Path
from stat import S_ISDIR, S_ISLNK, S_ISREG
from typing import Callable, Iterable

CHUNK_BYTES = 65536

MAX_DIRECTORIES = 250_000
MAX_PENDING_NAMES = 500_000


class ScanCursor:
    """Retain traversal position between calls; close handles on retirement/cancellation."""

    def __init__(self, roots: Iterable[Path], watched: Path | None = None):
        self.watched = os.path.normcase(os.path.abspath(watched)) if watched is not None else None
        self.watched_digest: bytes | None = None
        self.visited: set[str] = set()
        self.parents: list[tuple[Path, tuple[int, int]]] = []
        self.newest: int | None = None
        self.digest = 0
        self.count = 0
        self.complete = False
        self.limited = False
        self.bytes_read = 0
        self.limit_reason: str | None = None
        self.pending_names = 0
        self._stopped: Callable[[], bool] | None = None
        self._remaining = 0
        self._new_names_remaining = 0
        self.byte_budget = CHUNK_BYTES
        self.iterator = self._walk_roots(tuple(roots))

    def close(self) -> None:
        self.iterator.close()

    def _valid_parents(self) -> bool:
        for path, identity in self.parents:
            try:
                current = path.stat(follow_symlinks=False)
            except OSError:
                return False
            if self._linked(current) or (current.st_dev, current.st_ino) != identity:
                return False
        return True

    def advance(self, entries: int, byte_budget: int, stopped: Callable[[], bool]) -> None:
        if not self._valid_parents():
            self.bytes_read = 0
            self.limited = True
            self.limit_reason = "directory_changed"
            self.complete = True
            self.close()
            return
        self.bytes_read = 0
        self.byte_budget = byte_budget
        self._remaining = entries
        self._new_names_remaining = entries
        self._stopped = stopped
        try:
            while self._remaining > 0 and not stopped() and self.bytes_read < byte_budget:
                self._remaining -= 1
                try:
                    mtime, fingerprint = next(self.iterator)
                except StopIteration:
                    self.complete = True
                    break
                if mtime is not None:
                    self.newest = mtime if self.newest is None else max(self.newest, mtime)
                if fingerprint is not None:
                    self.digest ^= int.from_bytes(fingerprint, "big")
                    self.count += 1
        finally:
            self._stopped = None

    @staticmethod
    def _linked(info) -> bool:
        return S_ISLNK(info.st_mode) or bool(getattr(info, "st_file_attributes", 0) & 1024)

    @staticmethod
    def _stamp(info) -> tuple[int, int, int, int]:
        return info.st_dev, info.st_ino, info.st_size, info.st_mtime_ns

    @staticmethod
    def _fingerprint(path: str, metadata: str, content: bytes = b"") -> bytes:
        digest = blake2b(digest_size=32)
        digest.update(os.path.abspath(path).encode("utf-8", "surrogatepass"))
        digest.update(b"\0" + metadata.encode("ascii") + b"\0" + content)
        return digest.digest()

    def _walk_roots(self, roots):
        for root in roots:
            yield from self._walk(root, 0)

    def _walk(self, root: Path, depth: int):
        key = os.path.normcase(os.path.abspath(root))
        if key in self.visited:
            return
        if depth >= 64 or len(self.visited) >= MAX_DIRECTORIES:
            self.limited = True
            self.limit_reason = "directory_depth_limit" if depth >= 64 else "directory_count_limit"
            yield None, None
            return
        names = []
        try:
            info = root.stat(follow_symlinks=False)
            if self._linked(info) or not S_ISDIR(info.st_mode):
                return
            # Keep only a bounded frontier of names, never a live directory
            # iterator across an entry, byte, cancellation or time boundary.
            while True:
                paused = False
                previous = len(names)
                if self._new_names_remaining == 0:
                    self._remaining = 0
                    yield None, None
                    continue
                with os.scandir(root) as children:
                    for index, entry in enumerate(children):
                        if index < previous:
                            if names[index] != entry.name:
                                self.limit_reason = "directory_changed"
                                raise OSError("directory changed during enumeration")
                            continue
                        if self.pending_names + len(names) >= MAX_PENDING_NAMES:
                            self.limited = True
                            self.limit_reason = "directory_inventory_limit"
                            break
                        names.append(entry.name)
                        self._new_names_remaining -= 1
                        if self._new_names_remaining == 0 or (
                            (len(names) - previous) % 128 == 0 and self._stopped and self._stopped()
                        ):
                            self._remaining = 0
                            paused = True
                            break
                if not paused:
                    break
                # scandir has no portable resume token. Recheck the prefix on
                # the next slice rather than leaving the directory open.
                yield None, None
                current = root.stat(follow_symlinks=False)
                if self._linked(current) or self._stamp(info) != self._stamp(current):
                    self.limit_reason = "directory_changed"
                    raise OSError("directory changed while paused")
        except FileNotFoundError:
            if names:
                self.limited = True
            return
        except OSError:
            self.limited = True
            yield None, None
            return
        self.visited.add(key)
        self.parents.append((root, (info.st_dev, info.st_ino)))
        names.reverse()
        self.pending_names += len(names)
        yield None, self._fingerprint(str(root), f"directory:{info.st_dev}:{info.st_ino}")
        while names:
            name = names.pop()
            self.pending_names -= 1
            if name.startswith(".") or name.endswith("~"):
                yield None, None
                continue
            path = root / name
            try:
                child = path.stat(follow_symlinks=False)
                if self._linked(child):
                    yield None, None
                elif S_ISDIR(child.st_mode):
                    yield from self._walk(path, depth + 1)
                elif S_ISREG(child.st_mode):
                    yield from self._file(path, child)
                else:
                    yield None, None
            except OSError:
                self.limited = True
                yield None, None

        self.parents.pop()

    def _file(self, path, before):
        flags = os.O_RDONLY | getattr(os, "O_BINARY", 0) | getattr(os, "O_NOFOLLOW", 0)
        flags |= getattr(os, "O_NONBLOCK", 0)
        digest = content_digest()
        offset = 0
        stamp = self._stamp(before)
        last_handle_time = None
        while True:
            # Reopen only when a time slice ends, and revalidate the file
            # identity and change time before accepting any more bytes.
            with os.fdopen(os.open(path, flags), "rb") as stream:
                opened = os.fstat(stream.fileno())
                if (
                    not S_ISREG(opened.st_mode)
                    or self._linked(opened)
                    or self._stamp(opened) != stamp
                    or (last_handle_time is not None and opened.st_ctime_ns != last_handle_time)
                ):
                    raise OSError("file changed during scan")
                if offset:
                    stream.seek(offset)
                while offset < before.st_size:
                    read_size = min(
                        CHUNK_BYTES, self.byte_budget - self.bytes_read, before.st_size - offset
                    )
                    block = stream.read(read_size)
                    if not block:
                        raise OSError("short read during scan")
                    offset += len(block)
                    self.bytes_read += len(block)
                    digest.update(block)
                    if (
                        offset == before.st_size
                        or self.bytes_read >= self.byte_budget
                        or self._remaining == 0
                        or (self._stopped and self._stopped())
                    ):
                        break
                    self._remaining -= 1
                after = os.fstat(stream.fileno())
                # Windows path stat and handle stat can use different ctime semantics.
                # Compare only values measured through an open handle.
                last_handle_time = after.st_ctime_ns
                if self._stamp(after) != stamp or after.st_ctime_ns != opened.st_ctime_ns:
                    raise OSError("file changed during scan")
            if offset == before.st_size:
                break
            yield None, None
        content_hash = digest.digest()
        if os.path.normcase(os.path.abspath(path)) == self.watched:
            self.watched_digest = content_hash
        yield before.st_mtime_ns, self._fingerprint(str(path), str(stamp), content_hash)
