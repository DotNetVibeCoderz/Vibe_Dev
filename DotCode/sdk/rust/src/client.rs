use crate::config::SessionConfig;
use crate::event::SessionEvent;
use crate::session::{Session, SessionShared};
use crate::types::{Error, ModelInfo, Result, SessionInfo, SessionMetadata};
use serde_json::{json, Value};
use std::collections::HashMap;
use crate::ws::{self, Incoming, Sink, StdioSink};
use std::io::{BufRead, BufReader};
use std::path::PathBuf;
use std::process::{Child, Command, Stdio};
use std::sync::atomic::{AtomicBool, AtomicI64, Ordering};
use std::sync::mpsc::{self, Sender};
use std::sync::{Arc, Mutex};
use std::thread;
use std::time::{Duration, Instant};

/// DotCode agent protocol version implemented by this SDK.
pub const PROTOCOL_VERSION: &str = "1.0";

/// How the SDK starts the DotCode server.
#[derive(Debug, Clone, Default)]
pub struct ClientOptions {
    /// The `dotcode` executable (or `dotcode.dll`, started with `dotnet`). Defaults to `$DOTCODE_CLI_PATH`, then
    /// `dotcode` on `PATH`.
    pub cli_path: Option<String>,
    /// Extra arguments for `dotcode serve`.
    pub cli_args: Vec<String>,
    /// Default working directory for sessions (and the server process).
    pub cwd: Option<PathBuf>,
    /// Extra environment variables for the server process.
    pub env: HashMap<String, String>,
    /// Connect to an already running `dotcode serve --port <n>` (e.g. `ws://127.0.0.1:8765`) instead of starting
    /// one. `cli_path`, `cli_args` and `env` are then ignored, and stopping only closes the connection.
    pub url: Option<String>,
    /// Bearer token of the server (`--token`); defaults to `$DOTCODE_SERVER_TOKEN`.
    pub token: Option<String>,
}

type Reply = std::result::Result<Value, Error>;

pub(crate) struct Inner {
    sink: Mutex<Option<Box<dyn Sink>>>,
    next_id: AtomicI64,
    pending: Mutex<HashMap<i64, Sender<Reply>>>,
    pub(crate) sessions: Mutex<HashMap<String, Arc<SessionShared>>>,
    /// Events of sessions still being created (the server may emit them before replying).
    early: Mutex<HashMap<String, Vec<SessionEvent>>>,
    opening: AtomicI64,
    closed: AtomicBool,
    pub(crate) default_cwd: Option<String>,
}

impl Inner {
    fn new(sink: Box<dyn Sink>, options: &ClientOptions) -> Inner {
        Inner {
            sink: Mutex::new(Some(sink)),
            next_id: AtomicI64::new(0),
            pending: Mutex::new(HashMap::new()),
            sessions: Mutex::new(HashMap::new()),
            early: Mutex::new(HashMap::new()),
            opening: AtomicI64::new(0),
            closed: AtomicBool::new(false),
            default_cwd: options
                .cwd
                .as_ref()
                .map(|p| p.to_string_lossy().into_owned()),
        }
    }

    fn write(&self, message: &Value) -> Result<()> {
        let data = serde_json::to_vec(message)?;
        let mut guard = self.sink.lock().unwrap();
        let sink = guard.as_mut().ok_or(Error::Closed)?;
        sink.send(&data)?;
        Ok(())
    }

    /// Sends a request and waits for its response (optionally with a timeout).
    pub(crate) fn call(
        &self,
        method: &str,
        params: Value,
        timeout: Option<Duration>,
    ) -> Result<Value> {
        if self.closed.load(Ordering::SeqCst) {
            return Err(Error::Closed);
        }
        let id = self.next_id.fetch_add(1, Ordering::SeqCst) + 1;
        let (tx, rx) = mpsc::channel();
        self.pending.lock().unwrap().insert(id, tx);
        if let Err(e) =
            self.write(&json!({"jsonrpc": "2.0", "id": id, "method": method, "params": params}))
        {
            self.pending.lock().unwrap().remove(&id);
            return Err(e);
        }
        let reply = match timeout {
            Some(t) => rx.recv_timeout(t).map_err(|_| Error::Timeout),
            None => rx.recv().map_err(|_| Error::Closed),
        };
        match reply {
            Ok(r) => r,
            Err(e) => {
                self.pending.lock().unwrap().remove(&id);
                Err(e)
            }
        }
    }

