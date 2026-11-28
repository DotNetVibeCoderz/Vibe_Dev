using System.Globalization;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;

namespace DotCode.Engine.Mcp;

/// <summary>An MCP server asking the user for input (<c>elicitation/create</c>): a form described by a flat JSON
/// schema, or (protocol 2025-11-25) a URL the user opens to finish a step out of band (sign-in, payment…).</summary>
public sealed record McpElicitation(string Server, string Mode, string Message, JsonElement? Schema, string? Url, string? ElicitationId);

/// <summary>accept (with <see cref="Content"/> for forms) | decline | cancel.</summary>
public sealed record McpElicitationResult(string Action, JsonElement? Content = null)
{
    public static readonly McpElicitationResult Decline = new("decline");
    public static readonly McpElicitationResult Cancel = new("cancel");
}

/// <summary>Turns elicitations into ordinary questions, so every surface that can ask the user something (TUI dialog,
/// SDK question handler) can answer them; without a user (<c>-p</c>) they are declined. The URL is shown, never
/// opened automatically.</summary>
public static class Elicitation
{
    private const string Accept = "Done — continue", DeclineLabel = "Decline", Yes = "Yes", No = "No", Skip = "(leave empty)";

    public static async Task<McpElicitationResult> AskAsync(AgentSession session, McpElicitation request, CancellationToken ct)
    {
        session.Emit(new NoticeEvent(NoticeLevel.Info, $"MCP server '{request.Server}' is asking for input"));
        if (request.Mode == "url")
        {
            if (request.Url is not { Length: > 0 } url || !Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("https" or "http"))
                return McpElicitationResult.Decline;
            var q = new UserQuestion($"[MCP {request.Server}] {request.Message}\nOpen this link to continue (check the address first): {url}", "MCP link",
                [new QuestionOption(Accept, "I finished the step in the browser"), new QuestionOption(DeclineLabel, "Don't continue")]);
            var answers = await session.Interaction.AskQuestionsAsync([q], ct).ConfigureAwait(false);
            if (answers is null) return McpElicitationResult.Decline;
            return answers.FirstOrDefault()?.Answer == Accept ? new McpElicitationResult("accept") : McpElicitationResult.Decline;
        }

        var fields = Fields(request.Schema);
        if (fields.Count == 0)
        {
            var confirm = new UserQuestion($"[MCP {request.Server}] {request.Message}", "MCP", [new QuestionOption(Yes), new QuestionOption(DeclineLabel)]);
            var a = await session.Interaction.AskQuestionsAsync([confirm], ct).ConfigureAwait(false);
            return a?.FirstOrDefault()?.Answer == Yes ? new McpElicitationResult("accept", DotCodeJson.EmptyObject) : a is null ? McpElicitationResult.Decline : McpElicitationResult.Cancel;
        }

        var questions = fields.Select((f, i) => new UserQuestion(
            (i == 0 ? $"[MCP {request.Server}] {request.Message}\n" : "") + $"{f.Title}{(f.Description is { Length: > 0 } d ? $" — {d}" : "")}{(f.Required ? "" : " (optional)")}",
            Header(f.Title), f.Options())).ToList();
        var replies = await session.Interaction.AskQuestionsAsync(questions, ct).ConfigureAwait(false);
        if (replies is null) return McpElicitationResult.Decline;
        if (replies.Count < fields.Count) return McpElicitationResult.Cancel;

        var values = new List<(Field F, object? Value)>();
        for (var i = 0; i < fields.Count; i++)
        {
            var (ok, value) = fields[i].Convert(replies[i].Answer);
            if (!ok)
            {
                session.Emit(new NoticeEvent(NoticeLevel.Warning, $"'{replies[i].Answer}' is not a valid {fields[i].Type} for {fields[i].Title}; the request was cancelled"));
                return McpElicitationResult.Cancel;
            }
            if (value is null && fields[i].Required) return McpElicitationResult.Cancel;
            values.Add((fields[i], value));
        }
        var content = DotCodeJson.Build(w =>
        {
            w.WriteStartObject();
            foreach (var (f, v) in values)
            {
                switch (v)
                {
                    case null: continue;
                    case bool b: w.WriteBoolean(f.Name, b); break;
                    case long l: w.WriteNumber(f.Name, l); break;
                    case double d: w.WriteNumber(f.Name, d); break;
                    default: w.WriteString(f.Name, v.ToString()); break;
                }
            }
            w.WriteEndObject();
        });
        return new McpElicitationResult("accept", content);
    }

