"""The encrypted connection between the PCs of a multiplayer game.

Only the host opens a port; every friend's PC connects to it, so friends change nothing in
their routers. All connections are TLS 1.3 with a secret both sides know (a pre-shared key):
the join code. Without it the handshake fails, so a stranger who finds the port sees
nothing and reaches nothing, and a friend is sure to talk to the right host. There are no
certificates and no accounts.

The first line on a connection says what it is for:

* ``hello``: a friend arrives. It stays open as long as the friend is there.
* ``work``: a spare connection from a friend, for the host's use. The host's orchestrator
  sends jobs through it to the friend's orchestrator, which accepts them with a token that
  opens nothing but jobs and files (``service.FRIEND_PATHS``).
* ``game``: from a friend's game to the host's game.
* ``look``: a friend asks for the host's memory and models (``inspector.py``); one line answers.

Everything behind the connection stays on each PC's own loopback address.
"""

from __future__ import annotations

import asyncio
import base64
import contextlib
import hashlib
import json
import logging
import secrets
import socket
import ssl
import threading
from collections.abc import Awaitable, Callable, Coroutine
from typing import Any
from uuid import uuid4

from .service_protocol import ServiceError

log = logging.getLogger(__name__)

LOOPBACK = "127.0.0.1"
IDENTITY = "echocradle"
#: Spare connections a friend keeps ready for the host's requests.
SPARE = 4
CONNECT_SECONDS = 10.0
#: A stranger has this long for the handshake and the first line.
GREETING_SECONDS = 5.0
RECONNECT_SECONDS = 2.0
#: How long the host may take to describe its memory and models.
LOOK_SECONDS = 4.0
#: Friends at once, and open connections of all of them together.
FRIENDS_LIMIT = 7
CONNECTIONS_LIMIT = 256
_CHUNK = 64 * 1024

Stream = tuple[asyncio.StreamReader, asyncio.StreamWriter]


def new_code() -> str:
    return base64.b32encode(secrets.token_bytes(20)).decode("ascii")


def _context(code: str, *, server: bool) -> ssl.SSLContext:
    key = hashlib.sha256(b"echocradle multiplayer " + code.encode("ascii")).digest()
    context = ssl.SSLContext(ssl.PROTOCOL_TLS_SERVER if server else ssl.PROTOCOL_TLS_CLIENT)
    context.minimum_version = ssl.TLSVersion.TLSv1_3
    if server:
        context.set_psk_server_callback(
            lambda identity: key if identity == IDENTITY else b"", IDENTITY)
    else:
        # Both sides prove that they know the key; there is no certificate to check.
        context.check_hostname = False
        context.verify_mode = ssl.CERT_NONE
        context.set_psk_client_callback(lambda hint: (IDENTITY, key))
    return context


def home_address() -> str:
    """This PC's address in its own network (nothing is sent to find it)."""
    with socket.socket(socket.AF_INET, socket.SOCK_DGRAM) as probe:
        try:
            probe.connect(("192.0.2.1", 9))
            return str(probe.getsockname()[0])
        except OSError:
            return LOOPBACK


def parse_invitation(text: str) -> tuple[str, int, str]:
    """``203.0.113.5:5029#CODE`` -> address, port, code."""
    place, _, code = text.strip().partition("#")
    address, _, port = place.strip().rpartition(":")
    code = code.strip().upper()
    if (not address or not port.isdecimal() or not 1 <= int(port) <= 65535
            or any(c.isspace() for c in address) or not address.isascii()
            or not 16 <= len(code) <= 64 or not code.isalnum() or not code.isascii()):
        raise ServiceError("INVALID_INVITATION", "Expected address:port#code.")
    return address, int(port), code


def _keep_alive(writer: asyncio.StreamWriter) -> None:
    """Notice a PC that vanished, and keep the router's entry for a quiet connection."""
    raw = writer.get_extra_info("socket")
    raw.setsockopt(socket.SOL_SOCKET, socket.SO_KEEPALIVE, 1)
    raw.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPIDLE, 10)
    raw.setsockopt(socket.IPPROTO_TCP, socket.TCP_KEEPINTVL, 3)
    raw.setsockopt(socket.IPPROTO_TCP, socket.TCP_NODELAY, 1)


