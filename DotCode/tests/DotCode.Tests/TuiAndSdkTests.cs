using DotCode.Abstractions;
using DotCode.Sdk;
using DotCode.Tui.Components;
using DotCode.Tui.Rendering;
using DotCode.Tui.Themes;

namespace DotCode.Tests;

public sealed class TuiTests
{
    [Theory]
    [InlineData("hello", 5)]
    [InlineData("\u001b[31mred\u001b[0m", 3)]
    [InlineData("中文", 4)]
    [InlineData("á", 1)]
    public void Measures_display_width(string text, int width) => Assert.Equal(width, TextWidth.Of(text));

    [Fact]
    public void Wraps_without_exceeding_width_and_keeps_styles()
    {
        var text = "\u001b[1m" + string.Join(' ', Enumerable.Repeat("word", 30)) + "\u001b[0m";
        var lines = TextWidth.Wrap(text, 20);
        Assert.All(lines, l => Assert.True(TextWidth.Of(l) <= 20));
        Assert.True(lines.Count > 5);
        Assert.StartsWith("\u001b[1m", lines[1]);
    }

    [Fact]
    public void Truncate_adds_ellipsis() => Assert.Equal("abc…", TextWidth.Truncate("abcdefgh", 4));

    [Fact]
    public void File_paths_become_osc8_links_only_for_existing_files()
    {
        var dir = Path.Combine(Path.GetTempPath(), "dc-links-" + Guid.NewGuid().ToString("n")[..8]);
        Directory.CreateDirectory(Path.Combine(dir, "src"));
        File.WriteAllText(Path.Combine(dir, "src", "app.cs"), "");
        try
        {
            var theme = Theme.Dark();
            theme.FileLinkBase = dir;
            var uri = new Uri(Path.Combine(dir, "src", "app.cs")).AbsoluteUri;
            var line = Markdown.Render("See `src/app.cs:12`, not `src/missing.cs` or `foo()`.", 80, theme)[0];
            Assert.Contains($"\u001b]8;;{uri}\u001b\\", line);
            Assert.Equal(1, System.Text.RegularExpressions.Regex.Count(line, "\u001b\\]8;;file:"));
            Assert.Equal("See src/app.cs:12, not src/missing.cs or foo().", Ansi.Strip(line));

            var header = new Blocks(theme).ToolHeader("Read(src/app.cs)", ToolState.Success, 80);
            Assert.Contains(uri, header);
            // Truncating inside a link closes it, so it can't run into the rest of the screen.
            var cut = new Blocks(theme).ToolHeader("Read(src/app.cs)", ToolState.Success, 10);
            Assert.EndsWith("\u001b]8;;\u001b\\…" + Ansi.Reset, cut);

            theme.FileLinkBase = null;                                    // tui.fileLinks: false
            Assert.DoesNotContain("\u001b]8", Markdown.Render("`src/app.cs`", 80, theme)[0]);
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Wrapped_links_are_closed_and_reopened_on_each_row()
    {
        var link = Ansi.Link(string.Join(' ', Enumerable.Repeat("word", 12)), "https://example.com");
        var lines = TextWidth.Wrap(link, 20);
        Assert.True(lines.Count > 1);
        Assert.All(lines, l =>
        {
            Assert.StartsWith("\u001b]8;;https://example.com", l);
            Assert.Contains("\u001b]8;;\u001b\\", l);
        });
    }

    [Fact]
    public void Max_prose_width_caps_assistant_text()
    {
        var theme = Theme.Dark();
        theme.MaxProseWidth = 40;
        var lines = new Blocks(theme).Assistant(string.Join(' ', Enumerable.Repeat("prose", 40)), 120);
        Assert.All(lines, l => Assert.True(TextWidth.Of(l) <= 42, l));
        Assert.True(lines.Count > 3);
    }

    [Fact]
    public void Markdown_renders_headings_lists_code_and_tables()
    {
        var md = "# Title\n\nSome **bold** and `code`.\n\n- one\n- two\n\n```cs\nvar x = 1; // c\n```\n\n| a | b |\n|---|---|\n| 1 | 2 |";
        var lines = Markdown.Render(md, 60, Theme.Dark());
        var plain = lines.Select(Ansi.Strip).ToList();
        Assert.Contains("Title", plain[0]);
        Assert.Contains(plain, l => l.StartsWith("- one", StringComparison.Ordinal));
        Assert.Contains(plain, l => l.Contains("var x = 1; // c"));
        Assert.Contains(plain, l => l.Contains("│ 1"));
        Assert.All(lines, l => Assert.True(TextWidth.Of(l) <= 60));
    }

    [Fact]
    public void All_builtin_themes_load_with_every_glyph_set()
    {
        foreach (var name in Theme.BuiltinNames())
            foreach (var glyphs in new[] { "unicode", "ascii", "nerd" })
            {
                var theme = Theme.Load(name, new Engine.Configuration.TuiSettings { Glyphs = glyphs, Spinner = "dots" });
                var blocks = new Blocks(theme);
                Assert.NotEmpty(blocks.DiffLines("@@ -1,1 +1,1 @@\n-a\n+b", 40));
                Assert.Contains(theme.Glyphs.Ellipsis, Ansi.Strip(SpinnerLine.Render(theme, 1, "Testing", TimeSpan.FromSeconds(3), 10, true, false, null, 80)));
            }
    }

    [Fact]
    public void Custom_json_theme_overrides_colors()
    {
        var t = Theme.FromJson("""{"base":"light","colors":{"brand":"#123456"},"border":"double"}""", "mine");
        Assert.Equal("#123456", t.Brand.ToString());
        Assert.False(t.IsDark);
    }

    [Fact]
    public void Diff_block_shows_line_numbers()
    {
        var lines = new Blocks(Theme.Dark()).DiffLines("@@ -10,2 +10,2 @@\n context\n-old\n+new", 50).Select(Ansi.Strip).ToList();
        Assert.Contains(lines, l => l.Contains("11 -old"));
        Assert.Contains(lines, l => l.Contains("11 +new"));
    }
}

/// <summary>Tool arguments for the SDK tests (source-generated JSON, as a NativeAOT host would use).</summary>
public sealed record WeatherArgs([property: System.ComponentModel.Description("City name")] string City, string? Unit = null);

[System.Text.Json.Serialization.JsonSerializable(typeof(WeatherArgs))]
[System.Text.Json.Serialization.JsonSourceGenerationOptions(PropertyNamingPolicy = System.Text.Json.Serialization.JsonKnownNamingPolicy.CamelCase)]
public sealed partial class SdkTestJson : System.Text.Json.Serialization.JsonSerializerContext;

/// <summary>SDK conformance: the same scenario must behave identically in-process and over JSON-RPC.</summary>
public sealed class SdkConformanceTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-sdk-" + Guid.NewGuid().ToString("n")[..8]);

    public SdkConformanceTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { }
    }

