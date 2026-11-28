using System.Text.Json;
using DotCode.Engine.Agent;

namespace DotCode.Tests;

/// <summary>v0.6 hook events: TaskCreated/TaskCompleted, CwdChanged, InstructionsLoaded, FileChanged,
/// PreSkillShellCommand, WorktreeCreate and the mcp_tool hook type.</summary>
public sealed class HookEventTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-hookev-" + Guid.NewGuid().ToString("n")[..8]);

    public HookEventTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static string J(string s) => JsonSerializer.Serialize(s, TestJson.Default.String);
    private string P(string name) => Path.Combine(_dir, name);
    private static string Posix(string path) => path.Replace('\\', '/');

    private string Script(string name, string body)
    {
        File.WriteAllText(P(name), body.Replace("\r\n", "\n"));
        return $"bash '{Posix(P(name))}'";
    }

    /// <summary>A hook that appends its stdin payload to <paramref name="log"/>.</summary>
    private string Logger(string log) => Script("log-" + log + ".sh", $"cat >> '{Posix(P(log))}'; echo >> '{Posix(P(log))}'\n");
    private string Blocker(string reason) => Script("block.sh", $"cat > /dev/null; echo '{reason}' >&2; exit 2\n");

    private AgentRuntime Runtime(string script, string hooks, string extra = "")
    {
        File.WriteAllText(P("script.json"), script);
        var settings = $$$"""{"providers":{"mock":{"type":"mock","script":{{{J(P("script.json"))}}}}},"autoCompact":false,"hooks":{{{{hooks}}}}{{{extra}}}}""";
        return AgentRuntime.Create(new RuntimeOptions
        {
            Cwd = _dir, Model = "mock:scripted", SettingsJson = settings, NoMcp = true, PersistSession = false, DangerouslySkipPermissions = true,
        });
    }

    private static string Hook(string ev, string command, string matcher = "", string extra = "") =>
        J(ev) + ":[{" + (matcher.Length > 0 ? "\"matcher\":" + J(matcher) + "," : "") + "\"hooks\":[{\"type\":\"command\",\"command\":" + J(command) + extra + "}]}]";

    private static async Task<string> WaitForFile(string path, Func<string, bool>? until = null)
    {
        for (var i = 0; i < 100; i++)
        {
            if (File.Exists(path))
            {
                string text;
                try { text = await File.ReadAllTextAsync(path); } catch (IOException) { await Task.Delay(100); continue; }
                if (until is null || until(text)) return text;
            }
            await Task.Delay(100);
        }
        return File.Exists(path) ? await File.ReadAllTextAsync(path) : "";
    }

    [Fact]
    public async Task TaskCreated_and_TaskCompleted_hooks_can_refuse()
    {
        await using var runtime = Runtime("""
            {"responses":[{"toolCalls":[{"name":"TaskCreate","input":{"subject":"forbidden","description":"d"}}]},{"text":"ok"}]}
            """, Hook("TaskCreated", Blocker("no new tasks")), ""","taskTools":true""");
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        await session.RunTurnAsync("plan");
        Assert.Empty(session.Tasks.Snapshot());
        Assert.Contains(session.Messages, m => m.ToolResults.Any(r => r.IsError && r.TextContent.Contains("no new tasks", StringComparison.Ordinal)));

        await using var runtime2 = Runtime("""
            {"responses":[{"toolCalls":[{"name":"TaskCreate","input":{"subject":"a","description":"d"}}]},{"text":"ok"},
              {"toolCalls":[{"name":"TaskUpdate","input":{"taskId":"1","status":"completed"}}]},{"text":"ok"}]}
            """, Hook("TaskCompleted", Blocker("tests are failing")), ""","taskTools":true""");
        var s2 = runtime2.CreateSession(persist: false);
        s2.Title = "fixed";
        await s2.RunTurnAsync("create");
        await s2.RunTurnAsync("finish");
        Assert.Equal("pending", Assert.Single(s2.Tasks.Snapshot()).Status);
        Assert.Contains(s2.Messages, m => m.ToolResults.Any(r => r.IsError && r.TextContent.Contains("tests are failing", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task CwdChanged_fires_when_the_shell_changes_directory()
    {
        if (DotCode.Engine.Util.ProcessRunner.BashPath is null) return;
        Directory.CreateDirectory(P("sub"));
        await using var runtime = Runtime("""
            {"responses":[{"toolCalls":[{"name":"Bash","input":{"command":"cd sub"}}]},{"text":"moved"}]}
            """, Hook("CwdChanged", Logger("cwd.log")));
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        await session.RunTurnAsync("go");
        var log = await WaitForFile(P("cwd.log"));
        Assert.Contains("\"hook_event_name\":\"CwdChanged\"", log);
        Assert.Contains("\"new_cwd\":", log);
        Assert.Contains("sub", log[log.IndexOf("new_cwd", StringComparison.Ordinal)..]);
    }

    [Fact]
    public async Task InstructionsLoaded_fires_for_each_memory_file_at_session_start()
    {
        File.WriteAllText(P("CLAUDE.md"), "# rules");
        await using var runtime = Runtime("""{"responses":[]}""", Hook("InstructionsLoaded", Logger("instr.log"), matcher: "session_start"));
        var session = runtime.CreateSession(persist: false);
        await session.FireSessionStartAsync("startup", CancellationToken.None);
        var log = File.ReadAllText(P("instr.log"));
        Assert.Contains("CLAUDE.md", log);
        Assert.Contains("\"load_reason\":\"session_start\"", log);
        Assert.Contains("\"memory_type\":\"Project\"", log);
    }

    [Fact]
    public async Task FileChanged_fires_for_matching_files_only()
    {
        await using var runtime = Runtime("""{"responses":[]}""", Hook("FileChanged", Logger("files.log"), matcher: "watched\\.txt"));
        var session = runtime.CreateSession(persist: false);
        await session.FireSessionStartAsync("startup", CancellationToken.None);
        await File.WriteAllTextAsync(P("other.txt"), "x");
        await File.WriteAllTextAsync(P("watched.txt"), "x");
        var log = await WaitForFile(P("files.log"), t => t.Contains("watched.txt", StringComparison.Ordinal));
        Assert.Contains("watched.txt", log);
        Assert.Contains("\"change_type\":", log);
        Assert.DoesNotContain("other.txt", log);
        await session.DisposeAsync();
    }

    [Fact]
    public async Task PreSkillShellCommand_can_skip_inline_commands()
    {
        Directory.CreateDirectory(P(".dotcode/commands"));
        File.WriteAllText(P(".dotcode/commands/info.md"), "Status: !`echo inline-ran`");
        await using var runtime = Runtime("""{"responses":[]}""", Hook("PreSkillShellCommand", Blocker("no shell in commands"), matcher: "echo.*"));
        var session = runtime.CreateSession(persist: false);
        var expanded = await CommandExpander.ExpandAsync(session, "/info", CancellationToken.None);
        Assert.DoesNotContain("inline-ran", expanded.Prompt);
        Assert.Contains("no shell in commands", expanded.Prompt);
    }

    [Fact]
    public async Task WorktreeCreate_hook_can_block_an_isolated_subagent()
    {
        await using var runtime = Runtime("""
            {"responses":[{"toolCalls":[{"name":"Agent","input":{"description":"iso","prompt":"x","isolation":"worktree"}}]},{"text":"ok"}]}
            """, Hook("WorktreeCreate", Blocker("worktrees disabled")));
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        await session.RunTurnAsync("go");
        Assert.Contains(session.Messages, m => m.ToolResults.Any(r => r.IsError && r.TextContent.Contains("worktrees disabled", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task An_mcp_tool_hook_without_its_server_fails_and_onFailure_block_blocks()
    {
        var target = Posix(P("out.txt"));
        await using var runtime = Runtime($$$"""
            {"responses":[{"toolCalls":[{"name":"Write","input":{"file_path":"{{{target}}}","content":"x"}}]},{"text":"ok"}]}
            """, "\"PreToolUse\":[{\"hooks\":[{\"type\":\"mcp_tool\",\"server\":\"policy\",\"tool\":\"check\",\"onFailure\":\"block\"}]}]");
        var session = runtime.CreateSession(persist: false);
        session.Title = "fixed";
        await session.RunTurnAsync("write");
        Assert.False(File.Exists(P("out.txt")));
        Assert.Contains(session.Messages, m => m.ToolResults.Any(r => r.IsError && r.TextContent.Contains("policy", StringComparison.Ordinal)));
    }
}

/// <summary>Built-in prompt commands expanded by the engine (every surface).</summary>
public sealed class BuiltinPromptTests
{
    [Theory]
    [InlineData("", "medium", null, false, false)]
    [InlineData("high 123 --fix", "high", "123", true, false)]
    [InlineData("low feature/x --comment", "low", "feature/x", false, true)]
    [InlineData("src/Engine", "medium", "src/Engine", false, false)]
    public void Code_review_arguments_are_parsed(string args, string level, string? target, bool fix, bool comment)
    {
        var o = BuiltinPrompts.CodeReviewOptions.Parse(args);
        Assert.Equal((level, target, fix, comment), (o.Level, o.Target, o.Fix, o.Comment));
    }

    [Fact]
    public void Code_review_prompts_follow_the_level_and_target()
    {
        var pr = BuiltinPrompts.Render("code-review", "high #42 --fix")!;
        Assert.Contains("gh pr diff 42", pr);
        Assert.Contains("four", pr);
        Assert.Contains("## 5. Fix", pr);
        var low = BuiltinPrompts.Render("code-review", "low")!;
        Assert.DoesNotContain("subagents", low);
        Assert.Contains("git diff HEAD", low);
        Assert.Contains("Do not modify files", low);
    }

    [Fact]
    public async Task Builtin_prompts_expand_on_every_surface_and_custom_commands_win()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-bp-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, ".dotcode", "commands"));
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(dir, ".cfg"));
        try
        {
            File.WriteAllText(Path.Combine(dir, ".dotcode", "commands", "review.md"), "my own review");
            await using var runtime = AgentRuntime.Create(new RuntimeOptions { Cwd = dir, Model = "mock:echo", NoMcp = true, PersistSession = false });
            var session = runtime.CreateSession(persist: false);
            Assert.True(CommandExpander.IsPromptCommand(runtime, "code-review"));
            var cr = await CommandExpander.ExpandAsync(session, "/code-review low", CancellationToken.None);
            Assert.True(cr.IsCommand);
            Assert.Contains("Verify", cr.Prompt);
            var review = await CommandExpander.ExpandAsync(session, "/review", CancellationToken.None);
            Assert.Contains("my own review", review.Prompt);
        }
        finally { try { Directory.Delete(dir, true); } catch (IOException) { } }
    }
}
