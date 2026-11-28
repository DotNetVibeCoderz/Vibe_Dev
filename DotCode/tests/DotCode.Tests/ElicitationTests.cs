using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Mcp;
using DotCode.Engine.Permissions;

namespace DotCode.Tests;

/// <summary>MCP elicitations become ordinary questions to the user.</summary>
public sealed class ElicitationTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-elicit-" + Guid.NewGuid().ToString("n")[..8]);
    private readonly AgentRuntime _runtime;
    private readonly AgentSession _session;

    public ElicitationTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
        _runtime = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", NoMcp = true, PersistSession = false });
        _session = _runtime.CreateSession(persist: false);
    }

    public void Dispose()
    {
        _runtime.DisposeAsync().AsTask().GetAwaiter().GetResult();
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private sealed class Answers(params string[] answers) : IInteractionHandler
    {
        public List<UserQuestion> Asked { get; } = [];
        public ValueTask<PermissionDecision> RequestPermissionAsync(PermissionRequest request, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<PlanDecision> ReviewPlanAsync(string plan, CancellationToken ct) => throw new NotSupportedException();
        public ValueTask<IReadOnlyList<UserQuestionAnswer>?> AskQuestionsAsync(IReadOnlyList<UserQuestion> questions, CancellationToken ct)
        {
            Asked.AddRange(questions);
            return ValueTask.FromResult<IReadOnlyList<UserQuestionAnswer>?>(questions.Select((q, i) => new UserQuestionAnswer(q.Question, answers[i])).ToList());
        }
    }

    private static readonly System.Text.Json.JsonElement Schema = DotCodeJson.Parse("""
        {"type":"object","properties":{
          "name":{"type":"string","title":"Name"},
          "age":{"type":"integer"},
          "tier":{"type":"string","enum":["free","pro"],"enumNames":["Free","Pro"]},
          "news":{"type":"boolean"}},
         "required":["name","tier"]}
        """);

    [Fact]
    public async Task A_form_is_asked_field_by_field_and_typed()
    {
        var ui = new Answers("Ada", "36", "Pro", "No");
        _session.Interaction = ui;
        var result = await Elicitation.AskAsync(_session, new McpElicitation("crm", "form", "Create the account", Schema, null, null), CancellationToken.None);
        Assert.Equal("accept", result.Action);
        Assert.Equal("""{"name":"Ada","age":36,"tier":"pro","news":false}""", result.Content!.Value.GetRawText());
        Assert.Equal(4, ui.Asked.Count);
        Assert.StartsWith("[MCP crm] Create the account", ui.Asked[0].Question, StringComparison.Ordinal);
        Assert.Equal(["Free", "Pro"], ui.Asked[2].Options.Select(o => o.Label));
    }

    [Fact]
    public async Task Optional_fields_can_be_left_empty_and_bad_values_cancel()
    {
        _session.Interaction = new Answers("Ada", "(leave empty)", "Free", "(leave empty)");
        var ok = await Elicitation.AskAsync(_session, new McpElicitation("crm", "form", "x", Schema, null, null), CancellationToken.None);
        Assert.Equal("""{"name":"Ada","tier":"free"}""", ok.Content!.Value.GetRawText());

        _session.Interaction = new Answers("Ada", "old", "Free", "Yes");
        var bad = await Elicitation.AskAsync(_session, new McpElicitation("crm", "form", "x", Schema, null, null), CancellationToken.None);
        Assert.Equal("cancel", bad.Action);
    }

    [Fact]
    public async Task Url_mode_shows_the_link_and_without_a_user_everything_is_declined()
    {
        var ui = new Answers("Done — continue");
        _session.Interaction = ui;
        var accepted = await Elicitation.AskAsync(_session, new McpElicitation("pay", "url", "Authorize payment", null, "https://pay.example/approve?id=1", "e1"), CancellationToken.None);
        Assert.Equal("accept", accepted.Action);
        Assert.Contains("https://pay.example/approve?id=1", ui.Asked[0].Question, StringComparison.Ordinal);

        var notWeb = await Elicitation.AskAsync(_session, new McpElicitation("pay", "url", "x", null, "file:///etc/passwd", "e2"), CancellationToken.None);
        Assert.Equal("decline", notWeb.Action);

        _session.Interaction = NonInteractiveHandler.Instance;
        Assert.Equal("decline", (await Elicitation.AskAsync(_session, new McpElicitation("crm", "form", "x", Schema, null, null), CancellationToken.None)).Action);
    }
}