    private static string Header(string title) => title.Length <= 12 ? title : title[..12];

    internal sealed record Field(string Name, string Title, string? Description, string Type, bool Required, IReadOnlyList<(string Value, string Label)> Choices, string? Default)
    {
        public List<QuestionOption> Options()
        {
            if (Type == "boolean") return [new(Yes), new(No)];
            var opts = Choices.Select(c => new QuestionOption(c.Label)).ToList();
            if (Default is { } d && Choices.Count == 0) opts.Add(new QuestionOption(d, "default"));
            if (!Required) opts.Add(new QuestionOption(Skip));
            return opts;
        }

        public (bool Ok, object? Value) Convert(string answer)
        {
            answer = answer.Trim();
            if (answer == Skip || answer.Length == 0) return (true, null);
            switch (Type)
            {
                case "boolean":
                    return answer.Equals(Yes, StringComparison.OrdinalIgnoreCase) || answer is "true" or "y" ? (true, true)
                         : answer.Equals(No, StringComparison.OrdinalIgnoreCase) || answer is "false" or "n" ? (true, false) : (false, null);
                case "integer":
                    return long.TryParse(answer, NumberStyles.Integer, CultureInfo.InvariantCulture, out var l) ? (true, l) : (false, null);
                case "number":
                    return double.TryParse(answer, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? (true, n) : (false, null);
                default:
                    if (Choices.Count > 0)
                    {
                        var c = Choices.FirstOrDefault(c => c.Label == answer || c.Value == answer);
                        return c.Value is null ? (false, null) : (true, c.Value);
                    }
                    return (true, answer);
            }
        }
    }

    /// <summary>The form's fields (elicitation schemas are flat: string/number/integer/boolean, enums).</summary>
    internal static List<Field> Fields(JsonElement? schema)
    {
        var list = new List<Field>();
        if (schema?.GetProp("properties") is not { ValueKind: JsonValueKind.Object } props) return list;
        var required = schema.Value.GetProp("required") is { ValueKind: JsonValueKind.Array } req
            ? req.EnumerateArray().Select(r => r.GetString()).ToHashSet() : [];
        foreach (var p in props.EnumerateObject())
        {
            var s = p.Value;
            var choices = new List<(string, string)>();
            if (s.GetProp("enum") is { ValueKind: JsonValueKind.Array } en)
            {
                var names = s.GetProp("enumNames") is { ValueKind: JsonValueKind.Array } nm ? nm.EnumerateArray().Select(x => x.GetString() ?? "").ToList() : [];
                var i = 0;
                foreach (var v in en.EnumerateArray())
                {
                    var value = v.ValueKind == JsonValueKind.String ? v.GetString()! : v.GetRawText();
                    choices.Add((value, i < names.Count && names[i].Length > 0 ? names[i] : value));
                    i++;
                }
            }
            else if (s.GetProp("oneOf") is { ValueKind: JsonValueKind.Array } one)
                foreach (var o in one.EnumerateArray())
                    if (o.GetString("const") is { } c) choices.Add((c, o.GetString("title") ?? c));
            var def = s.GetProp("default") is { } dv ? (dv.ValueKind == JsonValueKind.String ? dv.GetString() : dv.GetRawText()) : null;
            list.Add(new Field(p.Name, s.GetString("title") ?? p.Name, s.GetString("description"), s.GetString("type") ?? "string", required.Contains(p.Name), choices, def));
        }
        return list;
    }
}
