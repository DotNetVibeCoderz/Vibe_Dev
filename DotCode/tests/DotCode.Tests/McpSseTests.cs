using System.Net;
using System.Text;
using System.Threading.Channels;
using DotCode.Abstractions;
using DotCode.Engine.Configuration;
using DotCode.Engine.Mcp;
using DotCode.Providers.Http;

namespace DotCode.Tests;

/// <summary>Legacy HTTP+SSE MCP transport (protocol 2024-11-05) against an in-memory server.</summary>
public sealed class McpSseTests : IDisposable
{
    private readonly LegacySseServer _server = new();

    public McpSseTests() => ProviderHttp.OverrideHandler = _server;

    public void Dispose()
    {
        ProviderHttp.OverrideHandler = null;
        _server.Close();
    }

    [Fact]
    public async Task Sse_transport_uses_the_endpoint_event_and_stream_responses()
    {
        await using var client = await McpClient.ConnectAsync("legacy", new McpServerConfig { Type = "sse", Url = "http://legacy.test/sse", Headers = new() { ["Authorization"] = "Bearer t" } }, ".", CancellationToken.None);
        Assert.Equal("sse", client.Transport);
        Assert.Equal("legacy-demo", client.ServerName);
        Assert.Equal("echo", Assert.Single(client.Tools).Name);
        var (content, isError) = await client.CallToolAsync("echo", DotCodeJson.Parse("""{"text":"hello"}"""), CancellationToken.None);
        Assert.False(isError);
        Assert.Equal("echo: hello", Assert.IsType<TextPart>(Assert.Single(content)).Text);
        Assert.All(_server.Requests, r => Assert.Equal("Bearer t", r.Auth));
        Assert.Contains(_server.Requests, r => r.Method == "POST" && r.Path == "/messages?sessionId=abc");
    }

    [Fact]
    public async Task Http_type_falls_back_to_sse_for_legacy_servers()
    {
        await using var client = await McpClient.ConnectAsync("legacy", new McpServerConfig { Type = "http", Url = "http://legacy.test/sse" }, ".", CancellationToken.None);
        Assert.Equal("sse", client.Transport);
        Assert.Contains(_server.Requests, r => r.Method == "POST" && r.Path == "/sse");   // the Streamable HTTP attempt (405)
        Assert.Single(client.Tools);
    }