    private static readonly DotCodeTool Weather = DotCodeTool.DefineTool("get_weather", "Weather for a city",
        (WeatherArgs args, ToolInvocation inv, CancellationToken _) => Task.FromResult<ToolResult>($"{args.City}: rainy, 24°C ({inv.ToolName})"),
        SdkTestJson.Default.WeatherArgs).AsReadOnly();

    private SessionConfig Config(List<AgentEvent> events, string responses = """
        [
          {"text":"Checking the weather.","toolCalls":[{"name":"get_weather","input":{"city":"Bogor"}}]},
          {"text":"It is rainy in Bogor."}
        ]
        """, IReadOnlyList<DotCodeTool>? tools = null)
    {
        var script = Path.Combine(_dir, "s.json");
        File.WriteAllText(script, "{\"responses\":" + responses + "}");
        return new SessionConfig
        {
            WorkingDirectory = _dir,
            Model = "mock:scripted",
            Providers = new Dictionary<string, DotCode.Providers.ProviderConfig> { ["mock"] = new() { Type = "mock", Script = script } },
            PersistSession = false,
            DisableMcp = true,
            Tools = tools ?? [Weather],
            OnEvent = events.Add,
        };
    }

    [Fact]
    public void Tool_schema_is_generated_from_the_arguments_type()
    {
        var schema = Weather.InputSchema;
        Assert.Equal("object", schema.GetProperty("type").GetString());
        Assert.Equal("City name", schema.GetProperty("properties").GetProperty("city").GetProperty("description").GetString());
        Assert.Equal(["city"], schema.GetProperty("required").EnumerateArray().Select(e => e.GetString()));
        Assert.False(schema.GetProperty("additionalProperties").GetBoolean());
    }

    [Fact]
    public async Task In_process_session_runs_typed_host_tools()
    {
        var events = new List<AgentEvent>();
        await using var client = new DotCodeClient(new DotCodeClientOptions { Mode = ClientMode.InProcess, Cwd = _dir });
        await using var session = await client.CreateSessionAsync(Config(events));
        var completed = new List<ToolCompletedEvent>();
        using var _ = session.On<ToolCompletedEvent>(completed.Add);
        var result = await session.SendAndWaitAsync("weather?");
        Assert.Equal("It is rainy in Bogor.", result.Result);
        Assert.Contains(completed, e => e.Name == "get_weather" && e.Output.Contains("rainy, 24°C (get_weather)"));
        Assert.Contains(events, e => e is AssistantTextDeltaEvent);
    }

    [Fact]
    public async Task Invalid_arguments_are_reported_to_the_model()
    {
        var events = new List<AgentEvent>();
        await using var client = new DotCodeClient(new DotCodeClientOptions { Mode = ClientMode.InProcess, Cwd = _dir });
        await using var session = await client.CreateSessionAsync(Config(events, """
            [{"toolCalls":[{"name":"get_weather","input":{"city":42}}]},{"text":"done"}]
            """));
        var result = await session.SendAndWaitAsync("weather?", TimeSpan.FromSeconds(60));
        Assert.Equal("done", result.Result);
        Assert.Contains(events.OfType<ToolCompletedEvent>(), e => e.IsError && e.Output.Contains("invalid arguments"));
    }