    fn session(&self, id: &str) -> Option<Arc<SessionShared>> {
        self.sessions.lock().unwrap().get(id).cloned()
    }

    fn fail_pending(&self) {
        self.closed.store(true, Ordering::SeqCst);
        for (_, tx) in self.pending.lock().unwrap().drain() {
            let _ = tx.send(Err(Error::Closed));
        }
    }
}

/// Owns the `dotcode serve` process and its sessions. Dropping the client shuts the server down.
pub struct Client {
    inner: Arc<Inner>,
    child: Mutex<Option<Child>>,
    /// Connected to a server we didn't start (connect mode): never ask it to shut down.
    remote: bool,
    /// Server version reported during the handshake.
    pub server_version: String,
}

impl Client {
    /// Starts `dotcode serve` (or connects to [`ClientOptions::url`]) and performs the protocol handshake.
    pub fn start(options: ClientOptions) -> Result<Client> {
        if let Some(url) = options.url.clone() {
            let token = options
                .token
                .clone()
                .or_else(|| std::env::var("DOTCODE_SERVER_TOKEN").ok());
            let (sink, mut reader) = ws::connect(&url, token.as_deref())?;
            let inner = Arc::new(Inner::new(Box::new(sink), &options));
            let r = Arc::clone(&inner);
            thread::Builder::new()
                .name("dotcode-sdk-reader".into())
                .spawn(move || {
                    read_loop(&r, || loop {
                        match reader.next() {
                            Incoming::Text(t) => return Some(t),
                            Incoming::Ping(d) => {
                                if let Some(s) = r.sink.lock().unwrap().as_mut() {
                                    let _ = s.pong(&d);
                                }
                            }
                            Incoming::Closed => return None,
                        }
                    })
                })
                .map_err(Error::Io)?;
            return Client::handshake(inner, None);
        }
        let cli = options
            .cli_path
            .clone()
            .or_else(|| {
                std::env::var("DOTCODE_CLI_PATH")
                    .ok()
                    .filter(|p| !p.is_empty())
            })
            .unwrap_or_else(|| "dotcode".to_string());
        let mut command = if cli.to_lowercase().ends_with(".dll") {
            let mut c = Command::new("dotnet");
            c.arg(&cli);
            c
        } else {
            Command::new(&cli)
        };
        command.arg("serve").args(&options.cli_args);
        if let Some(cwd) = &options.cwd {
            command.current_dir(cwd);
        }
        command
            .envs(&options.env)
            .stdin(Stdio::piped())
            .stdout(Stdio::piped())
            .stderr(Stdio::inherit());
        let mut child = command.spawn().map_err(|e| {
            Error::Spawn(format!(
                "could not start {cli:?} (install the DotCode CLI or set DOTCODE_CLI_PATH): {e}"
            ))
        })?;
        let stdin = child
            .stdin
            .take()
            .ok_or_else(|| Error::Spawn("no stdin".into()))?;
        let stdout = child
            .stdout
            .take()
            .ok_or_else(|| Error::Spawn("no stdout".into()))?;
        let inner = Arc::new(Inner::new(Box::new(StdioSink(stdin)), &options));
        let reader = Arc::clone(&inner);
        thread::Builder::new()
            .name("dotcode-sdk-reader".into())
            .spawn(move || {
                let mut lines = BufReader::with_capacity(1 << 20, stdout).lines();
                read_loop(&reader, || loop {
                    match lines.next() {
                        Some(Ok(l)) if l.trim().is_empty() => continue,
                        Some(Ok(l)) => return Some(l),
                        _ => return None,
                    }
                })
            })
            .map_err(Error::Io)?;
        Client::handshake(inner, Some(child))
    }

