using System.Text;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Configuration;
using DotCode.Providers;

namespace DotCode.Engine.Tools.Builtin;

/// <summary>Registers a model/provider from whatever the user gave: free text, a file, a web page and/or explicit
/// fields. The key goes to ~/.dotcode/secrets.json; settings get a reference.</summary>
public sealed class RegisterModelTool : Tool
{
    public override string Name => "RegisterModel";
    public override string Description => """
        Registers a new model provider so DotCode can use it. Pass whatever the user provided: free-form text (a note, curl command, SDK snippet, .env lines, JSON) in `text`, a file path in `file`, or a web page in `url` — DotCode extracts the provider type, base URL, API key and model ids itself. Explicit fields override what was extracted. The API key is stored in ~/.dotcode/secrets.json (settings.json only gets a ${secret:...} reference) and never echoed back. Use dry_run=true to show what would be saved and ask the user when something is missing or ambiguous. After saving, the model is usable as <name>:<model> (e.g. /model myprovider:my-model) and as an "auto" model candidate.
        """;
    public override JsonElement InputSchema { get; } = Schema("""
        {"type":"object","properties":{
          "text":{"type":"string","description":"Free-form text containing the model details"},
          "file":{"type":"string","description":"Path to a text file with the details"},
          "url":{"type":"string","description":"Web page describing the model/provider (docs, model card)"},
          "name":{"type":"string","description":"Provider name to register (default: derived from the host or type)"},
          "type":{"type":"string","description":"anthropic | openai | azure | gemini | deepseek | ollama | openai-compatible, or a compatible profile (openrouter, groq, together, fireworks, mistral, lmstudio, vllm, litellm)"},
          "base_url":{"type":"string"},
          "api_key":{"type":"string","description":"The key, or ${env:NAME} to read it from an environment variable"},
          "models":{"type":"array","items":{"type":"string"}},
          "set_default":{"type":"boolean","description":"Make the first model the default main model"},
          "verify":{"type":"boolean","description":"Send a tiny test request after saving (default true)"},
          "dry_run":{"type":"boolean","description":"Only show what was extracted; save nothing"}},
         "required":[]}
        """);

    public override bool IsReadOnly(JsonElement input) => input.GetBool("dry_run") == true;
    public override bool IsEnabled(AgentSession session) => !session.IsSubagent;
    public override string DisplayName(JsonElement input, AgentSession s) =>
        $"RegisterModel({input.GetString("name") ?? input.GetString("file") ?? input.GetString("url") ?? (input.GetBool("dry_run") == true ? "preview" : "from text")})";

    public override PermissionTarget GetPermissionTarget(JsonElement input, AgentSession session) =>
        input.GetBool("dry_run") == true ? new(PermissionKind.None) : new(PermissionKind.Other, "register-model");

    public override (string Title, string? Detail, string? Diff) DescribeForPermission(JsonElement input, AgentSession session)
    {
        var detail = "Writes providers to ~/.dotcode/settings.json and the API key to ~/.dotcode/secrets.json.";
        if (input.GetString("url") is { } url) detail += $"\nReads {url}";
        if (input.GetString("file") is { } file) detail += $"\nReads {file}";
        return (DisplayName(input, session), detail, null);
    }

