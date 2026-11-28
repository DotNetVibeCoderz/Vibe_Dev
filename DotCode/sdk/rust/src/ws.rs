//! Minimal RFC 6455 WebSocket client for connect mode (`dotcode serve --port <n>` listens on 127.0.0.1), so the
//! SDK needs no extra dependencies. Plain `ws://` only; text frames, ping/pong, close.

use crate::types::{Error, Result};
use std::collections::hash_map::RandomState;
use std::hash::{BuildHasher, Hasher};
use std::io::{self, BufRead, BufReader, Read, Write};
use std::net::{Shutdown, TcpStream};

const GUID: &str = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11";

/// Outgoing half of a connection: NDJSON to the server's stdin, or WebSocket frames.
pub(crate) trait Sink: Send {
    fn send(&mut self, msg: &[u8]) -> io::Result<()>;
    fn pong(&mut self, _data: &[u8]) -> io::Result<()> {
        Ok(())
    }
    fn close(&mut self) {}
}

pub(crate) struct StdioSink(pub std::process::ChildStdin);

impl Sink for StdioSink {
    fn send(&mut self, msg: &[u8]) -> io::Result<()> {
        self.0.write_all(msg)?;
        self.0.write_all(b"\n")?;
        self.0.flush()
    }
}

pub(crate) struct WsSink {
    stream: TcpStream,
    closed: bool,
}

impl WsSink {
    fn frame(&mut self, opcode: u8, payload: &[u8]) -> io::Result<()> {
        let mut buf = Vec::with_capacity(payload.len() + 14);
        buf.push(0x80 | opcode);
        let n = payload.len();
        if n < 126 {
            buf.push(0x80 | n as u8);
        } else if n < 1 << 16 {
            buf.push(0x80 | 126);
            buf.extend_from_slice(&(n as u16).to_be_bytes());
        } else {
            buf.push(0x80 | 127);
            buf.extend_from_slice(&(n as u64).to_be_bytes());
        }
        let mask = random_bytes::<4>();
        buf.extend_from_slice(&mask);
        buf.extend(payload.iter().enumerate().map(|(i, b)| b ^ mask[i & 3]));
        self.stream.write_all(&buf)
    }
}

impl Sink for WsSink {
    fn send(&mut self, msg: &[u8]) -> io::Result<()> {
        self.frame(0x1, msg)
    }
    fn pong(&mut self, data: &[u8]) -> io::Result<()> {
        self.frame(0xA, data)
    }
    fn close(&mut self) {
        if !self.closed {
            self.closed = true;
            let _ = self.frame(0x8, &1000u16.to_be_bytes());
        }
        let _ = self.stream.shutdown(Shutdown::Both);
    }
}

/// Incoming half: one text message at a time.
pub(crate) enum Incoming {
    Text(String),
    Ping(Vec<u8>),
    Closed,
}

pub(crate) struct WsReader {
    reader: BufReader<TcpStream>,
}

impl WsReader {
    pub(crate) fn next(&mut self) -> Incoming {
        match self.read_message() {
            Ok(m) => m,
            Err(_) => Incoming::Closed,
        }
    }

    fn read_message(&mut self) -> io::Result<Incoming> {
        let mut message = Vec::new();
        loop {
            let mut h = [0u8; 2];
            self.reader.read_exact(&mut h)?;
            let opcode = h[0] & 0x0F;
            let mut n = (h[1] & 0x7F) as u64;
            if n == 126 {
                let mut b = [0u8; 2];
                self.reader.read_exact(&mut b)?;
                n = u16::from_be_bytes(b) as u64;
            } else if n == 127 {
                let mut b = [0u8; 8];
                self.reader.read_exact(&mut b)?;
                n = u64::from_be_bytes(b);
            }
            let mask = if h[1] & 0x80 != 0 {
                let mut m = [0u8; 4];
                self.reader.read_exact(&mut m)?;
                Some(m)
            } else {
                None
            };
            let mut data = vec![0u8; n as usize];
            self.reader.read_exact(&mut data)?;
            if let Some(m) = mask {
                for (i, b) in data.iter_mut().enumerate() {
                    *b ^= m[i & 3];
                }
            }
            match opcode {
                0x8 => return Ok(Incoming::Closed),
                0x9 => return Ok(Incoming::Ping(data)),
                0xA => continue,
                _ => {}
            }
            message.extend_from_slice(&data);
            if h[0] & 0x80 != 0 {
                return Ok(Incoming::Text(
                    String::from_utf8_lossy(&message).into_owned(),
                ));
            }
        }
    }
}