    fn handshake(inner: Arc<Inner>, child: Option<Child>) -> Result<Client> {
        let remote = child.is_none();
        let mut client = Client {
            inner,
            child: Mutex::new(child),
            remote,
            server_version: String::new(),
        };
        let init = client.inner.call(
            "initialize",
            json!({
                "protocolVersion": PROTOCOL_VERSION,
                "clientInfo": {"name": "dotcode-sdk-rust", "version": env!("CARGO_PKG_VERSION")},
                "capabilities": {"permissions": true, "questions": true}
            }),
            Some(Duration::from_secs(60)),
        );
        match init {
            Ok(v) => {
                client.server_version = v["serverInfo"]["version"]
                    .as_str()
                    .unwrap_or_default()
                    .to_string();
                Ok(client)
            }
            Err(e) => {
                client.shutdown();
                Err(e)
            }
        }
    }

    /// Creates a session. Without a permission handler it is deny-by-default.
    pub fn create_session(&self, config: SessionConfig) -> Result<Session> {
        self.open("session.create", config, None)
    }

    /// Reopens a saved session.
    pub fn resume_session(&self, session_id: &str, config: SessionConfig) -> Result<Session> {
        self.open(
            "session.resume",
            config,
            Some(json!({"sessionId": session_id, "fork": false})),
        )
    }

    /// Continues a saved session under a new id, leaving the original transcript untouched.
    pub fn fork_session(&self, session_id: &str, config: SessionConfig) -> Result<Session> {
        self.open(
            "session.resume",
            config,
            Some(json!({"sessionId": session_id, "fork": true})),
        )
    }

    fn open(&self, method: &str, config: SessionConfig, extra: Option<Value>) -> Result<Session> {
        let mut params = config.wire(self.inner.default_cwd.as_deref());
        if let (Some(Value::Object(extra)), Value::Object(map)) = (extra, &mut params) {
            map.extend(extra);
        }
        self.inner.opening.fetch_add(1, Ordering::SeqCst);
        let reply = self.inner.call(method, params, None);
        let result = (|| {
            let info: SessionInfo = serde_json::from_value(reply?)?;
            let shared = Arc::new(SessionShared::new(config, &info));
            self.inner
                .sessions
                .lock()
                .unwrap()
                .insert(info.session_id.clone(), Arc::clone(&shared));
            let early = self
                .inner
                .early
                .lock()
                .unwrap()
                .remove(&info.session_id)
                .unwrap_or_default();
            for e in early {
                shared.dispatch(e);
            }
            Ok(Session::new(Arc::clone(&self.inner), shared, info))
        })();
        if self.inner.opening.fetch_sub(1, Ordering::SeqCst) == 1 {
            self.inner.early.lock().unwrap().clear();
        }
        result
    }

    /// Models offered by the configured providers.
    pub fn list_models(&self) -> Result<Vec<ModelInfo>> {
        let v = self
            .inner
            .call("models.list", json!({"cwd": self.inner.default_cwd}), None)?;
        Ok(serde_json::from_value(v["models"].clone()).unwrap_or_default())
    }

    /// Saved sessions for the working directory.
    pub fn list_sessions(&self) -> Result<Vec<SessionMetadata>> {
        let v = self
            .inner
            .call("session.list", json!({"cwd": self.inner.default_cwd}), None)?;
        Ok(serde_json::from_value(v["sessions"].clone()).unwrap_or_default())
    }

    /// Round-trips a message to the server.
    pub fn ping(&self) -> Result<()> {
        self.inner
            .call("ping", json!({}), Some(Duration::from_secs(30)))
            .map(|_| ())
    }

    /// Shuts the server down gracefully (also done on drop).
    pub fn stop(mut self) -> Result<()> {
        self.shutdown();
        Ok(())
    }

