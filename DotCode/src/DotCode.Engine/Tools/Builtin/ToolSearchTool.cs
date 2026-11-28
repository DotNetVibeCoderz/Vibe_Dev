using System.Text;
using DotCode.Abstractions;
using System.Text.Json;
using DotCode.Engine.Agent;

namespace DotCode.Engine.Tools.Builtin;

/// <summary>Loads the schemas of deferred tools on demand. When many MCP tools are connected their schemas are left
/// out of the request (only names are listed); the model searches here and the matched tools are sent with the next
/// request, which keeps the prompt small and the cache stable.</summary>
public sealed class ToolSearchTool : Tool
{
    public override string Name => "ToolSearch";
    public override string Description => """
        Fetches full schema definitions for deferred tools so they can be called. Deferred tools are listed by name in the system prompt; until fetched, only the name is known and the tool cannot be called correctly.
        Query forms:
        - "select:Read,Edit,Grep" — fetch these exact tools by name
        - "notebook jupyter" — keyword search, up to max_results best matches
        - "+slack send" — require "slack" in the name, rank by the remaining terms
        Matched tools become callable from your next response.
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "query":{"type":"string","description":"Query to find deferred tools: \"select:<name>[,<name>...]\" or keywords"},
          "max_results":{"type":"integer","description":"Maximum number of results (default 5)"}},
         "required":["query"]}
        """);
    public override bool IsReadOnly(JsonElement input) => true;
    public override bool IsConcurrencySafe(JsonElement input) => false;
    public override bool IsEnabled(AgentSession session) => session.ToolSearchActive;
    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession s) => new(PermissionKind.None);
    public override string DisplayName(JsonElement input, AgentSession s) => $"ToolSearch({Str(input, "query")})";
    public override int MaxResultChars => 100_000;

    public static List<Tool> Search(IReadOnlyList<Tool> deferred, string query, int max)
    {
        query = query.Trim();
        if (query.StartsWith("select:", StringComparison.OrdinalIgnoreCase))
        {
            var names = query[7..].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return [.. names.Select(n => deferred.FirstOrDefault(t => t.Name == n) ?? deferred.FirstOrDefault(t => string.Equals(t.Name, n, StringComparison.OrdinalIgnoreCase)))
                .Where(t => t is not null).Distinct()!];
        }
        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(t => t.ToLowerInvariant()).ToList();
        var required = terms.Where(t => t.StartsWith('+') && t.Length > 1).Select(t => t[1..]).ToList();
        var ranked = terms.Select(t => t.TrimStart('+')).Where(t => t.Length > 0).ToList();
        return [.. deferred
            .Select(t => (Tool: t, Name: t.Name.ToLowerInvariant(), Desc: SafeDescription(t).ToLowerInvariant()))
            .Where(x => required.All(r => x.Name.Contains(r, StringComparison.Ordinal)))
            .Select(x => (x.Tool, Score: ranked.Sum(term =>
                (x.Name.Split("__", StringSplitOptions.RemoveEmptyEntries).Any(p => p == term) ? 6 : 0)
                + (x.Name.Contains(term, StringComparison.Ordinal) ? 3 : 0)
                + (x.Desc.Contains(term, StringComparison.Ordinal) ? 1 : 0))))
            .Where(x => x.Score > 0 || (ranked.Count == 0 && required.Count > 0))
            .OrderByDescending(x => x.Score).ThenBy(x => x.Tool.Name, StringComparer.Ordinal)
            .Take(Math.Max(1, max))
            .Select(x => x.Tool)];
    }

    private static string SafeDescription(Tool t)
    {
        try { return t.Description; }
        catch (Exception) { return ""; }
    }

    public override Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        var session = ctx.Session;
        var deferred = session.DeferredTools();
        var matches = Search(deferred, Str(input, "query"), input.GetInt("max_results") ?? 5);
        if (matches.Count == 0)
            return Task.FromResult(ToolResult.Ok($"No deferred tools matched \"{Str(input, "query")}\". {deferred.Count} deferred tools are available; try other keywords or select:<exact name>.", "No matches"));
        session.LoadDeferredTools(matches.Select(t => t.Name));
        var sb = new StringBuilder("<functions>\n");
        foreach (var t in matches)
        {
            var schema = DotCodeJson.Build(w =>
            {
                w.WriteStartObject();
                w.WriteString("name", t.Name);
                w.WriteString("description", SafeDescription(t));
                w.WritePropertyName("parameters");
                t.InputSchema.WriteTo(w);
                w.WriteEndObject();
            }).GetRawText();
            sb.Append("<function>").Append(schema).Append("</function>\n");
        }
        sb.Append("</functions>\nThese tools are now loaded and can be called directly.");
        return Task.FromResult(ToolResult.Ok(sb.ToString(), $"Loaded {matches.Count} tool{(matches.Count == 1 ? "" : "s")}: {string.Join(", ", matches.Select(m => m.Name))}"));
    }
}