/// Connects and performs the opening handshake.
pub(crate) fn connect(url: &str, token: Option<&str>) -> Result<(WsSink, WsReader)> {
    let rest = url
        .strip_prefix("ws://")
        .ok_or_else(|| Error::Spawn(format!("expected a ws:// URL, got {url:?}")))?;
    let (authority, path) = match rest.find('/') {
        Some(i) => (&rest[..i], &rest[i..]),
        None => match rest.find('?') {
            Some(i) => (&rest[..i], &rest[i..]),
            None => (rest, "/"),
        },
    };
    let path = if path.starts_with('?') {
        format!("/{path}")
    } else {
        path.to_string()
    };
    let addr = if authority.contains(':') {
        authority.to_string()
    } else {
        format!("{authority}:80")
    };
    let fail = |why: String| {
        Error::Spawn(format!(
            "could not connect to the DotCode server at {url}: {why}"
        ))
    };
    let mut stream = TcpStream::connect(&addr).map_err(|e| fail(e.to_string()))?;
    let key = base64(&random_bytes::<16>());
    let mut request = format!(
        "GET {path} HTTP/1.1\r\nHost: {addr}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n\
         Sec-WebSocket-Key: {key}\r\nSec-WebSocket-Version: 13\r\n"
    );
    if let Some(t) = token.filter(|t| !t.is_empty()) {
        request.push_str(&format!("Authorization: Bearer {t}\r\n"));
    }
    request.push_str("\r\n");
    stream
        .write_all(request.as_bytes())
        .map_err(|e| fail(e.to_string()))?;
    let mut reader = BufReader::with_capacity(1 << 20, stream.try_clone().map_err(Error::Io)?);
    let mut status = String::new();
    reader
        .read_line(&mut status)
        .map_err(|e| fail(e.to_string()))?;
    let mut accept = String::new();
    loop {
        let mut line = String::new();
        if reader
            .read_line(&mut line)
            .map_err(|e| fail(e.to_string()))?
            == 0
        {
            break;
        }
        let line = line.trim_end();
        if line.is_empty() {
            break;
        }
        if let Some((name, value)) = line.split_once(':') {
            if name.eq_ignore_ascii_case("sec-websocket-accept") {
                accept = value.trim().to_string();
            }
        }
    }
    if !status.contains(" 101 ") {
        let why = if status.contains(" 401") {
            "the token was rejected".to_string()
        } else if status.is_empty() {
            "the connection was closed".to_string()
        } else {
            status.trim().to_string()
        };
        return Err(fail(why));
    }
    if accept != base64(&sha1(format!("{key}{GUID}").as_bytes())) {
        return Err(fail("invalid WebSocket handshake".into()));
    }
    Ok((
        WsSink {
            stream,
            closed: false,
        },
        WsReader { reader },
    ))
}

fn random_bytes<const N: usize>() -> [u8; N] {
    let mut out = [0u8; N];
    for chunk in out.chunks_mut(8) {
        let mut h = RandomState::new().build_hasher();
        h.write_u64(
            std::time::SystemTime::now()
                .duration_since(std::time::UNIX_EPOCH)
                .map(|d| d.as_nanos() as u64)
                .unwrap_or(0),
        );
        let v = h.finish().to_le_bytes();
        chunk.copy_from_slice(&v[..chunk.len()]);
    }
    out
}

fn base64(data: &[u8]) -> String {
    const T: &[u8; 64] = b"ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789+/";
    let mut s = String::with_capacity(data.len().div_ceil(3) * 4);
    for c in data.chunks(3) {
        let b = [c[0], *c.get(1).unwrap_or(&0), *c.get(2).unwrap_or(&0)];
        let n = (b[0] as u32) << 16 | (b[1] as u32) << 8 | b[2] as u32;
        s.push(T[(n >> 18) as usize & 63] as char);
        s.push(T[(n >> 12) as usize & 63] as char);
        s.push(if c.len() > 1 {
            T[(n >> 6) as usize & 63] as char
        } else {
            '='
        });
        s.push(if c.len() > 2 {
            T[n as usize & 63] as char
        } else {
            '='
        });
    }
    s
}

/// SHA-1, used only for the handshake's Sec-WebSocket-Accept check.
fn sha1(data: &[u8]) -> [u8; 20] {
    let mut h: [u32; 5] = [0x67452301, 0xEFCDAB89, 0x98BADCFE, 0x10325476, 0xC3D2E1F0];
    let mut msg = data.to_vec();
    let bit_len = (data.len() as u64).wrapping_mul(8);
    msg.push(0x80);
    while msg.len() % 64 != 56 {
        msg.push(0);
    }
    msg.extend_from_slice(&bit_len.to_be_bytes());
    for block in msg.chunks(64) {
        let mut w = [0u32; 80];
        for i in 0..16 {
            w[i] = u32::from_be_bytes([
                block[4 * i],
                block[4 * i + 1],
                block[4 * i + 2],
                block[4 * i + 3],
            ]);
        }
        for i in 16..80 {
            w[i] = (w[i - 3] ^ w[i - 8] ^ w[i - 14] ^ w[i - 16]).rotate_left(1);
        }
        let [mut a, mut b, mut c, mut d, mut e] = h;
        for (i, wi) in w.iter().enumerate() {
            let (f, k) = match i {
                0..=19 => ((b & c) | (!b & d), 0x5A827999),
                20..=39 => (b ^ c ^ d, 0x6ED9EBA1),
                40..=59 => ((b & c) | (b & d) | (c & d), 0x8F1BBCDC),
                _ => (b ^ c ^ d, 0xCA62C1D6),
            };
            let t = a
                .rotate_left(5)
                .wrapping_add(f)
                .wrapping_add(e)
                .wrapping_add(k)
                .wrapping_add(*wi);
            e = d;
            d = c;
            c = b.rotate_left(30);
            b = a;
            a = t;
        }
        for (x, y) in h.iter_mut().zip([a, b, c, d, e]) {
            *x = x.wrapping_add(y);
        }
    }
    let mut out = [0u8; 20];
    for (i, v) in h.iter().enumerate() {
        out[4 * i..4 * i + 4].copy_from_slice(&v.to_be_bytes());
    }
    out
}

#[cfg(test)]
mod tests {
    #[test]
    fn handshake_accept_matches_rfc_6455_example() {
        // RFC 6455 §1.3: key "dGhlIHNhbXBsZSBub25jZQ==" → accept "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=".
        let accept = super::base64(&super::sha1(
            format!("dGhlIHNhbXBsZSBub25jZQ=={}", super::GUID).as_bytes(),
        ));
        assert_eq!(accept, "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=");
    }
}