    [Fact]
    public async Task Remote_session_over_json_rpc_matches_in_process_behavior()
    {
        var cli = FindCli();
        if (cli is null) return; // CLI not built in this configuration
        var events = new List<AgentEvent>();
        await using var client = new DotCodeClient(new DotCodeClientOptions { CliPath = cli, Cwd = _dir, Environment = new Dictionary<string, string> { ["DOTCODE_CONFIG_DIR"] = Path.Combine(_dir, ".cfg") } });
        await client.StartAsync();
        await using var session = await client.CreateSessionAsync(Config(events));
        var streamed = new List<AgentEvent>();
        await foreach (var e in session.StreamAsync("weather?")) streamed.Add(e);
        Assert.IsType<TurnCompletedEvent>(streamed[^1]);
        Assert.Equal("It is rainy in Bogor.", ((TurnCompletedEvent)streamed[^1]).ResultText);
        Assert.Contains(streamed.OfType<ToolCompletedEvent>(), e => e.Name == "get_weather" && e.Output.Contains("(get_weather)"));
        var messages = await session.GetMessagesAsync();
        Assert.Equal(4, messages.Count);
    }

    [Fact]
    public async Task Remote_permission_handler_and_send_events()
    {
        var cli = FindCli();
        if (cli is null) return;
        var target = Path.Combine(_dir, "out.txt");
        var events = new List<AgentEvent>();
        var asked = new List<string>();
        await using var client = new DotCodeClient(new DotCodeClientOptions { CliPath = cli, Cwd = _dir, Environment = new Dictionary<string, string> { ["DOTCODE_CONFIG_DIR"] = Path.Combine(_dir, ".cfg") } });
        var config = Config(events, "[{\"toolCalls\":[{\"name\":\"Write\",\"input\":{\"file_path\":" + System.Text.Json.JsonSerializer.Serialize(target, DotCode.Abstractions.AbstractionsJsonContext.Default.String) + ",\"content\":\"from dotnet\"}}]},{\"text\":\"written\"}]", tools: []);
        await using var session = await client.CreateSessionAsync(new SessionConfig
        {
            WorkingDirectory = config.WorkingDirectory, Model = config.Model, Providers = config.Providers, PersistSession = false, DisableMcp = true,
            OnPermissionRequest = (request, _, _) => { asked.Add(request.ToolName); return Task.FromResult(PermissionDecision.ApproveOnce()); },
        });
        var done = new TaskCompletionSource<TurnCompletedEvent>();
        using var _ = session.On<TurnCompletedEvent>(e => done.TrySetResult(e));
        await session.SendAsync("write a file");
        var turn = await done.Task.WaitAsync(TimeSpan.FromSeconds(60));
        Assert.Equal("written", turn.ResultText);
        Assert.Equal(["Write"], asked);
        Assert.Equal("from dotnet", File.ReadAllText(target));
    }

    [Fact]
    public async Task Connect_mode_talks_to_a_running_server_over_websocket()
    {
        var cli = FindCli();
        if (cli is null) return;
        var psi = new System.Diagnostics.ProcessStartInfo("dotnet") { RedirectStandardError = true, RedirectStandardInput = true, RedirectStandardOutput = true, WorkingDirectory = _dir };
        foreach (var a in new[] { cli, "serve", "--port", "0", "--token", "s3cret" }) psi.ArgumentList.Add(a);
        psi.Environment["DOTCODE_CONFIG_DIR"] = Path.Combine(_dir, ".cfg");
        using var server = System.Diagnostics.Process.Start(psi)!;
        try
        {
            var line = await server.StandardError.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(30));
            var url = System.Text.RegularExpressions.Regex.Match(line ?? "", @"ws://127\.0\.0\.1:\d+").Value;
            Assert.NotEmpty(url);

            await using (var wrong = new DotCodeClient(new DotCodeClientOptions { Mode = ClientMode.Connect, ServerUrl = new Uri(url), Token = "wrong" }))
                await Assert.ThrowsAnyAsync<Exception>(() => wrong.StartAsync());

            var events = new List<AgentEvent>();
            await using (var client = new DotCodeClient(new DotCodeClientOptions { Mode = ClientMode.Connect, ServerUrl = new Uri(url), Token = "s3cret", Cwd = _dir }))
            {
                await using var session = await client.CreateSessionAsync(Config(events));
                var result = await session.SendAndWaitAsync("weather?");
                Assert.Equal("It is rainy in Bogor.", result.Result);
            }
            Assert.False(server.HasExited, "closing a Connect-mode client leaves the server running");
        }
        finally
        {
            server.Kill(true);
        }
    }

    private static string? FindCli()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "DotCode.slnx"))) dir = dir.Parent;
        if (dir is null) return null;
        foreach (var config in new[] { "Debug", "Release" })
        {
            var p = Path.Combine(dir.FullName, "src", "DotCode.Cli", "bin", config, "net10.0", "dotcode.dll");
            if (File.Exists(p)) return p;
        }
        return null;
    }
}
