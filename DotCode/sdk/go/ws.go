package dotcode

import (
	"bufio"
	"crypto/rand"
	"crypto/sha1"
	"crypto/tls"
	"encoding/base64"
	"encoding/binary"
	"errors"
	"fmt"
	"io"
	"net"
	"net/http"
	"net/url"
	"strings"
	"sync"
)

// msgConn carries one JSON-RPC message per Send/Recv: NDJSON over the stdio of `dotcode serve`, or one
// WebSocket text frame for `dotcode serve --port <n>`.
type msgConn interface {
	Send(msg []byte) error
	Recv() ([]byte, error)
	Close() error
}

type stdioConn struct {
	w       io.WriteCloser
	scanner *bufio.Scanner
}

func newStdioConn(w io.WriteCloser, r io.Reader) *stdioConn {
	s := bufio.NewScanner(r)
	s.Buffer(make([]byte, 1024*1024), 64*1024*1024)
	return &stdioConn{w: w, scanner: s}
}

func (c *stdioConn) Send(msg []byte) error {
	_, err := c.w.Write(append(msg, '\n'))
	return err
}

func (c *stdioConn) Recv() ([]byte, error) {
	for c.scanner.Scan() {
		line := c.scanner.Bytes()
		if len(strings.TrimSpace(string(line))) > 0 {
			return append([]byte(nil), line...), nil
		}
	}
	if err := c.scanner.Err(); err != nil {
		return nil, err
	}
	return nil, io.EOF
}

func (c *stdioConn) Close() error { return c.w.Close() }

// wsConn is a minimal RFC 6455 client (text frames, ping/pong, close), so the SDK keeps having no dependencies.
type wsConn struct {
	conn   net.Conn
	r      *bufio.Reader
	mu     sync.Mutex
	closed bool
}

const wsGUID = "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"

func dialWebSocket(rawURL, token string) (*wsConn, error) {
	u, err := url.Parse(rawURL)
	if err != nil {
		return nil, err
	}
	if u.Scheme != "ws" && u.Scheme != "wss" {
		return nil, fmt.Errorf("dotcode: expected a ws:// or wss:// URL, got %q", rawURL)
	}
	host := u.Host
	if u.Port() == "" {
		if u.Scheme == "wss" {
			host += ":443"
		} else {
			host += ":80"
		}
	}
	var conn net.Conn
	if u.Scheme == "wss" {
		conn, err = tls.Dial("tcp", host, &tls.Config{ServerName: u.Hostname()})
	} else {
		conn, err = net.Dial("tcp", host)
	}
	if err != nil {
		return nil, fmt.Errorf("dotcode: could not connect to the DotCode server at %s: %w", rawURL, err)
	}
	keyBytes := make([]byte, 16)
	_, _ = rand.Read(keyBytes)
	key := base64.StdEncoding.EncodeToString(keyBytes)
	path := u.RequestURI()
	var req strings.Builder
	fmt.Fprintf(&req, "GET %s HTTP/1.1\r\nHost: %s\r\nUpgrade: websocket\r\nConnection: Upgrade\r\n", path, host)
	fmt.Fprintf(&req, "Sec-WebSocket-Key: %s\r\nSec-WebSocket-Version: 13\r\n", key)
	if token != "" {
		fmt.Fprintf(&req, "Authorization: Bearer %s\r\n", token)
	}
	req.WriteString("\r\n")
	if _, err := conn.Write([]byte(req.String())); err != nil {
		conn.Close()
		return nil, err
	}
	r := bufio.NewReaderSize(conn, 64*1024)
	resp, err := http.ReadResponse(r, nil)
	if err != nil {
		conn.Close()
		return nil, fmt.Errorf("dotcode: could not connect to the DotCode server at %s: %w", rawURL, err)
	}
	if resp.StatusCode != http.StatusSwitchingProtocols {
		conn.Close()
		if resp.StatusCode == http.StatusUnauthorized {
			return nil, fmt.Errorf("dotcode: could not connect to the DotCode server at %s: the token was rejected", rawURL)
		}
		return nil, fmt.Errorf("dotcode: could not connect to the DotCode server at %s: %s", rawURL, resp.Status)
	}
	sum := sha1.Sum([]byte(key + wsGUID))
	if resp.Header.Get("Sec-WebSocket-Accept") != base64.StdEncoding.EncodeToString(sum[:]) {
		conn.Close()
		return nil, errors.New("dotcode: the server sent an invalid WebSocket handshake")
	}
	return &wsConn{conn: conn, r: r}, nil
}

func (c *wsConn) frame(opcode byte, payload []byte) error {
	c.mu.Lock()
	defer c.mu.Unlock()
	n := len(payload)
	head := []byte{0x80 | opcode}
	switch {
	case n < 126:
		head = append(head, 0x80|byte(n))
	case n < 1<<16:
		head = append(head, 0x80|126, byte(n>>8), byte(n))
	default:
		head = append(head, 0x80|127)
		head = binary.BigEndian.AppendUint64(head, uint64(n))
	}
	mask := make([]byte, 4)
	_, _ = rand.Read(mask)
	buf := make([]byte, 0, len(head)+4+n)
	buf = append(append(buf, head...), mask...)
	for i, b := range payload {
		buf = append(buf, b^mask[i&3])
	}
	_, err := c.conn.Write(buf)
	return err
}

func (c *wsConn) Send(msg []byte) error { return c.frame(0x1, msg) }

func (c *wsConn) Recv() ([]byte, error) {
	var message []byte
	for {
		var h [2]byte
		if _, err := io.ReadFull(c.r, h[:]); err != nil {
			return nil, err
		}
		opcode, n := h[0]&0x0F, uint64(h[1]&0x7F)
		switch n {
		case 126:
			var b [2]byte
			if _, err := io.ReadFull(c.r, b[:]); err != nil {
				return nil, err
			}
			n = uint64(binary.BigEndian.Uint16(b[:]))
		case 127:
			var b [8]byte
			if _, err := io.ReadFull(c.r, b[:]); err != nil {
				return nil, err
			}
			n = binary.BigEndian.Uint64(b[:])
		}
		var mask [4]byte
		masked := h[1]&0x80 != 0
		if masked {
			if _, err := io.ReadFull(c.r, mask[:]); err != nil {
				return nil, err
			}
		}
		data := make([]byte, n)
		if _, err := io.ReadFull(c.r, data); err != nil {
			return nil, err
		}
		if masked {
			for i := range data {
				data[i] ^= mask[i&3]
			}
		}
		switch opcode {
		case 0x8: // close
			c.mu.Lock()
			wasClosed := c.closed
			c.closed = true
			c.mu.Unlock()
			if !wasClosed {
				if len(data) > 2 {
					data = data[:2]
				}
				_ = c.frame(0x8, data)
			}
			return nil, io.EOF
		case 0x9: // ping
			_ = c.frame(0xA, data)
			continue
		case 0xA: // pong
			continue
		}
		message = append(message, data...)
		if h[0]&0x80 != 0 {
			return message, nil
		}
	}
}

func (c *wsConn) Close() error {
	c.mu.Lock()
	wasClosed := c.closed
	c.closed = true
	c.mu.Unlock()
	if !wasClosed {
		_ = c.frame(0x8, []byte{0x03, 0xE8})
	}
	return c.conn.Close()
}