    public override async Task<ToolResult> ExecuteAsync(JsonElement input, ToolContext ctx, CancellationToken ct)
    {
        string source;
        try { source = await ModelRegistration.LoadSourceAsync(input.GetString("text"), input.GetString("file"), input.GetString("url"), ctx.Cwd, ct).ConfigureAwait(false); }
        catch (Exception ex) when (ex is IOException or HttpRequestException or ArgumentException or UnauthorizedAccessException or TaskCanceledException)
        {
            return ToolResult.Error($"Could not read the source: {ex.Message}");
        }

        List<string>? models = null;
        if (input.GetProp("models") is { ValueKind: JsonValueKind.Array } arr) models = [.. arr.EnumerateArray().Where(e => e.ValueKind == JsonValueKind.String).Select(e => e.GetString()!)];
        var specs = ModelRegistration.Prepare(source, input.GetString("name"), input.GetString("type"), input.GetString("base_url"), input.GetString("api_key"), models);

        var sb = new StringBuilder();
        var ready = new List<ExtractedModelSpec>();
        foreach (var spec in specs)
        {
            sb.AppendLine(specs.Count > 1 ? $"Found provider {spec.Name ?? "?"}:" : "Extracted:").AppendLine(spec.Describe());
            var problems = ModelRegistration.Problems(spec);
            if (problems.Count > 0) sb.Append("Missing: ").AppendLine(string.Join(", ", problems));
            else ready.Add(spec);
            sb.AppendLine();
        }
        if (input.GetBool("dry_run") == true) return ToolResult.Ok(sb.Append("Dry run: nothing saved.").ToString(), $"Preview of {Util.TextUtil.Plural(specs.Count, "provider")}");
        if (ready.Count == 0)
            return new ToolResult { Content = [new TextPart(sb.Append("Nothing saved. Ask the user for the missing details, then call RegisterModel again with explicit fields.").ToString())], IsError = true, Summary = "Missing details" };

        var registered = new List<(RegistrationResult Result, ExtractedModelSpec Spec)>();
        var setDefault = input.GetBool("set_default") == true;
        foreach (var spec in ready)
        {
            try
            {
                var result = ModelRegistration.Save(spec, DotCodePaths.UserSettings, setDefault && registered.Count == 0);
                registered.Add((result, spec));
                sb.AppendLine($"{(result.Updated ? "Updated" : "Registered")} provider \"{result.ProviderName}\": {string.Join(", ", spec.Models.Select(m => $"{result.ProviderName}:{m}"))}");
                if (result.SecretName is { } secret) sb.AppendLine($"  API key stored in {DotCodePaths.Secrets} as {secret}.");
                if (result.DefaultModel is { } def) sb.AppendLine($"  Default model set to {def}.");
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
            {
                sb.AppendLine($"Could not save {spec.Name}: {ex.Message}");
            }
        }
        if (registered.Count == 0) return ToolResult.Error(sb.ToString().TrimEnd());
        sb.AppendLine($"Settings: {DotCodePaths.UserSettings}");

        ctx.Session.Runtime.Reload();
        var router = ctx.Session.Runtime.Router;
        if (input.GetBool("verify") != false)
            foreach (var (result, spec) in registered)
                if (router.Providers.TryGetValue(result.ProviderName, out var cfg))
                {
                    ctx.Progress($"Verifying {result.ProviderName}…");
                    var (ok, message) = await ModelRegistration.VerifyAsync(result.ProviderName, cfg, spec.Models[0], ct).ConfigureAwait(false);
                    sb.AppendLine((ok ? "Verified: " : "Verification failed: ") + message);
                }

        // Capability profiles for the "auto" model; unknown models get public metadata from the internet.
        List<ModelProfile> Profiles(InternetModelData? internet) =>
            [.. registered.SelectMany(r => r.Spec.Models.Select(m => ModelProfiles.Build(r.Result.ProviderName, m, router.Providers.GetValueOrDefault(r.Result.ProviderName), internet)))];
        var profiles = Profiles(router.Auto.Internet);
        if (profiles.Any(p => p.Source == "estimate") && ctx.Session.Runtime.Settings.AutoModel?.FetchProfiles != false)
        {
            try
            {
                ctx.Progress("Looking up model capabilities…");
                profiles = Profiles(await router.Auto.RefreshProfilesAsync(ct).ConfigureAwait(false));
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException) { sb.AppendLine("(Could not download public model data; scores are estimates.)"); }
        }
        sb.AppendLine("Capabilities:");
        foreach (var p in profiles) sb.AppendLine("  " + ModelProfiles.Describe(p));
        if (profiles.Any(p => p.Source == "estimate"))
            sb.AppendLine("Exact scores can be set in providers.<name>.modelOverrides.<model>.intelligence/coding/speed (1-10).");
        return ToolResult.Ok(sb.ToString().TrimEnd(), $"Registered {string.Join(", ", registered.Select(r => r.Result.ProviderName))} ({TextUtilPlural(registered.Sum(r => r.Spec.Models.Count))})");
    }

    private static string TextUtilPlural(int n) => Util.TextUtil.Plural(n, "model");
}