async def _send(writer: asyncio.StreamWriter, **line: Any) -> None:
    writer.write(json.dumps(line).encode("utf-8") + b"\n")
    await writer.drain()


async def _receive(reader: asyncio.StreamReader, seconds: float) -> dict[str, Any]:
    try:
        line = json.loads(await asyncio.wait_for(reader.readline(), seconds))
    except (ValueError, TimeoutError) as error:
        raise ConnectionError("no greeting") from error
    if not isinstance(line, dict):
        raise ConnectionError("no greeting")
    return line


async def _close(writer: asyncio.StreamWriter) -> None:
    writer.close()
    with contextlib.suppress(Exception):
        await asyncio.wait_for(writer.wait_closed(), 1)


async def _join(one: Stream, other: Stream) -> None:
    """Pass everything on between two connections until either ends."""
    async def pour(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        while data := await reader.read(_CHUNK):
            writer.write(data)
            await writer.drain()

    both = [asyncio.ensure_future(pour(one[0], other[1])),
            asyncio.ensure_future(pour(other[0], one[1]))]
    try:
        await asyncio.wait(both, return_when=asyncio.FIRST_COMPLETED)
    finally:
        for task in both:
            task.cancel()
        await asyncio.gather(*both, return_exceptions=True)
        await asyncio.gather(_close(one[1]), _close(other[1]))


class _Line:
    """One side of the connection: its own event loop, so neither the service nor a slow
    network holds up the other."""

    def __init__(self) -> None:
        self._loop = asyncio.new_event_loop()
        self._tasks: set[asyncio.Task[Any]] = set()
        self._servers: list[asyncio.Server] = []
        self._thread = threading.Thread(target=self._loop.run_forever, name="multiplayer",
                                        daemon=True)
        self._thread.start()

    def _run(self, work: Coroutine[Any, Any, Any], seconds: float = 30.0) -> Any:
        return asyncio.run_coroutine_threadsafe(work, self._loop).result(seconds)

    def _spawn(self, work: Coroutine[Any, Any, Any]) -> asyncio.Task[Any]:
        task = self._loop.create_task(work)
        self._tasks.add(task)
        task.add_done_callback(self._tasks.discard)
        return task

    async def _serve(self, handler: Callable[..., Awaitable[None]], address: str = LOOPBACK,
                     port: int = 0, **options: Any) -> asyncio.Server:
        async def guarded(reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
            task = asyncio.current_task()
            self._tasks.add(task)  # type: ignore[arg-type]
            try:
                await handler(reader, writer)
            except (OSError, asyncio.IncompleteReadError, TimeoutError):
                pass  # The other side went away or is no player.
            except asyncio.CancelledError:
                pass
            finally:
                self._tasks.discard(task)  # type: ignore[arg-type]
                writer.close()

        server = await asyncio.start_server(guarded, address, port, **options)
        self._servers.append(server)
        return server

    def close(self) -> None:
        """Hang up (blocking)."""
        async def stop() -> None:
            for server in self._servers:
                server.close()
            tasks = list(self._tasks)
            for task in tasks:
                task.cancel()
            await asyncio.gather(*tasks, return_exceptions=True)

        if self._loop.is_closed():
            return
        with contextlib.suppress(Exception):
            self._run(stop(), 5)
        self._loop.call_soon_threadsafe(self._loop.stop)
        self._thread.join(5)
        if not self._thread.is_alive():
            self._loop.close()


class _Friend:
    def __init__(self, name: str) -> None:
        self.name = name
        self.spare: asyncio.Queue[tuple[Stream, asyncio.Event]] = asyncio.Queue()


class Host(_Line):
    """The side with the open port."""

    def __init__(self, *, port: int, game_port: int,
                 arrived: Callable[[str, str, str], None], left: Callable[[str], None],
                 look: Callable[[], dict[str, Any]]) -> None:
        """``arrived(name, url, token)``: a friend's orchestrator answers at ``url`` (on this
        PC's loopback address); ``left(name)``; ``look()``: what friends may see of this PC's
        memory and models. All run on their own thread."""
        super().__init__()
        self.code, self.game_port = new_code(), game_port
        self._arrived, self._left, self._look = arrived, left, look
        self._friends: dict[str, _Friend] = {}
        self._open = 0
        try:
            server = self._run(self._serve(
                self._enter, "0.0.0.0", port, ssl=_context(self.code, server=True),
                ssl_handshake_timeout=GREETING_SECONDS))
        except OSError as error:
            self.close()
            raise ServiceError("PORT_IN_USE", "This port cannot be opened.", 409) from error
        self.port = server.sockets[0].getsockname()[1]

    async def _enter(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        if self._open >= CONNECTIONS_LIMIT:
            return
        self._open += 1
        try:
            _keep_alive(writer)
            greeting = await _receive(reader, GREETING_SECONDS)
            purpose, identity = greeting.get("for"), str(greeting.get("pc"))
            if purpose == "hello":
                await self._hello(identity, greeting, reader, writer)
            elif purpose == "game":
                await _join((reader, writer),
                            await asyncio.open_connection(LOOPBACK, self.game_port))
            elif purpose == "look" and identity in self._friends:
                await _send(writer, **await asyncio.to_thread(self._look))
            elif purpose == "work" and identity in self._friends:
                used = asyncio.Event()
                self._friends[identity].spare.put_nowait(((reader, writer), used))
                await used.wait()
        finally:
            self._open -= 1

    async def _hello(self, identity: str, greeting: dict[str, Any],
                     reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        token = greeting.get("token")
        if (not isinstance(token, str) or not token.isascii() or not 16 <= len(token) <= 256
                or identity in self._friends):
            return
        if len(self._friends) >= FRIENDS_LIMIT:
            await _send(writer, ok=False, code="GAME_FULL")
            return
        wanted = "".join(c for c in str(greeting.get("name", "")) if c.isprintable())[:40]
        names = {friend.name for friend in self._friends.values()}
        name, number = wanted.strip() or "PC", 2
        while name in names:
            name, number = f"{wanted.strip() or 'PC'} {number}", number + 1
        friend = self._friends[identity] = _Friend(name)

        async def request(near: asyncio.StreamReader, near_writer: asyncio.StreamWriter) -> None:
            while True:  # A spare connection may have died unnoticed.
                far, used = await asyncio.wait_for(friend.spare.get(), CONNECT_SECONDS)
                if not far[0].at_eof() and not far[1].is_closing():
                    break
                used.set()
            try:
                await _join((near, near_writer), far)
            finally:
                used.set()

        door = await self._serve(request)
        try:
            await _send(writer, ok=True, name=name)
            log.info("%s connected", name)
            url = f"http://{LOOPBACK}:{door.sockets[0].getsockname()[1]}"
            self._in_background(self._arrived, name, url, token)
            while await reader.read(_CHUNK):
                pass
        finally:
            log.info("%s left", name)
            door.close()
            self._servers.remove(door)
            del self._friends[identity]
            while not friend.spare.empty():
                friend.spare.get_nowait()[1].set()
            self._in_background(self._left, name)

    def _in_background(self, callback: Callable[..., None], *args: Any) -> None:
        threading.Thread(target=callback, args=args, name="multiplayer-friend",
                         daemon=True).start()

    def describe(self) -> dict[str, Any]:
        return {"role": "host", "port": self.port, "code": self.code,
                "home_address": home_address(),
                "friends": [friend.name for friend in list(self._friends.values())]}


class Guest(_Line):
    """A friend's side: connects to the host and comes back by itself after a break."""

    def __init__(self, invitation: str, *, name: str, service_port: int, token: str) -> None:
        self._address, self._port, code = parse_invitation(invitation)
        super().__init__()
        self._tls = _context(code, server=False)
        self._name, self._service_port, self._token = name, service_port, token
        self._pc = ""
        self._connected = False
        try:
            hello = self._run(self._arrive())
            door = self._run(self._serve(self._game))
        except BaseException:
            self.close()
            raise
        #: The host's game answers here, on this PC.
        self.game_port = door.sockets[0].getsockname()[1]
        self._loop.call_soon_threadsafe(lambda: self._spawn(self._stay(hello)))

    async def _dial(self, **greeting: Any) -> Stream:
        try:
            wire = await asyncio.wait_for(asyncio.to_thread(
                socket.create_connection, (self._address, self._port), CONNECT_SECONDS),
                CONNECT_SECONDS + 1)
        except (OSError, TimeoutError) as error:
            raise ServiceError("HOST_UNREACHABLE", "No game answers at this address.",
                               503) from error
        wire.setblocking(False)
        try:
            stream = await asyncio.wait_for(asyncio.open_connection(
                sock=wire, ssl=self._tls, server_hostname=IDENTITY), CONNECT_SECONDS)
            _keep_alive(stream[1])
            await _send(stream[1], pc=self._pc, **greeting)
        except (OSError, TimeoutError) as error:  # Something answers, but not with our code.
            wire.close()
            raise ServiceError("WRONG_CODE", "The host does not know this join code.",
                               403) from error
        return stream

    async def _arrive(self) -> Stream:
        self._pc = str(uuid4())
        stream = await self._dial(**{"for": "hello"}, name=self._name, token=self._token)
        try:
            answer = await _receive(stream[0], CONNECT_SECONDS)
        except (OSError, ssl.SSLError) as error:
            # TLS 1.3: the host's refusal arrives after this side's handshake is done.
            await _close(stream[1])
            raise ServiceError("WRONG_CODE", "The host does not know this join code.",
                               403) from error
        if answer.get("ok") is not True:
            await _close(stream[1])
            raise ServiceError("GAME_FULL", "No more players fit in this game.", 409)
        self._connected = True
        return stream

    async def _stay(self, hello: Stream) -> None:
        while True:
            spares = [self._spawn(self._spare()) for _ in range(SPARE)]
            try:
                with contextlib.suppress(OSError):
                    while await hello[0].read(_CHUNK):
                        pass
            finally:
                self._connected = False
                for task in spares:
                    task.cancel()
                await _close(hello[1])
            log.info("The connection to the host was lost")
            while not self._connected:
                await asyncio.sleep(RECONNECT_SECONDS)
                with contextlib.suppress(ServiceError, OSError):
                    hello = await self._arrive()

    async def _spare(self) -> None:
        """Keep one connection ready; once the host uses it, the next one takes its place."""
        while True:
            try:
                far = await self._dial(**{"for": "work"})
            except (ServiceError, OSError):
                await asyncio.sleep(RECONNECT_SECONDS)
                continue
            try:
                first = await far[0].read(_CHUNK)
            except OSError:
                first = b""
            except BaseException:
                far[1].close()
                raise
            if first:
                self._spawn(self._answer(far, first))
            else:
                await _close(far[1])
                await asyncio.sleep(0.2)

    async def _answer(self, far: Stream, first: bytes) -> None:
        try:
            near = await asyncio.open_connection(LOOPBACK, self._service_port)
            near[1].write(first)
            await _join(far, near)
        except OSError:
            await _close(far[1])

    def inspection(self) -> dict[str, Any] | None:
        """The host's memory and models (blocking); ``None`` when it does not answer."""
        async def ask() -> dict[str, Any]:
            far = await self._dial(**{"for": "look"})
            try:
                return await _receive(far[0], LOOK_SECONDS)
            finally:
                await _close(far[1])

        if not self._connected:
            return None
        try:
            return self._run(asyncio.wait_for(ask(), LOOK_SECONDS), LOOK_SECONDS + 1)
        except (ServiceError, OSError, TimeoutError):
            return None

    async def _game(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter) -> None:
        try:
            far = await self._dial(**{"for": "game"})
        except ServiceError as error:
            raise ConnectionError(error.code) from error
        await _join((reader, writer), far)

    def describe(self) -> dict[str, Any]:
        return {"role": "guest", "connected": self._connected, "game_port": self.game_port}
