using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using DotCode.Abstractions;
using DotCode.Providers;
using DotCode.Providers.Http;

namespace DotCode.Engine.Configuration;

public sealed record RegistrationResult(string ProviderName, string SettingsPath, IReadOnlyList<string> Models, string? SecretName, bool Updated, string? DefaultModel);

/// <summary>Registers a model/provider described in free-form text, a file or a web page: extracts the details
/// (<see cref="ModelSpecExtractor"/>), stores the API key in <c>~/.dotcode/secrets.json</c> (settings get a
/// <c>${secret:NAME}</c> reference, never the key) and writes <c>providers.&lt;name&gt;</c> to settings.</summary>
public static partial class ModelRegistration
{
    /// <summary>Text to extract from: inline text, a file's content and/or a page's text, concatenated.</summary>
    public static async Task<string> LoadSourceAsync(string? text, string? file, string? url, string cwd, CancellationToken ct)
    {
        var sb = new StringBuilder();
        if (!string.IsNullOrWhiteSpace(text)) sb.AppendLine(text);
        if (!string.IsNullOrWhiteSpace(file))
        {
            var path = DotCodePaths.Resolve(file, cwd);
            if (!File.Exists(path)) throw new FileNotFoundException($"File not found: {file}");
            sb.AppendLine(await File.ReadAllTextAsync(path, ct).ConfigureAwait(false));
        }
        if (!string.IsNullOrWhiteSpace(url))
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")) throw new ArgumentException($"Not an http(s) URL: {url}");
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(30));
            using var resp = await ProviderHttp.GetClient().GetAsync(uri, cts.Token).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();
            var body = await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
            var html = resp.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) == true;
            sb.AppendLine(html ? Tools.Builtin.WebFetchTool.HtmlToMarkdown(body) : body);
        }
        return sb.ToString();
    }

    /// <summary>A lone argument: an existing file, a page URL to read, or the text itself.</summary>
    public static (string? Text, string? File, string? Url) Classify(string source, string cwd)
    {
        var s = source.Trim();
        if (s.Length < 400 && !s.Contains('\n') && File.Exists(DotCodePaths.Resolve(s, cwd))) return (null, s, null);
        // A bare URL that isn't an API endpoint is a page describing the model (docs, model card, a note).
        if (Regex.IsMatch(s, @"^https?://\S+$") && !LooksLikeApiEndpoint(s)) return (null, null, s);
        return (s, null, null);
    }

    private static bool LooksLikeApiEndpoint(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u)
        && (u.IsLoopback || u.Host.StartsWith("api.", StringComparison.OrdinalIgnoreCase) || Regex.IsMatch(u.AbsolutePath, @"/v\d+(beta)?(/|$)|/openai(/|$)|/chat/completions|/messages$"));

    /// <summary>Applies explicit values over what was extracted.</summary>
    public static void Override(ExtractedModelSpec spec, string? name, string? type, string? baseUrl, string? apiKey, IEnumerable<string>? models, string? profile, string? api)
    {
        if (name is { Length: > 0 }) spec.Name = name.Trim().ToLowerInvariant();
        if (type is { Length: > 0 })
        {
            var t = type.Trim().ToLowerInvariant();
            if (ProviderFactory.KnownTypes.Contains(t)) spec.Type = t;
            else { spec.Type = "openai-compatible"; spec.Profile = t; }
        }
        if (profile is { Length: > 0 }) spec.Profile = profile.Trim().ToLowerInvariant();
        if (baseUrl is { Length: > 0 }) spec.BaseUrl = ModelSpecExtractor.NormalizeBaseUrl(baseUrl, spec.Type);
        if (apiKey is { Length: > 0 })
        {
            if (Regex.Match(apiKey, @"^\$\{?(?:env:)?([A-Za-z_][A-Za-z0-9_]*)\}?$") is { Success: true } env) { spec.ApiKeyEnv = env.Groups[1].Value; spec.ApiKey = null; }
            else spec.ApiKey = apiKey.Trim();
        }
        if (models is not null)
        {
            var list = models.Where(m => m.Trim().Length > 0).Select(m => m.Trim()).ToList();
            if (list.Count > 0) { spec.Models.Clear(); spec.Models.AddRange(list); }
        }
        if (api is { Length: > 0 }) spec.Api = api.Trim().ToLowerInvariant();
        spec.Notes.RemoveAll(n => n.StartsWith("No API key", StringComparison.Ordinal) && (spec.ApiKey is not null || spec.ApiKeyEnv is not null || !spec.NeedsKey)
                                  || n.StartsWith("No model id", StringComparison.Ordinal) && spec.Models.Count > 0
                                  || n.StartsWith("Could not tell", StringComparison.Ordinal) && spec.Type is not null);
    }

    /// <summary>Specs found in <paramref name="source"/> with explicit values applied. Explicit fields go to the
    /// single spec, or to the one whose name matches <paramref name="name"/>; with several specs and no name, all
    /// are returned.</summary>
    public static List<ExtractedModelSpec> Prepare(string source, string? name, string? type, string? baseUrl, string? apiKey, IReadOnlyList<string>? models)
    {
        var specs = source.Trim().Length == 0 ? [new ExtractedModelSpec()] : ModelSpecExtractor.ExtractAll(source);
        if (specs.Count > 1 && name is { Length: > 0 })
        {
            var match = specs.Where(s => string.Equals(s.Name, name.Trim(), StringComparison.OrdinalIgnoreCase)).ToList();
            if (match.Count > 0) specs = match;
        }
        bool hasExplicit = type is { Length: > 0 } || baseUrl is { Length: > 0 } || apiKey is { Length: > 0 } || models is { Count: > 0 };
        if (specs.Count == 1 || hasExplicit && specs.Count > 1 && name is null)
        {
            if (specs.Count > 1) specs = [specs[0]];
            Override(specs[0], name, type, baseUrl, apiKey, models, null, null);
        }
        return specs;
    }

    /// <summary>What's still missing before the spec can be saved (empty = ready).</summary>
    public static List<string> Problems(ExtractedModelSpec spec)
    {
        var problems = new List<string>();
        if (spec.Type is null) problems.Add("provider type (anthropic, openai, gemini, deepseek, ollama, azure or openai-compatible with a base URL)");
        if (spec.Type is "openai-compatible" && spec.BaseUrl is null) problems.Add("base URL");
        if (spec.Type is "azure" && spec.BaseUrl is null) problems.Add("Azure endpoint URL");
        if (spec.NeedsKey && spec.ApiKey is null && spec.ApiKeyEnv is null) problems.Add("API key");
        if (spec.Models.Count == 0) problems.Add("model id");
        return problems;
    }

    public static string SecretName(string provider) => Regex.Replace(provider.ToUpperInvariant(), "[^A-Z0-9]+", "_").Trim('_') + "_API_KEY";

    /// <summary>Writes the provider to <paramref name="settingsPath"/>. An existing entry with the same name is
    /// updated (models are merged); its other fields are kept unless the spec sets them.</summary>
    public static RegistrationResult Save(ExtractedModelSpec spec, string settingsPath, bool setDefault)
    {
        var problems = Problems(spec);
        if (problems.Count > 0) throw new InvalidOperationException("Missing: " + string.Join(", ", problems));
        var name = spec.Name ?? spec.Type!;

        var root = File.Exists(settingsPath)
            ? JsonNode.Parse(File.ReadAllText(settingsPath), documentOptions: DotCodeJson.DocumentOptions) as JsonObject ?? new JsonObject()
            : new JsonObject();
        var providers = root["providers"] as JsonObject;
        var existing = providers?[name] as JsonObject;
        var entry = existing ?? new JsonObject();
        entry["type"] = spec.Type;
        if (spec.BaseUrl is { } url) entry["baseUrl"] = url;
        if (spec.Profile is { } profile && spec.Type is "openai-compatible") entry["profile"] = profile;
        if (spec.Api is { } api) entry["api"] = api;
        if (spec.Headers.Count > 0)
        {
            var headers = entry["headers"] as JsonObject ?? new JsonObject();
            foreach (var (k, v) in spec.Headers) headers[k] = v;
            entry["headers"] = headers;
        }

        string? secretName = null;
        if (spec.ApiKey is { } key)
        {
            secretName = SecretName(name);
            ConfigValue.SetSecret(secretName, key);
            entry["apiKey"] = "${secret:" + secretName + "}";
        }
        else if (spec.ApiKeyEnv is { } env) entry["apiKey"] = "${env:" + env + "}";

        var models = (entry["models"] as JsonArray)?.Select(n => n?.GetValue<string>()).OfType<string>().ToList() ?? [];
        foreach (var m in spec.Models)
            if (!models.Contains(m, StringComparer.OrdinalIgnoreCase)) models.Add(m);
        var array = new JsonArray();
        foreach (var m in models) array.Add((JsonNode?)JsonValue.Create(m));
        entry["models"] = array;

        Directory.CreateDirectory(Path.GetDirectoryName(settingsPath)!);
        if (providers is null) root["providers"] = providers = new JsonObject();
        if (existing is null) providers[name] = entry;
        string? defaultModel = null;
        if (setDefault)
        {
            defaultModel = $"{name}:{spec.Models[0]}";
            root["model"] = defaultModel;
        }
        File.WriteAllText(settingsPath, root.ToJsonString(new System.Text.Json.JsonSerializerOptions { WriteIndented = true }));
        return new RegistrationResult(name, settingsPath, models, secretName, existing is not null, defaultModel);
    }

    /// <summary>Checks the provider answers: lists its models (or sends a 1-token request when it can't list).
    /// Returns (ok, message). The key is never included in the message.</summary>
    public static async Task<(bool Ok, string Message)> VerifyAsync(string name, ProviderConfig config, string model, CancellationToken ct)
    {
        var provider = ProviderFactory.Create(name, config);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(30));
        try
        {
            var request = new DotCode.Abstractions.ModelRequest
            {
                Model = model,
                Messages = [new DotCode.Abstractions.Message { Role = DotCode.Abstractions.Role.User, Content = [new DotCode.Abstractions.TextPart("Reply with: ok")] }],
                MaxOutputTokens = 64,
                PromptCaching = false,
            };
            var text = new StringBuilder();
            await foreach (var ev in provider.StreamAsync(request, cts.Token).ConfigureAwait(false))
                if (ev is DotCode.Abstractions.TextDelta d) text.Append(d.Text);
            return (true, $"{name}:{model} answered ({DotCode.Engine.Util.TextUtil.FirstLine(text.ToString().Trim(), 40)}).");
        }
        catch (DotCode.Abstractions.ModelProviderException ex) { return (false, $"{name}:{model} failed: {ex.Code}: {DotCode.Engine.Util.TextUtil.FirstLine(ex.Message, 200)}"); }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or InvalidOperationException or ArgumentException)
        {
            return (false, $"{name}:{model} failed: {DotCode.Engine.Util.TextUtil.FirstLine(ex.Message, 200)}");
        }
    }
}
