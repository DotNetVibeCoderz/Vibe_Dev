using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Configuration;
using DotCode.Providers;
using DotCode.Providers.Http;

namespace DotCode.Tests;

/// <summary>v0.9: the "auto" model (capability profiles, prompt analysis, per-turn selection, internet data) and
/// registering models from free-form text.</summary>
public sealed class ModelAutoTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-auto-" + Guid.NewGuid().ToString("n")[..8]);
    private string Cfg => Path.Combine(_dir, ".cfg");

    public ModelAutoTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Cfg);
    }

    public void Dispose()
    {
        ProviderHttp.OverrideHandler = null;
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string TwoMockModels = """
        {"providers":{"mock":{"type":"mock","models":["small","big"],"modelOverrides":{
           "small":{"intelligence":5,"coding":5,"speed":9,"inputPrice":0.1,"outputPrice":0.4},
           "big":{"intelligence":9,"coding":9,"speed":4,"inputPrice":5,"outputPrice":25}}}},
         "autoModel":{"fetchProfiles":false},"autoCompact":false}
        """;

    private AgentRuntime Runtime(string settings, string model = "auto") =>
        AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = model, SettingsJson = settings, NoMcp = true, PersistSession = false });

    // ------------------------------------------------------------------ prompt analysis

    [Theory]
    [InlineData("hi", 1)]
    [InlineData("rename foo to bar", 1)]
    [InlineData("apa itu dependency injection?", 1)]
    [InlineData("add a unit test for the parser in Parser.cs", 2)]
    [InlineData("Refactor the payment module architecture and debug the race condition in the queue worker", 3)]
    [InlineData("Tolong rancang arsitektur dan implementasi migrasi database untuk seluruh proyek", 3)]
    public void Analyzer_grades_prompts(string prompt, int expected) =>
        Assert.Equal(expected, TaskAnalyzer.Analyze(prompt).Complexity);

    [Fact]
    public void Analyzer_flags_images_context_and_plan_mode()
    {
        var n = TaskAnalyzer.Analyze("look at this", hasImages: true, contextTokens: 100_000);
        Assert.True(n.Vision);
        Assert.True(n.MinContext >= 130_000);
        Assert.Equal(3, TaskAnalyzer.Analyze("write the code", planMode: true).Complexity);
    }

    // ------------------------------------------------------------------ selection

    [Fact]
    public async Task Auto_picks_the_cheapest_model_that_is_good_enough()
    {
        await using var runtime = Runtime(TwoMockModels);
        var auto = runtime.Router.Auto;
        Assert.Equal(["mock:small", "mock:big"], auto.Candidates().Select(c => c.Qualified));
        Assert.Equal("mock:small", auto.ChooseFor("hi")!.Reference);
        Assert.Equal("mock:big", auto.ChooseFor("Refactor the architecture and debug the deadlock")!.Reference);
        // Stickiness: a model far above what a prompt needs isn't kept; one that fits is.
        Assert.Equal("mock:small", auto.ChooseFor("hi", current: "mock:big")!.Reference);
        Assert.Equal("mock:big", auto.ChooseFor("add a test for Parser.cs", current: "mock:big")!.Reference);
    }

    [Fact]
    public async Task Auto_respects_vision_context_and_strategy()
    {
        var settings = TwoMockModels.Replace("\"small\":{", "\"small\":{\"vision\":false,\"contextWindow\":16000,", StringComparison.Ordinal)
            .Replace("\"big\":{", "\"big\":{\"vision\":true,", StringComparison.Ordinal);
        await using var runtime = Runtime(settings);
        var auto = runtime.Router.Auto;
        Assert.Equal("mock:big", auto.Choose(new TaskNeeds(1, false, true, 32_000, "image"))!.Reference);
        Assert.Equal("mock:big", auto.Choose(new TaskNeeds(1, false, false, 32_000, "ctx"))!.Reference);

        await using var economy = Runtime(TwoMockModels.Replace("\"fetchProfiles\":false", "\"fetchProfiles\":false,\"strategy\":\"quality\"", StringComparison.Ordinal));
        Assert.Equal("mock:big", economy.Router.Auto.ChooseFor("add a test for Parser.cs")!.Reference);
    }

    [Fact]
    public async Task Auto_session_switches_model_per_prompt()
    {
        await using var runtime = Runtime(TwoMockModels);
        var session = runtime.CreateSession();
        Assert.True(session.AutoModel);
        var events = new List<AgentEvent>();
        session.Sink = new DelegateEventSink(e => { lock (events) events.Add(e); });

        await session.RunTurnAsync("hi");
        Assert.Equal("mock:small", session.Model.Qualified);
        await session.RunTurnAsync("Refactor the architecture of the scheduler and debug the race condition");
        Assert.Equal("mock:big", session.Model.Qualified);
        Assert.Contains(events, e => e is ModelChangedEvent { Model: "mock:big" });
        Assert.Contains(events, e => e is NoticeEvent n && n.Text.StartsWith("auto:", StringComparison.Ordinal) && n.Text.Contains("hard", StringComparison.Ordinal));

        session.SetModel("mock:small");
        Assert.False(session.AutoModel);
        session.SetModel("auto");
        Assert.True(session.AutoModel);
    }

    [Fact]
    public async Task Subagent_role_auto_resolves_without_a_prompt()
    {
        await using var runtime = Runtime(TwoMockModels.Replace("\"autoCompact\":false", "\"autoCompact\":false,\"models\":{\"subagent\":\"auto\"}", StringComparison.Ordinal), model: "mock:big");
        Assert.True(runtime.Router.IsAuto("subagent", "mock:big"));
        Assert.StartsWith("mock:", runtime.Router.Resolve("subagent", "mock:big").Qualified, StringComparison.Ordinal);
    }

    // ------------------------------------------------------------------ profiles and internet data

    [Fact]
    public void Profiles_come_from_catalog_settings_or_estimates()
    {
        var sonnet = ModelProfiles.Build("anthropic", "claude-sonnet-4-5", new ProviderConfig { Type = "anthropic" });
        Assert.Equal("catalog", sonnet.Source);
        Assert.Equal(9, sonnet.Intelligence);
        var unknown = ModelProfiles.Build("x", "acme-wizard-7", new ProviderConfig { Type = "openai-compatible" });
        Assert.Equal("estimate", unknown.Source);
        var overridden = ModelProfiles.Build("x", "acme-wizard-7", new ProviderConfig { Type = "openai-compatible", ModelOverrides = new() { ["acme-wizard-7"] = new ModelOverride { Intelligence = 8 } } });
        Assert.Equal(("settings", 8, 8), (overridden.Source, overridden.Intelligence, overridden.Coding));
    }

    private const string ModelsDev = """
        {"acme":{"id":"acme","models":{"acme-wizard-7":{"id":"acme-wizard-7","reasoning":true,"tool_call":true,
          "modalities":{"input":["text","image"],"output":["text"]},"cost":{"input":2,"output":12,"cache_read":0.2},"limit":{"context":300000,"output":32000}}}}}
        """;

    private const string OpenRouter = """
        {"data":[{"id":"other/tiny-1","context_length":64000,"pricing":{"prompt":"0.0000001","completion":"0.0000002"},
          "architecture":{"input_modalities":["text"]},"supported_parameters":["tools","temperature"],"top_provider":{"max_completion_tokens":8000}}]}
        """;

    private sealed class FakeCatalogHandler : HttpMessageHandler
    {
        public int Calls;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            var body = request.RequestUri!.Host.Contains("models.dev", StringComparison.Ordinal) ? ModelsDev : OpenRouter;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body) });
        }
    }

    [Fact]
    public async Task Internet_data_fills_unknown_models_and_is_cached()
    {
        var handler = new FakeCatalogHandler();
        ProviderHttp.OverrideHandler = handler;
        var cache = Path.Combine(_dir, "profiles.json");
        var data = await InternetModelData.FetchAsync(cache, CancellationToken.None);
        Assert.Equal(2, handler.Calls);
        Assert.Contains("models.dev", data.Source, StringComparison.Ordinal);

        var loaded = InternetModelData.Load(cache)!;
        var wizard = ModelProfiles.Build("x", "acme-wizard-7", new ProviderConfig { Type = "openai-compatible" }, loaded);
        Assert.Equal("internet", wizard.Source);
        Assert.Equal(300_000, wizard.Caps.ContextWindow);
        Assert.True(wizard.Caps.Vision);
        Assert.Equal(12m, wizard.Caps.OutputPricePerMTok);
        Assert.True(wizard.Intelligence >= 8);   // $12/Mtok output + reasoning
        var tiny = ModelProfiles.Build("x", "other/tiny-1", new ProviderConfig { Type = "openai-compatible" }, loaded);
        Assert.Equal(64_000, tiny.Caps.ContextWindow);
        Assert.Equal(0.2m, tiny.Caps.OutputPricePerMTok);
        Assert.True(tiny.Intelligence < wizard.Intelligence);
        Assert.False(loaded.IsStale);
    }

    // ------------------------------------------------------------------ extraction

    [Fact]
    public void Extracts_from_a_curl_command()
    {
        var spec = ModelSpecExtractor.Extract("""
            curl https://api.groq.com/openai/v1/chat/completions -H "Authorization: Bearer gsk_abcdefghijklmnopqrstuvwxyz0123" \
              -d '{"model": "llama-3.3-70b-versatile", "messages": [{"role":"user","content":"hi"}]}'
            """);
        Assert.Equal(("openai-compatible", "groq", "groq"), (spec.Type, spec.Profile, spec.Name));
        Assert.Equal("https://api.groq.com/openai/v1", spec.BaseUrl);
        Assert.Equal("gsk_abcdefghijklmnopqrstuvwxyz0123", spec.ApiKey);
        Assert.Equal(["llama-3.3-70b-versatile"], spec.Models);
    }

    [Fact]
    public void Extracts_from_an_sdk_snippet_and_env_lines()
    {
        var spec = ModelSpecExtractor.Extract("""
            from openai import OpenAI
            client = OpenAI(base_url="https://llm.example.org/v1", api_key="ex-9f8e7d6c5b4a39281706f5e4d3c2b1a0")
            resp = client.chat.completions.create(model="acme-coder-32b", messages=[...])
            """);
        Assert.Equal(("openai-compatible", "example"), (spec.Type, spec.Name));
        Assert.Equal("https://llm.example.org/v1", spec.BaseUrl);
        Assert.Equal("ex-9f8e7d6c5b4a39281706f5e4d3c2b1a0", spec.ApiKey);
        Assert.Equal(["acme-coder-32b"], spec.Models);

        var env = ModelSpecExtractor.Extract("ANTHROPIC_API_KEY=sk-ant-api03-abcdefghijklmnopqrstuvwxyz\nmodel: claude-sonnet-4-5, claude-haiku-4-5");
        Assert.Equal("anthropic", env.Type);
        Assert.Null(env.BaseUrl);
        Assert.Equal(["claude-sonnet-4-5", "claude-haiku-4-5"], env.Models);
    }

    [Fact]
    public void Extracts_several_providers_from_notes_with_headings()
    {
        var specs = ModelSpecExtractor.ExtractAll("""
            Azure OpenAI
            apikey: 1a2b3c4d5e6f7a8b9c0d1e2f3a4b5c6d
            endpoint: https://contoso-ai.openai.azure.com/
            model: gpt-5-mini, gpt-5.1

            Realtime audio
            endpoint: https://contoso-ai.openai.azure.com/openai/v1/realtime?model=gpt-realtime
            Apikey: 9z8y7x6w5v4u3t2s1r0q9p8o7n6m5l4k

            Deep Seek
            Deep Seek Api Key: sk-0123456789abcdef0123456789abcdef
            Model Id: deepseek-chat

            Anthropic
            ApiKey: sk-ant-api03-abcdefghijklmnopqrstuvwxyz012345
            workspaceId: wrkspc_01AbCdEfGhIjKlMn
            model: claude-opus-4-5

            Search
            apikey: tvly-abcdefghijklmnopqrstuvwxyz
            """);
        Assert.Equal(["azure", "deepseek", "anthropic"], specs.Select(s => s.Name));
        var azure = specs[0];
        Assert.Equal("azure", azure.Type);
        Assert.Equal("https://contoso-ai.openai.azure.com/openai/v1", azure.BaseUrl);
        Assert.Equal(["gpt-5-mini", "gpt-5.1"], azure.Models);
        Assert.Equal("deepseek", specs[1].Type);
        Assert.Equal("wrkspc_01AbCdEfGhIjKlMn", specs[2].Headers["anthropic-workspace-id"]);
    }

    [Theory]
    [InlineData("ollama at http://localhost:11434 with model qwen3:8b", "ollama", "http://localhost:11434", "qwen3:8b")]
    [InlineData("LM Studio http://127.0.0.1:1234/v1 model: mistral-small", "openai-compatible", "http://127.0.0.1:1234/v1", "mistral-small")]
    [InlineData("my openrouter key sk-or-v1-0123456789abcdef0123456789 use anthropic/claude-sonnet-4.5", "openai-compatible", "https://openrouter.ai/api/v1", "anthropic/claude-sonnet-4.5")]
    public void Infers_the_service(string text, string type, string baseUrl, string model)
    {
        var spec = ModelSpecExtractor.Extract(text);
        Assert.Equal(type, spec.Type);
        Assert.Equal(baseUrl, spec.BaseUrl);
        Assert.Contains(model, spec.Models);
        Assert.Empty(ModelRegistration.Problems(spec));
    }

    [Fact]
    public void Reports_what_is_missing()
    {
        var spec = ModelSpecExtractor.Extract("please add the model my-model to dotcode");
        Assert.NotEmpty(ModelRegistration.Problems(spec));
        Assert.Contains("(none)", ExtractedModelSpec.Mask(null), StringComparison.Ordinal);
        Assert.Equal("sk-a…wxyz", ExtractedModelSpec.Mask("sk-abcdefghijklmnopqrstuvwxyz"));
    }

    // ------------------------------------------------------------------ registration

    [Fact]
    public async Task Registration_keeps_the_key_out_of_settings()
    {
        var settingsPath = Path.Combine(Cfg, "settings.json");
        var spec = ModelRegistration.Prepare("base_url=https://llm.example.org/v1\napi_key=ex-9f8e7d6c5b4a39281706f5e4d3c2b1a0\nmodel=acme-coder-32b", null, null, null, null, null).Single();
        var result = ModelRegistration.Save(spec, settingsPath, setDefault: true);
        Assert.Equal("example", result.ProviderName);
        Assert.Equal("EXAMPLE_API_KEY", result.SecretName);

        var text = File.ReadAllText(settingsPath);
        Assert.DoesNotContain("9f8e7d6c5b4a", text, StringComparison.Ordinal);
        var json = JsonNode.Parse(text)!;
        Assert.Equal("${secret:EXAMPLE_API_KEY}", (string?)json["providers"]!["example"]!["apiKey"]);
        Assert.Equal("example:acme-coder-32b", (string?)json["model"]);
        Assert.Equal("ex-9f8e7d6c5b4a39281706f5e4d3c2b1a0", ConfigValue.Expand("${secret:EXAMPLE_API_KEY}"));

        // Registering again merges models instead of replacing the entry.
        var more = ModelRegistration.Prepare("", "example", "openai-compatible", "https://llm.example.org/v1", "${env:EXAMPLE_KEY}", ["acme-chat-8b"]).Single();
        Assert.True(ModelRegistration.Save(more, settingsPath, setDefault: false).Updated);
        json = JsonNode.Parse(File.ReadAllText(settingsPath))!;
        Assert.Equal(["acme-coder-32b", "acme-chat-8b"], json["providers"]!["example"]!["models"]!.AsArray().Select(n => (string)n!));
        Assert.Equal("${env:EXAMPLE_KEY}", (string?)json["providers"]!["example"]!["apiKey"]);

        await using var runtime = Runtime("{}", model: "mock:echo");
        Assert.True(runtime.Router.Providers.ContainsKey("example"));
    }

    [Fact]
    public async Task RegisterModel_tool_previews_and_saves()
    {
        var script = Path.Combine(_dir, "script.json");
        File.WriteAllText(script, $$$"""
            {"responses":[
              {"match":"step-one","toolCalls":[{"name":"RegisterModel","input":{"text":"endpoint https://api.together.xyz/v1 key: tk-0123456789abcdef0123456789abcdef model meta-llama/Llama-3.3-70B-Instruct-Turbo","dry_run":true}}]},
              {"match":"Dry run","text":"previewed"},
              {"match":"step-two","toolCalls":[{"name":"RegisterModel","input":{"text":"endpoint https://api.together.xyz/v1 key: tk-0123456789abcdef0123456789abcdef model meta-llama/Llama-3.3-70B-Instruct-Turbo","verify":false}}]},
              {"match":"Registered provider","text":"done"}]}
            """);
        var settings = $$$"""{"providers":{"mock":{"type":"mock","script":{{{JsonSerializer.Serialize(script, TestJson.Default.String)}}}}},"autoModel":{"fetchProfiles":false},"autoCompact":false}""";
        await using var runtime = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:scripted", SettingsJson = settings, NoMcp = true, PersistSession = false, DangerouslySkipPermissions = true });
        var session = runtime.CreateSession();
        var events = new List<AgentEvent>();
        session.Sink = new DelegateEventSink(e => { lock (events) events.Add(e); });

        await session.RunTurnAsync("step-one");
        var preview = events.OfType<ToolCompletedEvent>().Last();
        Assert.False(preview.IsError, preview.Output);
        Assert.Contains("together", preview.Output, StringComparison.Ordinal);
        Assert.DoesNotContain("0123456789abcdef0123", preview.Output, StringComparison.Ordinal);
        var userSettings = Path.Combine(Cfg, "settings.json");
        Assert.False(File.Exists(userSettings) && File.ReadAllText(userSettings).Contains("together", StringComparison.Ordinal));

        await session.RunTurnAsync("step-two");
        var saved = events.OfType<ToolCompletedEvent>().Last();
        Assert.False(saved.IsError, saved.Output);
        Assert.StartsWith("Registered together", saved.Summary, StringComparison.Ordinal);
        Assert.True(runtime.Router.Providers.ContainsKey("together"));
        Assert.DoesNotContain("0123456789abcdef0123", File.ReadAllText(Path.Combine(Cfg, "settings.json")), StringComparison.Ordinal);
    }
}
