using System.Net;
using System.Text;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Hooks;
using DotCode.Engine.Tools;
using DotCode.Engine.Tools.Builtin;
using DotCode.Engine.Util;

namespace DotCode.Tests;

/// <summary>v0.5 "core parity" features: new hook events, http hooks, onFailure, permission settings, Task tools,
/// ToolSearch, Read allow_large, subagent options, idle compaction gating.</summary>
public sealed class ParityTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-parity-" + Guid.NewGuid().ToString("n")[..8]);

    public ParityTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string J(string s) => JsonSerializer.Serialize(s, TestJson.Default.String);
    private string Posix(string path) => path.Replace('\\', '/');
    private string P(string name) => Path.Combine(_dir, name);

    /// <summary>Writes a bash hook script and returns the command that runs it.</summary>
    private string Script(string name, string body)
    {
        File.WriteAllText(P(name), body.Replace("\r\n", "\n"));
        return $"bash '{Posix(P(name))}'";
    }

    private AgentRuntime Runtime(string script, string extraSettings = "", string? mode = null, bool bypass = false)
    {
        File.WriteAllText(P("script.json"), script);
        var settings = $$$"""{"providers":{"mock":{"type":"mock","script":{{{J(P("script.json"))}}}}},"autoCompact":false{{{extraSettings}}}}""";
        return AgentRuntime.Create(new RuntimeOptions
        {
            Cwd = _dir, Model = "mock:scripted", SettingsJson = settings, NoMcp = true, PersistSession = false,
            PermissionMode = mode, DangerouslySkipPermissions = bypass,
        });
    }

    private static string Hooks(string eventName, string command, string extra = "") =>
        $$$""","hooks":{"{{{eventName}}}":[{"hooks":[{"type":"command","command":{{{J(command)}}}{{{extra}}}}]}]}""";

    private string Esc(string path) => path.Replace("\\", "\\\\");

    // ---------------- hooks ----------------

    [Fact]
    public async Task PostToolUseFailure_runs_for_failed_calls_and_PostToolUse_does_not()
    {
        var missing = Esc(P("missing.txt"));
        var settings = $$$""","hooks":{"PostToolUse":[{"hooks":[{"type":"command","command":{{{J($"touch '{Posix(P("post.marker"))}'")}}}}]}],"PostToolUseFailure":[{"matcher":"Read","hooks":[{"type":"command","command":{{{J($"cat > '{Posix(P("failure.json"))}'")}}}}]}]}""";
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Read","input":{"file_path":"{{{missing}}}"}}]},{"text":"done"}]}""", settings);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("read it");

        Assert.False(File.Exists(P("post.marker")));
        var payload = DotCodeJson.Parse(File.ReadAllText(P("failure.json")));
        Assert.Equal("PostToolUseFailure", payload.GetString("hook_event_name"));
        Assert.Equal("Read", payload.GetString("tool_name"));
        Assert.Contains("does not exist", payload.GetString("error"));
    }

    [Fact]
    public async Task PermissionRequest_hook_can_allow_on_the_users_behalf()
    {
        var target = Esc(P("allowed.txt"));
        var cmd = Script("allow.sh", """echo '{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"allow"}}}'""");
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"ok"}}]},{"text":"done"}]}""",
            Hooks("PermissionRequest", cmd));
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write");
        Assert.Equal("ok", File.ReadAllText(P("allowed.txt")));
    }

    [Fact]
    public async Task PermissionRequest_hook_can_deny()
    {
        var target = Esc(P("denied.txt"));
        var cmd = Script("deny.sh", """echo '{"hookSpecificOutput":{"hookEventName":"PermissionRequest","decision":{"behavior":"deny","message":"not on fridays"}}}'""");
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"x"}}]},{"text":"done"}]}""",
            Hooks("PermissionRequest", cmd));
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write");
        Assert.False(File.Exists(P("denied.txt")));
        var result = session.Messages.SelectMany(m => m.ToolResults).Single();
        Assert.True(result.IsError);
        Assert.Contains("not on fridays", result.TextContent);
    }

    [Fact]
    public async Task OnFailure_block_turns_a_crashing_hook_into_a_block()
    {
        var target = Esc(P("blocked.txt"));
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"x"}}]},{"text":"done"}]}""",
            Hooks("PreToolUse", "echo broken >&2; exit 1", ""","onFailure":"block" """), bypass: true);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write");
        Assert.False(File.Exists(P("blocked.txt")));
        var result = session.Messages.SelectMany(m => m.ToolResults).Single();
        Assert.Contains("onFailure: block", result.TextContent);
        Assert.Contains("broken", result.TextContent);
    }

    [Fact]
    public async Task Failing_hook_without_onFailure_lets_the_call_through()
    {
        var target = Esc(P("through.txt"));
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"x"}}]},{"text":"done"}]}""",
            Hooks("PreToolUse", "exit 1"), bypass: true);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write");
        Assert.True(File.Exists(P("through.txt")));
    }

    [Fact]
    public async Task Hook_output_is_capped()
    {
        var target = Esc(P("huge.txt"));
        // 200,000 characters on stderr with exit 2: the block reason must be capped.
        var cmd = Script("huge.sh", "head -c 200000 /dev/zero | tr '\\0' 'a' >&2\nexit 2\n");
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"x"}}]},{"text":"done"}]}""",
            Hooks("PreToolUse", cmd), bypass: true);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write");
        var text = session.Messages.SelectMany(m => m.ToolResults).Single().TextContent;
        Assert.Contains("truncated", text);
        Assert.True(text.Length < HookRunner.MaxOutputChars + 1_000, $"length {text.Length}");
    }

    [Fact]
    public async Task Http_hook_posts_the_payload_and_expands_only_allowed_env_vars()
    {
        Environment.SetEnvironmentVariable("DC_TEST_TOKEN", "t0k3n");
        Environment.SetEnvironmentVariable("DC_TEST_SECRET", "leak");
        var port = FreePort();
        using var listener = new HttpListener();
        listener.Prefixes.Add($"http://localhost:{port}/");
        listener.Start();
        string? body = null, auth = null, other = null;
        var server = Task.Run(async () =>
        {
            var ctx = await listener.GetContextAsync();
            using (var reader = new StreamReader(ctx.Request.InputStream)) body = await reader.ReadToEndAsync();
            auth = ctx.Request.Headers["Authorization"];
            other = ctx.Request.Headers["X-Other"];
            var reply = Encoding.UTF8.GetBytes("""{"hookSpecificOutput":{"hookEventName":"PreToolUse","permissionDecision":"deny","permissionDecisionReason":"remote policy says no"}}""");
            ctx.Response.ContentType = "application/json";
            await ctx.Response.OutputStream.WriteAsync(reply);
            ctx.Response.Close();
        });

        var target = Esc(P("remote.txt"));
        var settings = $$$""","hooks":{"PreToolUse":[{"matcher":"Write","hooks":[{"type":"http","url":"http://localhost:{{{port}}}/hook","headers":{"Authorization":"Bearer $DC_TEST_TOKEN","X-Other":"[${DC_TEST_SECRET}]"},"allowedEnvVars":["DC_TEST_TOKEN"]}]}]}""";
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"x"}}]},{"text":"done"}]}""", settings, bypass: true);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write");
        await server.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(File.Exists(P("remote.txt")));
        Assert.Contains("remote policy says no", session.Messages.SelectMany(m => m.ToolResults).Single().TextContent);
        Assert.Equal("Bearer t0k3n", auth);
        Assert.Equal("[]", other);
        Assert.Equal("PreToolUse", DotCodeJson.Parse(body!).GetString("hook_event_name"));
    }

    [Fact]
    public async Task Http_hook_failure_blocks_only_with_onFailure_block()
    {
        var port = FreePort(); // nothing listens here
        var target = Esc(P("nohttp.txt"));
        var settings = $$$""","hooks":{"PreToolUse":[{"hooks":[{"type":"http","url":"http://127.0.0.1:{{{port}}}/","timeout":5,"onFailure":"block"}]}]}""";
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"x"}}]},{"text":"done"}]}""", settings, bypass: true);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write");
        Assert.False(File.Exists(P("nohttp.txt")));
        Assert.Contains("onFailure: block", session.Messages.SelectMany(m => m.ToolResults).Single().TextContent);
    }

    [Fact]
    public void Env_expansion_in_headers_is_allow_listed()
    {
        Environment.SetEnvironmentVariable("DC_A", "1");
        Environment.SetEnvironmentVariable("DC_B", "2");
        Assert.Equal("1-", HookRunner.ExpandAllowedEnv("$DC_A-${DC_B}", ["DC_A"]));
        Assert.Equal("x", HookRunner.ExpandAllowedEnv("x$DC_A", null));
    }

    [Fact]
    public async Task Stop_failure_and_post_compact_hooks_fire()
    {
        // A scripted error response ends the turn: StopFailure runs with the error code.
        var settings = $$$""","hooks":{"StopFailure":[{"hooks":[{"type":"command","command":{{{J($"cat > '{Posix(P("stopfail.json"))}'")}}}}]}],"PostCompact":[{"matcher":"manual","hooks":[{"type":"command","command":{{{J($"cat > '{Posix(P("postcompact.json"))}'")}}}}]}]}""";
        await using var runtime = Runtime("""
            {"responses":[
              {"text":"first answer"},
              {"text":"Summary of the conversation."},
              {"error":{"code":"invalid_request","message":"boom","retryable":false}}
            ]}
            """, settings);
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed"; // no background title request consuming a scripted response
        await session.RunTurnAsync("hello");
        await session.CompactAsync(null, CancellationToken.None);
        var compact = DotCodeJson.Parse(File.ReadAllText(P("postcompact.json")));
        Assert.Equal("manual", compact.GetString("trigger"));
        Assert.Contains("Summary", compact.GetString("compact_summary"));

        var result = await session.RunTurnAsync("again");
        Assert.True(result.IsError);
        Assert.Equal("invalid_request", DotCodeJson.Parse(File.ReadAllText(P("stopfail.json"))).GetString("error"));
    }

    // ---------------- permission settings ----------------

    [Fact]
    public async Task DenyInsteadOfPrompting_denies_and_runs_PermissionDenied_hooks()
    {
        var target = Esc(P("prompted.txt"));
        var settings = ""","permissions":{"denyInsteadOfPrompting":true}"""
            + Hooks("PermissionDenied", Script("retry.sh", "cat > '" + Posix(P("denied.json")) + "'\necho '{\"hookSpecificOutput\":{\"hookEventName\":\"PermissionDenied\",\"retry\":true}}'\n"));
        await using var runtime = Runtime($$$"""{"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"x"}}]},{"text":"done"}]}""", settings);
        var session = runtime.CreateSession(persist: false);
        var result = await session.RunTurnAsync("write");
        Assert.Equal("done", result.Text); // the turn continues
        Assert.False(File.Exists(P("prompted.txt")));
        var text = session.Messages.SelectMany(m => m.ToolResults).Single().TextContent;
        Assert.Contains("denyInsteadOfPrompting", text);
        Assert.Contains("may now be retried", text);
        Assert.Equal("Write", DotCodeJson.Parse(File.ReadAllText(P("denied.json"))).GetString("tool_name"));
    }

    [Fact]
    public async Task BlockWritesOutsideWorkingDirectories_applies_even_in_bypass_mode()
    {
        var outside = Path.Combine(Path.GetTempPath(), "dc-outside-" + Guid.NewGuid().ToString("n")[..8] + ".txt");
        var inside = Esc(P("inside.txt"));
        await using var runtime = Runtime($$$"""
            {"responses":[
              {"toolCalls":[{"name":"Write","input":{"file_path":"{{{Esc(outside)}}}","content":"x"}},{"name":"Write","input":{"file_path":"{{{inside}}}","content":"y"}}]},
              {"text":"done"}
            ]}
            """, ""","permissions":{"blockWritesOutsideWorkingDirectories":true}""", bypass: true);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write both");
        Assert.False(File.Exists(outside));
        Assert.True(File.Exists(P("inside.txt")));
        Assert.Contains("blockWritesOutsideWorkingDirectories", session.Messages.SelectMany(m => m.ToolResults).First().TextContent);
    }

    // ---------------- Task tools ----------------

    [Fact]
    public async Task Task_tools_track_status_and_dependencies()
    {
        await using var runtime = Runtime("""
            {"responses":[
              {"toolCalls":[
                {"name":"TaskCreate","input":{"subject":"Write code","description":"implement","activeForm":"Writing code"}},
                {"name":"TaskCreate","input":{"subject":"Run tests","description":"verify"}}]},
              {"toolCalls":[{"name":"TaskUpdate","input":{"taskId":"2","addBlockedBy":["1"]}}]},
              {"toolCalls":[{"name":"TaskUpdate","input":{"taskId":"2","status":"in_progress"}}]},
              {"toolCalls":[{"name":"TaskUpdate","input":{"taskId":"1","status":"in_progress"}},{"name":"TaskList","input":{}}]},
              {"text":"planned"}
            ]}
            """, ""","taskTools":true""");
        var session = runtime.CreateSession(persist: false);
        Assert.DoesNotContain(session.GetTools(), t => t.Name == "TodoWrite");
        Assert.Contains(session.GetTools(), t => t.Name == "TaskCreate");
        await session.RunTurnAsync("plan");

        var results = session.Messages.SelectMany(m => m.ToolResults).ToList();
        Assert.Contains("blocked by #1", results[3].TextContent); // in_progress refused while #1 is open
        Assert.True(results[3].IsError);
        Assert.Contains("#2 [pending] Run tests [blocked by #1]", results[5].TextContent);
        Assert.Equal(2, session.Todos.Count);
        Assert.Equal(TodoStatus.InProgress, session.Todos[0].Status);
        Assert.Equal("Writing code", session.Todos[0].ActiveForm);
    }

    [Fact]
    public void Task_ids_are_never_reused_after_delete()
    {
        var board = new TaskBoard();
        board.Create("a", "", null);
        var b = board.Create("b", "", null);
        Assert.Null(board.Update(b.Id, DotCodeJson.Parse("""{"status":"deleted"}""")));
        Assert.Equal("3", board.Create("c", "", null).Id);
        Assert.Equal(2, board.Snapshot().Count);
    }

    // ---------------- ToolSearch ----------------

    private sealed class FakeTool(string name, string description) : Tool
    {
        public override string Name => name;
        public override string Description => description;
        public override JsonElement InputSchema { get; } = DotCodeJson.Parse("""{"type":"object","properties":{}}""");
        public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext context, CancellationToken ct) => Task.FromResult(ToolResult.Ok("ok"));
    }

    [Fact]
    public void ToolSearch_selects_and_ranks_deferred_tools()
    {
        List<Tool> tools =
        [
            new FakeTool("mcp__slack__send_message", "Send a message to a Slack channel"),
            new FakeTool("mcp__slack__list_channels", "List channels"),
            new FakeTool("mcp__github__create_issue", "Create an issue; can send a notification"),
            new FakeTool("mcp__jupyter__run_cell", "Run a notebook cell"),
        ];
        Assert.Equal(["mcp__github__create_issue", "mcp__jupyter__run_cell"],
            ToolSearchTool.Search(tools, "select:mcp__github__create_issue, mcp__jupyter__run_cell", 5).Select(t => t.Name));
        Assert.Equal("mcp__jupyter__run_cell", ToolSearchTool.Search(tools, "notebook", 5).Single().Name);
        var send = ToolSearchTool.Search(tools, "+slack send", 5);
        Assert.Equal("mcp__slack__send_message", send[0].Name);
        Assert.DoesNotContain(send, t => t.Name.Contains("github"));
        Assert.Empty(ToolSearchTool.Search(tools, "kubernetes", 5));
    }

    [Fact]
    public async Task ToolSearch_is_off_without_mcp_tools()
    {
        await using var runtime = Runtime("""{"responses":[]}""", ""","toolSearchThreshold":0""");
        var session = runtime.CreateSession(persist: false);
        Assert.False(session.ToolSearchActive);
        Assert.DoesNotContain(session.GetTools(), t => t.Name == "ToolSearch");
        Assert.Equal(session.GetTools().Count, session.GetRequestTools().Count);
    }

    // ---------------- Read allow_large ----------------

    [Fact]
    public async Task Read_allow_large_reads_past_the_size_limit_when_it_fits()
    {
        var big = P("big.txt");
        File.WriteAllText(big, string.Concat(Enumerable.Range(0, 30_000).Select(i => $"line {i} " + new string('x', 10) + "\n"))); // ~560KB
        var path = Esc(big);
        await using var runtime = Runtime($$$"""
            {"responses":[
              {"toolCalls":[{"name":"Read","input":{"file_path":"{{{path}}}"}}]},
              {"toolCalls":[{"name":"Read","input":{"file_path":"{{{path}}}","allow_large":true,"limit":30000}}]},
              {"text":"done"}
            ]}
            """, bypass: true);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("read");
        var results = session.Messages.SelectMany(m => m.ToolResults).ToList();
        Assert.True(results[0].IsError);
        Assert.Contains("exceeds maximum allowed size", results[0].TextContent);
        Assert.False(results[1].IsError);
        Assert.Contains("line 29999", results[1].TextContent);
        Assert.DoesNotContain("saved to", results[1].TextContent);
    }

    // ---------------- subagents ----------------

    [Fact]
    public async Task SubagentStart_hook_runs_with_the_agent_type()
    {
        var settings = Hooks("SubagentStart", Script("start.sh", "cat > '" + Posix(P("start.json")) + "'\necho '{\"hookSpecificOutput\":{\"hookEventName\":\"SubagentStart\",\"additionalContext\":\"use tabs\"}}'\n"));
        await using var runtime = Runtime("""
            {"responses":[
              {"toolCalls":[{"name":"Agent","input":{"description":"look","prompt":"find things","subagent_type":"general-purpose","effort":"low"}}]},
              {"text":"sub done"},
              {"text":"main done"}
            ]}
            """, settings, bypass: true);
        var session = runtime.CreateSession(persist: false);
        var result = await session.RunTurnAsync("go");
        Assert.Equal("main done", result.Text);
        var start = DotCodeJson.Parse(File.ReadAllText(P("start.json")));
        Assert.Equal("general-purpose", start.GetString("agent_type"));
    }

    // ---------------- side questions, rename ----------------

    [Fact]
    public async Task Side_question_is_answered_without_touching_the_history()
    {
        await using var runtime = Runtime("""{"responses":[{"text":"main answer"},{"text":"side answer"}]}""");
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        await session.RunTurnAsync("hello");
        var before = session.Messages.Count;
        Assert.Equal("side answer", await session.AskSideQuestionAsync("what was that?", CancellationToken.None));
        Assert.Equal(before, session.Messages.Count);
        session.Rename("  my session ");
        Assert.Equal("my session", session.Title);
    }

    // ---------------- idle compaction ----------------

    [Fact]
    public async Task Idle_compaction_needs_a_one_hour_cache()
    {
        await using var runtime = Runtime("""{"responses":[{"text":"hi"}]}""");
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("hello");
        // Mock provider has no explicit caching and the TTL is the 5-minute default: never due.
        Assert.False(session.IdleCompactionDue(DateTimeOffset.UtcNow.AddHours(2)));
        Assert.False(await session.CompactIfIdleAsync(CancellationToken.None));
    }

    private static int FreePort()
    {
        var l = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }
}
