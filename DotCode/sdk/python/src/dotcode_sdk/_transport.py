"""Message transports for the JSON-RPC connection: NDJSON over the stdio of ``dotcode serve``, or a WebSocket
to ``dotcode serve --port <n>``. The WebSocket client is a small RFC 6455 implementation on asyncio streams, so
the SDK keeps having no dependencies."""
from __future__ import annotations

import asyncio
import base64
import hashlib
import os
import struct
from typing import Optional
from urllib.parse import urlsplit

_GUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"


class Transport:
    async def send(self, text: str) -> None:
        raise NotImplementedError

    async def recv(self) -> Optional[str]:
        """The next message, or ``None`` when the connection is closed."""
        raise NotImplementedError

    async def close(self) -> None:
        raise NotImplementedError


class StdioTransport(Transport):
    def __init__(self, proc: "asyncio.subprocess.Process"):
        assert proc.stdin and proc.stdout
        self._stdin = proc.stdin
        self._stdout = proc.stdout
        self._lock = asyncio.Lock()

    async def send(self, text: str) -> None:
        async with self._lock:
            self._stdin.write((text + "\n").encode("utf-8"))
            await self._stdin.drain()

    async def recv(self) -> Optional[str]:
        while True:
            line = await self._stdout.readline()
            if not line:
                return None
            text = line.decode("utf-8").strip()
            if text:
                return text

    async def close(self) -> None:
        self._stdin.close()


class WebSocketTransport(Transport):
    def __init__(self, reader: asyncio.StreamReader, writer: asyncio.StreamWriter):
        self._reader = reader
        self._writer = writer
        self._lock = asyncio.Lock()
        self._closed = False

    @classmethod
    async def connect(cls, url: str, token: Optional[str] = None) -> "WebSocketTransport":
        u = urlsplit(url)
        if u.scheme not in ("ws", "wss"):
            raise ValueError(f"Expected a ws:// or wss:// URL, got {url!r}")
        host = u.hostname or "127.0.0.1"
        port = u.port or (443 if u.scheme == "wss" else 80)
        try:
            reader, writer = await asyncio.open_connection(host, port, ssl=(u.scheme == "wss") or None,
                                                           limit=64 * 1024 * 1024)
        except OSError as e:
            raise RuntimeError(f"Could not connect to the DotCode server at {url} ({e})") from e
        key = base64.b64encode(os.urandom(16)).decode()
        path = (u.path or "/") + (f"?{u.query}" if u.query else "")
        headers = [f"GET {path} HTTP/1.1", f"Host: {host}:{port}", "Upgrade: websocket", "Connection: Upgrade",
                   f"Sec-WebSocket-Key: {key}", "Sec-WebSocket-Version: 13"]
        if token:
            headers.append(f"Authorization: Bearer {token}")
        writer.write(("\r\n".join(headers) + "\r\n\r\n").encode())
        await writer.drain()
        try:
            head = await reader.readuntil(b"\r\n\r\n")
        except (asyncio.IncompleteReadError, asyncio.LimitOverrunError):
            head = b""
        lines = head.decode("latin-1").split("\r\n")
        status = lines[0] if lines else ""
        if " 101 " not in status + " ":
            writer.close()
            reason = "the token was rejected" if " 401" in status else (status or "the connection was closed")
            raise RuntimeError(f"Could not connect to the DotCode server at {url}: {reason}")
        accept = base64.b64encode(hashlib.sha1((key + _GUID).encode()).digest()).decode()
        got = next((l.split(":", 1)[1].strip() for l in lines[1:] if l.lower().startswith("sec-websocket-accept:")), "")
        if got != accept:
            writer.close()
            raise RuntimeError("The DotCode server sent an invalid WebSocket handshake")
        return cls(reader, writer)

    async def _frame(self, opcode: int, payload: bytes) -> None:
        mask = os.urandom(4)
        n = len(payload)
        if n < 126:
            head = struct.pack("!BB", 0x80 | opcode, 0x80 | n)
        elif n < 1 << 16:
            head = struct.pack("!BBH", 0x80 | opcode, 0x80 | 126, n)
        else:
            head = struct.pack("!BBQ", 0x80 | opcode, 0x80 | 127, n)
        masked = bytes(b ^ mask[i & 3] for i, b in enumerate(payload))
        async with self._lock:
            self._writer.write(head + mask + masked)
            await self._writer.drain()

    async def send(self, text: str) -> None:
        await self._frame(0x1, text.encode("utf-8"))

    async def recv(self) -> Optional[str]:
        parts: list[bytes] = []
        try:
            while True:
                b0, b1 = await self._reader.readexactly(2)
                opcode, n = b0 & 0x0F, b1 & 0x7F
                if n == 126:
                    (n,) = struct.unpack("!H", await self._reader.readexactly(2))
                elif n == 127:
                    (n,) = struct.unpack("!Q", await self._reader.readexactly(8))
                mask = await self._reader.readexactly(4) if b1 & 0x80 else None
                data = await self._reader.readexactly(n)
                if mask:
                    data = bytes(b ^ mask[i & 3] for i, b in enumerate(data))
                if opcode == 0x8:  # close
                    if not self._closed:
                        self._closed = True
                        try:
                            await self._frame(0x8, data[:2])
                        except (ConnectionError, OSError):
                            pass
                    return None
                if opcode == 0x9:  # ping
                    await self._frame(0xA, data)
                    continue
                if opcode == 0xA:
                    continue
                parts.append(data)
                if b0 & 0x80:
                    return b"".join(parts).decode("utf-8")
        except (asyncio.IncompleteReadError, ConnectionError, OSError):
            return None

    async def close(self) -> None:
        if not self._closed:
            self._closed = True
            try:
                await self._frame(0x8, struct.pack("!H", 1000))
            except (ConnectionError, OSError):
                pass
        self._writer.close()