    /// Kills the server without a graceful shutdown.
    pub fn force_stop(self) {
        if let Some(mut child) = self.child.lock().unwrap().take() {
            let _ = child.kill();
            let _ = child.wait();
        }
        if let Some(mut sink) = self.inner.sink.lock().unwrap().take() {
            sink.close();
        }
        self.inner.fail_pending();
    }

    fn shutdown(&mut self) {
        if !self.remote && !self.inner.closed.load(Ordering::SeqCst) {
            let _ = self
                .inner
                .call("shutdown", json!({}), Some(Duration::from_millis(1500)));
        }
        if let Some(mut sink) = self.inner.sink.lock().unwrap().take() {
            sink.close();
        }
        if let Some(mut child) = self.child.lock().unwrap().take() {
            let deadline = Instant::now() + Duration::from_secs(3);
            loop {
                match child.try_wait() {
                    Ok(Some(_)) => break,
                    Ok(None) if Instant::now() < deadline => {
                        thread::sleep(Duration::from_millis(50))
                    }
                    _ => {
                        let _ = child.kill();
                        let _ = child.wait();
                        break;
                    }
                }
            }
        }
        self.inner.fail_pending();
    }
}

impl Drop for Client {
    fn drop(&mut self) {
        self.shutdown();
    }
}

fn read_loop(inner: &Arc<Inner>, mut next: impl FnMut() -> Option<String>) {
    while let Some(line) = next() {
        let Ok(msg) = serde_json::from_str::<Value>(&line) else {
            continue;
        };
        let method = msg.get("method").and_then(Value::as_str);
        let id = msg.get("id").filter(|v| !v.is_null());
        match (method, id) {
            // Response to one of our requests.
            (None, Some(id)) => {
                let Some(id) = id.as_i64() else { continue };
                if let Some(tx) = inner.pending.lock().unwrap().remove(&id) {
                    let reply = match msg.get("error") {
                        Some(err) if !err.is_null() => Err(Error::Rpc {
                            code: err["code"].as_i64().unwrap_or(0),
                            message: err["message"].as_str().unwrap_or("error").to_string(),
                        }),
                        _ => Ok(msg.get("result").cloned().unwrap_or(Value::Null)),
                    };
                    let _ = tx.send(reply);
                }
            }
            // Engine event for a session.
            (Some("session.event"), None) => {
                let params = &msg["params"];
                let Some(session_id) = params["sessionId"].as_str() else {
                    continue;
                };
                let event = SessionEvent::parse(&params["event"]);
                match inner.session(session_id) {
                    Some(session) => session.dispatch(event),
                    None if inner.opening.load(Ordering::SeqCst) > 0 => {
                        inner
                            .early
                            .lock()
                            .unwrap()
                            .entry(session_id.to_string())
                            .or_default()
                            .push(event);
                    }
                    None => {}
                }
            }
            // Server → client request (permission, question, plan review, host tool): answered on a worker thread
            // so a slow handler never blocks event delivery.
            (Some(method), Some(id)) => {
                let inner = Arc::clone(&inner);
                let method = method.to_string();
                let id = id.clone();
                let params = msg.get("params").cloned().unwrap_or(Value::Null);
                thread::spawn(move || {
                    let session = params["sessionId"].as_str().and_then(|s| inner.session(s));
                    let answer = match session {
                        None => {
                            json!({"jsonrpc": "2.0", "id": id, "error": {"code": -32001, "message": "unknown session"}})
                        }
                        Some(s) => match s.handle_server_request(&method, &params) {
                            Ok(result) => json!({"jsonrpc": "2.0", "id": id, "result": result}),
                            Err(message) => {
                                json!({"jsonrpc": "2.0", "id": id, "error": {"code": -32603, "message": message}})
                            }
                        },
                    };
                    let _ = inner.write(&answer);
                });
            }
            _ => {}
        }
    }
    inner.fail_pending();
}
