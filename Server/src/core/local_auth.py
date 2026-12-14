"""Per-launch credentials shared with native clients through a local file."""

import errno
import os
import random
import secrets
import socket
import tempfile
import time
from contextlib import ExitStack, contextmanager
from ipaddress import ip_address
from pathlib import Path
from typing import Final, Iterator

from core.file_lock import file_lock

LOCAL_AUTH_HEADER: Final = "X-Unity-MCP-Token"
LOCAL_AUTH_TOKEN_ENV: Final = "UNITY_MCP_LOCAL_AUTH_TOKEN"
LOCAL_AUTH_FILE_ENV: Final = "UNITY_MCP_LOCAL_AUTH_TOKEN_FILE"


@contextmanager
def local_http_sockets(host: str, port: int) -> Iterator[list[socket.socket]]:
    """Own every resolved listener before making the launch credential discoverable."""
    resolved = socket.getaddrinfo(host, port, type=socket.SOCK_STREAM, flags=socket.AI_PASSIVE)
    addresses = dict.fromkeys(
        (family, kind, protocol, address) for family, kind, protocol, _, address in resolved
    )
    attempts = 8
    reusable_fixed_port = port != 0 and os.name != "nt"
    for attempt in range(attempts):
        with ExitStack() as stack:
            try:
                sockets = _bind_listeners(
                    stack,
                    addresses,
                    port,
                    retry_listen_collision=reusable_fixed_port and attempt + 1 < attempts,
                )
            except OSError as exc:
                # A port chosen for IPv4 may already be occupied on IPv6, or vice versa.
                if port or exc.errno != errno.EADDRINUSE or attempt + 1 == attempts:
                    raise
                continue
            if sockets is not None:
                if not sockets:
                    raise OSError(f"No addresses available for {host}:{port}")
                yield sockets
                return
        # Both reusable sockets can bind before either reaches listen(). Release
        # all addresses, then stagger fresh attempts to acquire the whole set.
        time.sleep(random.uniform(0, min(0.002 * 2**attempt, 0.032)))


def _bind_listeners(
    stack: ExitStack, addresses, port: int, *, retry_listen_collision: bool
) -> list[socket.socket] | None:
    sockets = []
    assigned_port = port
    for family, kind, protocol, address in addresses:
        if port == 0 and assigned_port:
            address = (address[0], assigned_port, *address[2:])
        try:
            listener = stack.enter_context(socket.socket(family, kind, protocol))
            if os.name == "nt":
                # The Windows socket option is absent from POSIX Python builds.
                # pylint: disable-next=no-member
                listener.setsockopt(socket.SOL_SOCKET, socket.SO_EXCLUSIVEADDRUSE, 1)
            else:
                listener.setsockopt(socket.SOL_SOCKET, socket.SO_REUSEADDR, 1)
            if family == socket.AF_INET6:
                listener.setsockopt(socket.IPPROTO_IPV6, socket.IPV6_V6ONLY, 1)
            listener.bind(address)
            try:
                listener.listen(socket.SOMAXCONN)
            except OSError as exc:
                if retry_listen_collision and exc.errno == errno.EADDRINUSE:
                    return None
                raise
        except OSError as exc:
            if exc.errno in (errno.EAFNOSUPPORT, errno.EPROTONOSUPPORT, errno.EADDRNOTAVAIL):
                continue
            raise
        assigned_port = listener.getsockname()[1]
        sockets.append(listener)
    return sockets


def local_auth_token_path(port: int) -> Path:
    """Resolve the shared file without exposing the token through HTTP or logs."""
    override = os.environ.get(LOCAL_AUTH_FILE_ENV)
    if override:
        return Path(override).expanduser()
    return Path.home() / ".unity-mcp" / "auth" / f"token-{port}"


def _tighten_default_directory(directory: Path) -> None:
    """mkdir never narrows an existing directory; narrow only the default one this user owns."""
    if os.name != "posix" or os.environ.get(LOCAL_AUTH_FILE_ENV):
        return
    try:
        status = directory.stat()
        getuid = getattr(os, "getuid", None)
        if getuid is not None and status.st_uid == getuid() and status.st_mode & 0o077:
            os.chmod(directory, 0o700)
    except OSError:
        pass


@contextmanager
def local_auth_token(port: int) -> Iterator[str]:
    """Own the token file for the launch lifetime before atomically publishing it."""
    path = local_auth_token_path(port)
    path.parent.mkdir(mode=0o700, parents=True, exist_ok=True)
    _tighten_default_directory(path.parent)
    # Normalize directory aliases without following an existing token-file symlink:
    # publication replaces that directory entry, matching the discovery contract.
    path = path.parent.resolve() / path.name
    with ExitStack() as stack:
        try:
            stack.enter_context(file_lock(path.with_name(path.name + ".lock"), wait=False))
        except BlockingIOError as error:
            raise BlockingIOError(
                "Local authentication token file is already owned by another server"
            ) from error
        token = secrets.token_urlsafe(32)
        fd, temporary_path = tempfile.mkstemp(prefix=".token-", dir=path.parent)
        try:
            # mkstemp creates mode 0600 on POSIX. Windows inherits the user's ACL.
            with os.fdopen(fd, "w", encoding="utf-8") as stream:
                stream.write(token)
            os.replace(temporary_path, path)
            try:
                yield token
            finally:
                # Preserve a file changed externally while this launch was running.
                if path.exists() and path.read_text(encoding="utf-8").strip() == token:
                    path.unlink()
        finally:
            Path(temporary_path).unlink(missing_ok=True)


def read_local_auth_token(host: str, port: int) -> str | None:
    """Read client credentials; never auto-send a loopback token to another host."""
    explicit_token = os.environ.get(LOCAL_AUTH_TOKEN_ENV)
    if explicit_token:
        return explicit_token.strip()
    normalized_host = host.strip("[]").lower()
    is_loopback = normalized_host == "localhost"
    if not is_loopback:
        try:
            is_loopback = ip_address(normalized_host).is_loopback
        except ValueError:
            is_loopback = False
    if not is_loopback and not os.environ.get(LOCAL_AUTH_FILE_ENV):
        return None
    try:
        return local_auth_token_path(port).read_text(encoding="utf-8").strip() or None
    except FileNotFoundError:
        return None