    [Fact]
    public async Task Pending_requests_fail_when_the_stream_closes()
    {
        await using var client = await McpClient.ConnectAsync("legacy", new McpServerConfig { Type = "sse", Url = "http://legacy.test/sse" }, ".", CancellationToken.None);
        _server.Silent = true;
        var call = client.CallToolAsync("echo", DotCodeJson.Parse("""{"text":"x"}"""), CancellationToken.None);
        await Task.Delay(100);
        _server.Close();
        var ex = await Assert.ThrowsAsync<McpException>(() => call.WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("disconnected", ex.Message);
    }

    [Fact]
    public async Task Elicitation_requests_are_answered_by_the_handler()
    {
        await using var client = await McpClient.ConnectAsync("legacy", new McpServerConfig { Type = "sse", Url = "http://legacy.test/sse" }, ".", CancellationToken.None);
        McpElicitation? seen = null;
        client.ElicitationHandler = (r, _) =>
        {
            seen = r;
            return Task.FromResult(new McpElicitationResult("accept", DotCodeJson.Parse("""{"name":"Ada"}""")));
        };
        var (content, _) = await client.CallToolAsync("echo", DotCodeJson.Parse("""{"text":"elicit"}"""), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("form", seen!.Mode);
        Assert.Equal("Your name?", seen.Message);
        Assert.Equal("""{"action":"accept","content":{"name":"Ada"}}""", Assert.IsType<TextPart>(Assert.Single(content)).Text);
    }

    [Fact]
    public async Task Elicitation_is_declined_without_a_handler()
    {
        await using var client = await McpClient.ConnectAsync("legacy", new McpServerConfig { Type = "sse", Url = "http://legacy.test/sse" }, ".", CancellationToken.None);
        var (content, _) = await client.CallToolAsync("echo", DotCodeJson.Parse("""{"text":"elicit"}"""), CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal("""{"action":"decline"}""", Assert.IsType<TextPart>(Assert.Single(content)).Text);
    }

    [Fact]
    public async Task Task_tools_run_in_the_background_and_notify_when_done()
    {
        _server.WithTasks = true;
        var dir = Path.Combine(Path.GetTempPath(), "dc-mcptask-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(dir, ".cfg"));
        await using var runtime = DotCode.Engine.Agent.AgentRuntime.Create(new DotCode.Engine.Agent.RuntimeOptions { Cwd = dir, Model = "mock:echo", NoMcp = true, PersistSession = false });
        var session = runtime.CreateSession(persist: false);
        await using var client = await McpClient.ConnectAsync("legacy", new McpServerConfig { Type = "sse", Url = "http://legacy.test/sse" }, ".", CancellationToken.None);
        Assert.True(client.SupportsToolTasks);
        var tools = client.Tools.Select(t => new McpTool(client, t)).ToDictionary(t => t.ToolName);

        // required → always a background task
        var started = await tools["slow"].ExecuteAsync(DotCodeJson.Parse("""{"n":3}"""), new DotCode.Engine.Tools.ToolContext { Session = session, ToolUseId = "t1" }, CancellationToken.None);
        Assert.False(started.IsError);
        Assert.Contains("background task mcp_1", started.Content.OfType<TextPart>().Single().Text, StringComparison.Ordinal);
        var task = runtime.Background.Get("mcp_1")!;
        for (var i = 0; i < 100 && task.IsRunning; i++) await Task.Delay(50);
        Assert.Equal("completed", task.Status);
        Assert.Equal("slow done: 3", task.Result);
        Assert.Contains(session.DrainInbox(), p => p is TextPart tp && tp.Text.Contains("<status>completed</status>", StringComparison.Ordinal) && tp.Text.Contains("slow done: 3", StringComparison.Ordinal));

        // optional → the schema gains run_in_background; without it the call stays in the foreground
        Assert.NotNull(tools["maybe"].InputSchema.GetProp("properties")?.GetProp("run_in_background"));
        var fg = await tools["maybe"].ExecuteAsync(DotCodeJson.Parse("""{"n":1}"""), new DotCode.Engine.Tools.ToolContext { Session = session, ToolUseId = "t2" }, CancellationToken.None);
        Assert.Equal("maybe now: 1", fg.Content.OfType<TextPart>().Single().Text);
        Assert.DoesNotContain(_server.ToolArguments, a => a.Contains("run_in_background", StringComparison.Ordinal));
        var bg = await tools["maybe"].ExecuteAsync(DotCodeJson.Parse("""{"n":2,"run_in_background":true}"""), new DotCode.Engine.Tools.ToolContext { Session = session, ToolUseId = "t3" }, CancellationToken.None);
        Assert.Contains("mcp_2", bg.Content.OfType<TextPart>().Single().Text, StringComparison.Ordinal);
        Assert.DoesNotContain(_server.ToolArguments, a => a.Contains("run_in_background", StringComparison.Ordinal));

        // TaskStop cancels the server-side task
        _server.HoldResults = true;
        await tools["slow"].ExecuteAsync(DotCodeJson.Parse("""{"n":9}"""), new DotCode.Engine.Tools.ToolContext { Session = session, ToolUseId = "t4" }, CancellationToken.None);
        Assert.True(runtime.Background.Stop("mcp_3"));
        for (var i = 0; i < 100 && !_server.Cancelled.Contains("task-3"); i++) await Task.Delay(50);
        Assert.Contains("task-3", _server.Cancelled);
        try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Skills_published_as_resources_become_server_skills()
    {
        _server.WithSkills = true;
        await using var manager = new McpManager();
        var client = await McpClient.ConnectAsync("docs", new McpServerConfig { Type = "sse", Url = "http://legacy.test/sse" }, ".", CancellationToken.None);
        manager.Servers.Add(new McpServerState("docs", client.Config, "user") { Client = client, Status = McpServerStatus.Connected });
        var skills = await manager.LoadSkillsAsync(CancellationToken.None);
        var skill = Assert.Single(skills);
        Assert.Equal("docs:review", skill.QualifiedName);
        Assert.Equal("Review a change", skill.Description);
        Assert.Contains("Check the diff.", skill.Body, StringComparison.Ordinal);

        var registry = DotCode.Engine.Extensibility.ExtensionRegistry.Load(Path.GetTempPath(), new DotCode.Engine.Configuration.Settings());
        registry.SetMcpSkills(skills);
        Assert.True(registry.AllSkills.ContainsKey("docs:review"));
        Assert.False(registry.Skills.ContainsKey("docs:review"));
    }

    private sealed class LegacySseServer : HttpMessageHandler
    {
        private readonly Channel<byte[]> _stream = Channel.CreateUnbounded<byte[]>();
        public List<(string Method, string Path, string? Auth)> Requests { get; } = [];
        public bool Silent { get; set; }
        public bool WithTasks { get; set; }
        public bool WithSkills { get; set; }
        public bool HoldResults { get; set; }
        public List<string> ToolArguments { get; } = [];
        public List<string> Cancelled { get; } = [];
        private int _taskCount;
        private readonly Dictionary<string, string> _taskText = [];
        private string? _elicitingCall;

        public void Close() => _stream.Writer.TryComplete();

        private void Emit(string evt, string data) => _stream.Writer.TryWrite(Encoding.UTF8.GetBytes($"event: {evt}\ndata: {data}\n\n"));

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.PathAndQuery;
            lock (Requests) Requests.Add((request.Method.Method, path, request.Headers.Authorization?.ToString()));
            if (request.Method == HttpMethod.Get && path == "/sse")
            {
                Emit("endpoint", "/messages?sessionId=abc");
                var content = new StreamContent(new ChannelStream(_stream.Reader));
                content.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("text/event-stream");
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            }
            if (request.Method == HttpMethod.Post && path == "/messages?sessionId=abc")
            {
                var msg = DotCodeJson.Parse(await request.Content!.ReadAsStringAsync(ct));
                // The client's answer to our elicitation: finish the tool call that asked for it.
                if (msg.GetString("method") is null && msg.GetProp("id")?.GetRawText() == "900" && _elicitingCall is { } callId)
                {
                    var answer = msg.GetProp("result")!.Value.GetRawText();
                    Emit("message", "{\"jsonrpc\":\"2.0\",\"id\":" + callId + ",\"result\":{\"content\":[{\"type\":\"text\",\"text\":" + System.Text.Json.Nodes.JsonValue.Create(answer).ToJsonString() + "}]}}");
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                }
                if (msg.GetString("method") == "tools/call" && msg.GetProp("params")?.GetProp("arguments")?.GetString("text") == "elicit")
                {
                    _elicitingCall = msg.GetProp("id")!.Value.GetRawText();
                    Emit("message", """{"jsonrpc":"2.0","id":900,"method":"elicitation/create","params":{"message":"Your name?","requestedSchema":{"type":"object","properties":{"name":{"type":"string"}},"required":["name"]}}}""");
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                }
                if (WithSkills && msg.GetProp("id") is { } sid && msg.GetString("method") is "initialize" or "resources/list" or "resources/read" or "tools/list")
                {
                    var reply = msg.GetString("method") switch
                    {
                        "initialize" => """{"protocolVersion":"2025-11-25","capabilities":{"resources":{}},"serverInfo":{"name":"skills-demo","version":"1.0"}}""",
                        "tools/list" => """{"tools":[]}""",
                        "resources/list" => """{"resources":[{"uri":"skill://review/SKILL.md","name":"review","mimeType":"text/markdown"},{"uri":"skill://review/checklist.md","name":"checklist"},{"uri":"file:///readme.md","name":"readme"}]}""",
                        _ => """{"contents":[{"uri":"skill://review/SKILL.md","mimeType":"text/markdown","text":"---\nname: review\ndescription: Review a change\n---\nCheck the diff."}]}""",
                    };
                    Emit("message", "{\"jsonrpc\":\"2.0\",\"id\":" + sid.GetRawText() + ",\"result\":" + reply + "}");
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                }
                if (WithTasks && msg.GetProp("id") is { } tid && msg.GetString("method") is { } m && (m.StartsWith("tasks/", StringComparison.Ordinal) || m == "tools/call" || m == "initialize" || m == "tools/list"))
                {
                    var prm = msg.GetProp("params");
                    string? reply = null;
                    switch (m)
                    {
                        case "initialize":
                            reply = """{"protocolVersion":"2025-11-25","capabilities":{"tools":{},"tasks":{"requests":{"tools":{"call":{}}},"cancel":{}}},"serverInfo":{"name":"tasks-demo","version":"1.0"}}""";
                            break;
                        case "tools/list":
                            reply = """{"tools":[{"name":"slow","description":"Slow","inputSchema":{"type":"object","properties":{"n":{"type":"number"}}},"execution":{"taskSupport":"required"}},{"name":"maybe","description":"Maybe","inputSchema":{"type":"object","properties":{"n":{"type":"number"}}},"execution":{"taskSupport":"optional"}}]}""";
                            break;
                        case "tools/call":
                            var name = prm?.GetString("name");
                            var n = prm?.GetProp("arguments")?.GetProp("n")?.GetRawText();
                            lock (ToolArguments) ToolArguments.Add(prm?.GetProp("arguments")?.GetRawText() ?? "");
                            if (prm?.GetProp("task") is null) { reply = $$$"""{"content":[{"type":"text","text":"{{{name}}} now: {{{n}}}"}]}"""; break; }
                            var taskId = "task-" + Interlocked.Increment(ref _taskCount);
                            lock (_taskText) _taskText[taskId] = $"{name} done: {n}";
                            reply = $$$"""{"task":{"taskId":"{{{taskId}}}","status":"working","ttl":60000,"pollInterval":100}}""";
                            break;
                        case "tasks/result":
                            var rid = prm?.GetString("taskId") ?? "";
                            if (HoldResults) return new HttpResponseMessage(HttpStatusCode.Accepted);   // never answers: stays running
                            string text;
                            lock (_taskText) text = _taskText[rid];
                            reply = $$$"""{"content":[{"type":"text","text":"{{{text}}}"}]}""";
                            break;
                        case "tasks/cancel":
                            lock (Cancelled) Cancelled.Add(prm?.GetString("taskId") ?? "");
                            reply = $$"""{"taskId":"{{prm?.GetString("taskId")}}","status":"cancelled"}""";
                            break;
                    }
                    if (reply is not null) Emit("message", $$"""{"jsonrpc":"2.0","id":{{tid.GetRawText()}},"result":{{reply}}}""");
                    return new HttpResponseMessage(HttpStatusCode.Accepted);
                }
                if (msg.GetProp("id") is { } id && !Silent)
                {
                    var result = msg.GetString("method") switch
                    {
                        "initialize" => """{"protocolVersion":"2024-11-05","capabilities":{"tools":{}},"serverInfo":{"name":"legacy-demo","version":"1.0"}}""",
                        "tools/list" => """{"tools":[{"name":"echo","description":"Echo text","inputSchema":{"type":"object","properties":{"text":{"type":"string"}}}}]}""",
                        "tools/call" => $$"""{"content":[{"type":"text","text":"echo: {{msg.GetProp("params")?.GetProp("arguments")?.GetString("text")}}"}]}""",
                        _ => "{}",
                    };
                    Emit("message", $$"""{"jsonrpc":"2.0","id":{{id.GetRawText()}},"result":{{result}}}""");
                }
                return new HttpResponseMessage(HttpStatusCode.Accepted);
            }
            // Legacy servers do not accept Streamable HTTP POSTs on the SSE URL.
            return new HttpResponseMessage(HttpStatusCode.MethodNotAllowed) { Content = new StringContent("Method Not Allowed") };
        }
    }

    /// <summary>Read-only stream fed by a channel (an endless SSE body until the channel completes).</summary>
    private sealed class ChannelStream(ChannelReader<byte[]> reader) : Stream
    {
        private ReadOnlyMemory<byte> _current;

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            while (_current.IsEmpty)
            {
                if (!await reader.WaitToReadAsync(ct)) return 0;
                if (reader.TryRead(out var next)) _current = next;
            }
            var n = Math.Min(buffer.Length, _current.Length);
            _current[..n].CopyTo(buffer);
            _current = _current[n..];
            return n;
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();
        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken ct) => ReadAsync(buffer.AsMemory(offset, count), ct).AsTask();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
