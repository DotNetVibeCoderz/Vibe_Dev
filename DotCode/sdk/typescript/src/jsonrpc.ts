import { EventEmitter } from "node:events";
import type { Readable, Writable } from "node:stream";

export class JsonRpcError extends Error {
  constructor(public readonly code: number, message: string) {
    super(message);
    this.name = "JsonRpcError";
  }
}

type RequestHandler = (method: string, params: any) => Promise<unknown>;

/** One JSON-RPC message per `send`/`message`: NDJSON over a stream, or one WebSocket text frame. */
export interface MessageTransport {
  send(text: string): void;
  onMessage(handler: (text: string) => void): void;
  onClose(handler: () => void): void;
  close(): void;
}

/** Newline-delimited JSON over a readable/writable pair (the stdio of `dotcode serve`). */
export function streamTransport(input: Readable, output: Writable): MessageTransport {
  let buffer = "";
  input.setEncoding("utf8");
  return {
    send: (text) => void output.write(text + "\n"),
    onMessage: (handler) =>
      void input.on("data", (chunk: string) => {
        buffer += chunk;
        let nl: number;
        while ((nl = buffer.indexOf("\n")) >= 0) {
          const line = buffer.slice(0, nl).trim();
          buffer = buffer.slice(nl + 1);
          if (line.length > 0) handler(line);
        }
      }),
    onClose: (handler) => void input.on("close", handler),
    close: () => void output.end(),
  };
}

/** Connects to `dotcode serve --port <n>` (WebSocket on localhost). The token goes in the query string because
 * the WHATWG WebSocket can't set an Authorization header. Needs Node 22+ (global WebSocket). */
export function webSocketTransport(url: string, token?: string): Promise<MessageTransport> {
  const WS = (globalThis as any).WebSocket;
  if (!WS) return Promise.reject(new Error("WebSocket is not available in this runtime (Node 22+ is required)"));
  const u = new URL(url);
  if (token) u.searchParams.set("token", token);
  const ws = new WS(u.toString());
  const handlers: Array<(text: string) => void> = [];
  const closers: Array<() => void> = [];
  const queued: string[] = [];
  let opened = false;
  ws.addEventListener("message", (e: any) => {
    const text = typeof e.data === "string" ? e.data : Buffer.from(e.data).toString("utf8");
    if (handlers.length === 0) queued.push(text);
    for (const h of handlers) h(text);
  });
  ws.addEventListener("close", () => closers.forEach((c) => c()));
  return new Promise((resolve, reject) => {
    ws.addEventListener("open", () => {
      opened = true;
      resolve({
        send: (text) => ws.send(text),
        onMessage: (handler) => {
          handlers.push(handler);
          for (const t of queued.splice(0)) handler(t);
        },
        onClose: (handler) => void closers.push(handler),
        close: () => ws.close(),
      });
    });
    ws.addEventListener("error", () => {
      if (!opened) reject(new Error(`Could not connect to the DotCode server at ${url} (is it running, and is the token right?)`));
    });
  });
}

/** JSON-RPC 2.0 peer (both directions: the server also sends requests to us). */
export class JsonRpcPeer extends EventEmitter {
  private nextId = 1;
  private readonly pending = new Map<number, { resolve: (v: any) => void; reject: (e: Error) => void }>();
  private readonly transport: MessageTransport;
  onRequest?: RequestHandler;

  constructor(input: Readable | MessageTransport, output?: Writable) {
    super();
    this.transport = "onMessage" in input ? input : streamTransport(input, output!);
    this.transport.onMessage((text) => {
      let msg: any;
      try {
        msg = JSON.parse(text);
      } catch {
        return;
      }
      this.dispatch(msg);
    });
    this.transport.onClose(() => {
      for (const p of this.pending.values()) p.reject(new Error("DotCode server connection closed"));
      this.pending.clear();
      this.emit("close");
    });
  }

  close() {
    this.transport.close();
  }

  private dispatch(msg: any) {
    if (msg.method === undefined) {
      const p = this.pending.get(msg.id);
      if (!p) return;
      this.pending.delete(msg.id);
      if (msg.error) p.reject(new JsonRpcError(msg.error.code, msg.error.message));
      else p.resolve(msg.result);
      return;
    }
    if (msg.id === undefined || msg.id === null) {
      this.emit("notification", msg.method, msg.params);
      return;
    }
    const handler = this.onRequest;
    Promise.resolve()
      .then(() => (handler ? handler(msg.method, msg.params) : Promise.reject(new JsonRpcError(-32601, `Method not found: ${msg.method}`))))
      .then(
        (result) => this.write({ jsonrpc: "2.0", id: msg.id, result: result ?? null }),
        (err: any) => this.write({ jsonrpc: "2.0", id: msg.id, error: { code: err?.code ?? -32603, message: String(err?.message ?? err) } }),
      );
  }

  request<T = any>(method: string, params: unknown = {}): Promise<T> {
    const id = this.nextId++;
    return new Promise<T>((resolve, reject) => {
      this.pending.set(id, { resolve, reject });
      this.write({ jsonrpc: "2.0", id, method, params });
    });
  }

  notify(method: string, params: unknown = {}) {
    this.write({ jsonrpc: "2.0", method, params });
  }

  private write(msg: unknown) {
    this.transport.send(JSON.stringify(msg));
  }
}
