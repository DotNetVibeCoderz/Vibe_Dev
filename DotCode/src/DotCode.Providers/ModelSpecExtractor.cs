using System.Text.Json;
using System.Text.RegularExpressions;

namespace DotCode.Providers;

/// <summary>A provider/model definition pulled out of free-form text (a note, a curl command, an SDK snippet, a .env
/// file, JSON, a provider's docs page...).</summary>
public sealed class ExtractedModelSpec
{
    public string? Name { get; set; }
    public string? Type { get; set; }
    public string? Profile { get; set; }
    public string? BaseUrl { get; set; }
    public string? ApiKey { get; set; }
    /// <summary>Environment variable holding the key, when the text names one instead of the key itself.</summary>
    public string? ApiKeyEnv { get; set; }
    public string? Api { get; set; }
    public List<string> Models { get; } = [];
    /// <summary>Extra request headers (Anthropic workspace, OpenAI organization/project).</summary>
    public Dictionary<string, string> Headers { get; } = new(StringComparer.OrdinalIgnoreCase);
    public List<string> Notes { get; } = [];

    public bool NeedsKey => Type is not ("ollama" or "mock") && Profile is not ("lmstudio" or "ollama" or "llamacpp" or "vllm" or "sglang")
                            && !(BaseUrl is { } u && IsLocal(u));

    internal static bool IsLocal(string url) => Uri.TryCreate(url, UriKind.Absolute, out var uri) && (uri.IsLoopback || uri.Host.EndsWith(".local", StringComparison.OrdinalIgnoreCase));

    /// <summary>"sk-ab…wxyz" — never show a full key in output.</summary>
    public static string Mask(string? key) => key is null ? "(none)" : key.Length <= 10 ? new string('•', key.Length) : $"{key[..4]}…{key[^4..]}";

    public string Describe()
    {
        var lines = new List<string>
        {
            $"name:     {Name ?? "(none)"}",
            $"type:     {Type ?? "(unknown)"}{(Profile is { } p ? $" (profile {p})" : "")}",
            $"base URL: {BaseUrl ?? "(provider default)"}",
            $"API key:  {(ApiKey is not null ? Mask(ApiKey) : ApiKeyEnv is { } env ? "${env:" + env + "}" : NeedsKey ? "(missing)" : "(not needed)")}",
            $"models:   {(Models.Count > 0 ? string.Join(", ", Models) : "(none found)")}",
        };
        if (Api is { } api) lines.Add($"api:      {api}");
        foreach (var (k, v) in Headers) lines.Add($"header:   {k}: {v}");
        lines.AddRange(Notes.Select(n => "note: " + n));
        return string.Join('\n', lines);
    }
}

/// <summary>Heuristic extraction of provider type, base URL, API key and model ids from unstructured text.
/// Explicit labels win (JSON keys, <c>key=value</c>, SDK arguments, curl headers); then well-known key prefixes,
/// API hosts and model-family names fill the gaps.</summary>
public static partial class ModelSpecExtractor
{
    private static readonly (string Host, string Type, string? Profile, string Name)[] Hosts =
    [
        ("api.anthropic.com", "anthropic", null, "anthropic"),
        ("generativelanguage.googleapis.com", "gemini", null, "gemini"),
        ("openai.azure.com", "azure", null, "azure"),
        ("cognitiveservices.azure.com", "azure", null, "azure"),
        ("services.ai.azure.com", "azure", null, "azure"),
        ("api.openai.com", "openai", null, "openai"),
        ("api.deepseek.com", "deepseek", null, "deepseek"),
        ("openrouter.ai", "openai-compatible", "openrouter", "openrouter"),
        ("api.groq.com", "openai-compatible", "groq", "groq"),
        ("api.together.xyz", "openai-compatible", "together", "together"),
        ("api.together.ai", "openai-compatible", "together", "together"),
        ("api.fireworks.ai", "openai-compatible", "fireworks", "fireworks"),
        ("api.mistral.ai", "openai-compatible", "mistral", "mistral"),
        ("api.x.ai", "openai-compatible", null, "xai"),
        ("api.moonshot.ai", "openai-compatible", null, "moonshot"),
        ("api.moonshot.cn", "openai-compatible", null, "moonshot"),
        ("dashscope", "openai-compatible", null, "qwen"),
        ("open.bigmodel.cn", "openai-compatible", null, "zhipu"),
        ("api.z.ai", "openai-compatible", null, "zai"),
        ("integrate.api.nvidia.com", "openai-compatible", null, "nvidia"),
        ("api.cerebras.ai", "openai-compatible", null, "cerebras"),
        ("api.sambanova.ai", "openai-compatible", null, "sambanova"),
        ("api.perplexity.ai", "openai-compatible", null, "perplexity"),
        ("inference.ai.azure.com", "openai-compatible", null, "github-models"),
        ("models.inference.ai.azure.com", "openai-compatible", null, "github-models"),
        ("models.github.ai", "openai-compatible", null, "github-models"),
        ("router.huggingface.co", "openai-compatible", null, "huggingface"),
    ];

    // "Label: rest of line" (notes, YAML, .env) — the whole value, so comma-separated model lists survive.
    [GeneratedRegex(@"^\s*(?:export\s+|set\s+|\$env:)?(?<k>[A-Za-z][A-Za-z0-9_.\- ]{0,40}?)\s*[:=]\s*(?<v>\S.*?)\s*$", RegexOptions.Multiline)]
    private static partial Regex LineRx();

    [GeneratedRegex(@"https?://[^\s""'<>()\[\]{}`,]+", RegexOptions.IgnoreCase)]
    private static partial Regex UrlRx();

    // label = "value" / label: 'value' / label=value (SDK args, JSON, YAML, .env, PowerShell $env:X = "v")
    [GeneratedRegex(@"(?:^|[\s,{(;])(?:export\s+|set\s+|\$env:)?[""']?(?<k>[A-Za-z_][A-Za-z0-9_.\- ]{0,40}?)[""']?\s*(?::=|=>|[:=])\s*(?:""(?<v>[^""\r\n]*)""|'(?<v>[^'\r\n]*)'|(?<v>[^\s,;""'}{)\]]+))", RegexOptions.Multiline)]
    private static partial Regex PairRx();

    // -H "Authorization: Bearer X" / x-api-key: X / api-key: X
    [GeneratedRegex(@"(?<h>authorization|x-api-key|api-key|x-goog-api-key)\s*:\s*(?:bearer\s+)?(?<v>[A-Za-z0-9_\-.~+/=]{8,})", RegexOptions.IgnoreCase)]
    private static partial Regex HeaderRx();

    [GeneratedRegex(@"\b(?:sk-ant-[A-Za-z0-9_\-]{20,}|sk-or-v1-[A-Za-z0-9]{20,}|sk-proj-[A-Za-z0-9_\-]{20,}|sk-[A-Za-z0-9_\-]{20,}|AIza[0-9A-Za-z_\-]{30,}|gsk_[A-Za-z0-9]{20,}|xai-[A-Za-z0-9]{20,}|nvapi-[A-Za-z0-9_\-]{20,}|hf_[A-Za-z0-9]{20,}|fw_[A-Za-z0-9]{16,}|csk-[A-Za-z0-9]{20,}|pplx-[A-Za-z0-9]{20,}|ghp_[A-Za-z0-9]{30,}|github_pat_[A-Za-z0-9_]{30,})")]
    private static partial Regex KnownKeyRx();

    // "api key: abc...", "key nya abc...", "token = abc..." — a long opaque token right after a key-ish word.
    [GeneratedRegex(@"(?:api[\s_-]?key|apikey|key|token|secret|kunci)\w*\s*(?:nya|is|adalah|=|:|-)?\s*[""'`]?(?<v>[A-Za-z0-9_\-.]{24,})", RegexOptions.IgnoreCase)]
    private static partial Regex LooseKeyRx();

    [GeneratedRegex(@"(?:model(?:\s*id|_id|Id|name|_name|nya)?|deployment(?:\s*name)?|engine)\s*(?:is|adalah|=|:|-)?\s*[""'`]?(?<v>[A-Za-z0-9][A-Za-z0-9_.:/\-@]{1,100})", RegexOptions.IgnoreCase)]
    private static partial Regex LooseModelRx();

    [GeneratedRegex(@"(?<![\w/.-])(?<v>(?:(?:[a-z0-9-]+/)?(?:gpt-|o[134]-|o[134]\b|claude-|gemini-|gemma|llama|qwen|deepseek-|mistral|mixtral|codestral|devstral|magistral|glm-|kimi-|grok-|phi-|command-|nemotron|minimax|ernie|hunyuan|yi-|olmo|granite|smollm|sonar)[A-Za-z0-9_.:\-]*))", RegexOptions.IgnoreCase)]
    private static partial Regex FamilyRx();

    [GeneratedRegex(@"\$\{?(?:env:)?(?<n>[A-Z][A-Z0-9_]*(?:KEY|TOKEN|SECRET)[A-Z0-9_]*)\}?")]
    private static partial Regex EnvRefRx();

    private static readonly string[] EndpointSuffixes =
        ["/chat/completions", "/completions", "/responses", "/messages", "/models", "/embeddings", "/generatecontent", "/api/chat", "/api/generate", "/api/tags"];

    /// <summary>Every model provider described in <paramref name="text"/>: sections separated by blank lines are
    /// read separately (a heading line such as "DeepSeek" or "Azure OpenAI" hints the provider). Sections without a
    /// model id (other services' keys) and realtime/audio endpoints are left out.</summary>
    public static List<ExtractedModelSpec> ExtractAll(string text)
    {
        text = text.Replace("\r\n", "\n").Trim();
        var t = text.TrimStart();
        if (t.StartsWith('{') || t.StartsWith('[') || !Regex.IsMatch(text, @"\n[ \t]*\n")) return [Extract(text)];
        var specs = new List<ExtractedModelSpec>();
        foreach (var section in Regex.Split(text, @"\n[ \t]*\n+"))
        {
            if (section.Trim().Length == 0) continue;
            var first = section.Trim().Split('\n')[0].Trim().TrimStart('#').Trim();
            var heading = first.Length is > 0 and <= 40 && !Regex.IsMatch(first, @"[:=]|https?://") ? first : null;
            if (heading is not null && Regex.IsMatch(heading, @"\b(realtime|audio|tts|speech|whisper|embedding|image)\b", RegexOptions.IgnoreCase)) continue;
            var spec = Extract(section, heading);
            if (spec.Models.Count == 0 || spec.Type is null) continue;
            if (spec.Name is { } n && specs.Any(x => x.Name == n))
            {
                var i = 2;
                while (specs.Any(x => x.Name == $"{n}-{i}")) i++;
                spec.Name = $"{n}-{i}";
            }
            specs.Add(spec);
        }
        return specs.Count > 0 ? specs : [Extract(text)];
    }

    private static string? TypeFromHeading(string heading)
    {
        var h = Regex.Replace(heading.ToLowerInvariant(), @"[^a-z0-9]", "");
        return h switch
        {
            _ when h.Contains("azure", StringComparison.Ordinal) => "azure",
            _ when h.Contains("deepseek", StringComparison.Ordinal) => "deepseek",
            _ when h.Contains("anthropic", StringComparison.Ordinal) || h.Contains("claude", StringComparison.Ordinal) => "anthropic",
            _ when h.Contains("openrouter", StringComparison.Ordinal) => "openrouter",
            _ when h.Contains("vertex", StringComparison.Ordinal) => null,
            _ when h.Contains("gemini", StringComparison.Ordinal) || h.Contains("googleai", StringComparison.Ordinal) => "gemini",
            _ when h.Contains("ollama", StringComparison.Ordinal) => "ollama",
            _ when h.Contains("groq", StringComparison.Ordinal) => "groq",
            _ when h.Contains("lmstudio", StringComparison.Ordinal) => "lmstudio",
            _ when h.Contains("openai", StringComparison.Ordinal) => "openai",
            _ => null,
        };
    }

    public static ExtractedModelSpec Extract(string text, string? heading = null)
    {
        var spec = new ExtractedModelSpec();
        text = text.Replace("\r\n", "\n");
        string? explicitType = null, url = null;

        // 1. JSON documents (whole text or an embedded object).
        foreach (var json in JsonCandidates(text))
        {
            try
            {
                using var doc = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
                Walk(doc.RootElement, spec, ref explicitType, ref url, depth: 0);
            }
            catch (JsonException) { }
        }

        // 2. Labelled lines and pairs: notes, .env lines, YAML, SDK arguments.
        foreach (Match m in LineRx().Matches(text))
        {
            var v = m.Groups["v"].Value.Trim();
            if (v.Length >= 2 && (v[0] is '"' or '\'') && v[^1] == v[0]) v = v[1..^1];
            if (!v.StartsWith('{') && !v.StartsWith('[')) Assign(m.Groups["k"].Value.Trim(), v.TrimEnd(',', ';'), spec, ref explicitType, ref url);
        }
        foreach (Match m in PairRx().Matches(text))
            Assign(m.Groups["k"].Value.Trim(), m.Groups["v"].Value.Trim(), spec, ref explicitType, ref url);

        // 3. HTTP headers (curl -H, raw requests).
        foreach (Match m in HeaderRx().Matches(text))
        {
            var h = m.Groups["h"].Value.ToLowerInvariant();
            spec.ApiKey ??= m.Groups["v"].Value;
            if (h == "x-api-key") explicitType ??= "anthropic";
            if (h == "api-key") explicitType ??= "azure";
            if (h == "x-goog-api-key") explicitType ??= "gemini";
        }

        // 4. Keys with recognizable prefixes, then a long token right after "key"/"token".
        if (spec.ApiKey is null && KnownKeyRx().Match(text) is { Success: true } known) spec.ApiKey = known.Value;
        if (spec.ApiKey is null && spec.ApiKeyEnv is null)
            foreach (Match m in LooseKeyRx().Matches(text))
                if (LooksLikeSecret(m.Groups["v"].Value)) { spec.ApiKey = m.Groups["v"].Value; break; }
        if (spec.ApiKey is null && spec.ApiKeyEnv is null && EnvRefRx().Match(text) is { Success: true } envRef) spec.ApiKeyEnv = envRef.Groups["n"].Value;

        // 5. URLs: prefer ones that look like API endpoints over documentation links.
        var urls = UrlRx().Matches(text).Select(m => m.Value.TrimEnd('.', ':', ';')).Distinct().ToList();
        url ??= urls.OrderByDescending(ApiUrlScore).FirstOrDefault(u => ApiUrlScore(u) > 0);

        // 6. Model ids: labelled first, then names of known model families.
        if (spec.Models.Count == 0)
            foreach (Match m in LooseModelRx().Matches(text))
                AddModel(spec, m.Groups["v"].Value);
        if (spec.Models.Count == 0)
        {
            var textWithoutUrls = UrlRx().Replace(text, " ");
            foreach (Match m in FamilyRx().Matches(textWithoutUrls)) AddModel(spec, m.Groups["v"].Value);
        }

        // A heading names the service when the text itself doesn't say.
        if (heading is not null && TypeFromHeading(heading) is { } fromHeading)
        {
            // A generic "openai" from a key prefix loses to a heading like "Azure OpenAI".
            if (explicitType is null || explicitType == "openai" && fromHeading != "openai") explicitType = fromHeading;
        }
        if (url is not null && url.Contains("/realtime", StringComparison.OrdinalIgnoreCase)) spec.Notes.Add("Realtime (audio) endpoints are not chat models.");
        Infer(spec, explicitType, url);
        return spec;
    }

    private static IEnumerable<string> JsonCandidates(string text)
    {
        var t = text.Trim();
        if (t.StartsWith('{') || t.StartsWith('[')) yield return t;
        // Embedded objects: balanced braces starting at each top-level '{'.
        for (var i = 0; i < text.Length; i++)
        {
            if (text[i] != '{' || i == 0 && t == text) continue;
            var depth = 0;
            for (var j = i; j < text.Length; j++)
            {
                if (text[j] == '{') depth++;
                else if (text[j] == '}' && --depth == 0)
                {
                    if (j - i > 10) yield return text[i..(j + 1)];
                    i = j;
                    break;
                }
            }
        }
    }

    private static void Walk(JsonElement e, ExtractedModelSpec spec, ref string? type, ref string? url, int depth)
    {
        if (depth > 6) return;
        if (e.ValueKind == JsonValueKind.Object)
            foreach (var p in e.EnumerateObject())
            {
                if (p.Value.ValueKind == JsonValueKind.String) Assign(p.Name, p.Value.GetString()!, spec, ref type, ref url);
                else if (p.Value.ValueKind == JsonValueKind.Array && IsModelLabel(p.Name))
                {
                    foreach (var item in p.Value.EnumerateArray())
                        if (item.ValueKind == JsonValueKind.String) AddModel(spec, item.GetString()!);
                        else if (item.ValueKind == JsonValueKind.Object && item.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String) AddModel(spec, id.GetString()!);
                }
                else if (p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array)
                {
                    // {"providers": {"myname": {...}}} — the object's key is the provider name.
                    if (p.Value.ValueKind == JsonValueKind.Object && depth >= 1 && spec.Name is null && LooksLikeProviderObject(p.Value)) spec.Name = p.Name;
                    Walk(p.Value, spec, ref type, ref url, depth + 1);
                }
            }
        else if (e.ValueKind == JsonValueKind.Array)
            foreach (var item in e.EnumerateArray()) Walk(item, spec, ref type, ref url, depth + 1);
    }

    private static bool LooksLikeProviderObject(JsonElement o) =>
        o.EnumerateObject().Any(p => Normalize(p.Name) is "baseurl" or "apikey" or "apibase" or "endpoint" or "type");

    private static string Normalize(string label) => new([.. label.ToLowerInvariant().Where(char.IsLetterOrDigit)]);

    private static bool IsModelLabel(string label) => Normalize(label) is "model" or "models" or "modelid" or "modelname" or "modelids" or "deployment" or "deploymentname" or "engine";

    private static void Assign(string label, string value, ExtractedModelSpec spec, ref string? type, ref string? url)
    {
        if (value.Length == 0) return;
        var k = Normalize(label);
        if (k.Length == 0 || k.Length > 40) return;
        var envRef = EnvRefRx().Match(value);

        if (k.EndsWith("apikey", StringComparison.Ordinal) || k is "key" or "token" or "apitoken" or "accesstoken" or "authtoken" or "secret" or "secretkey" or "bearer" or "authorization")
        {
            if (envRef.Success && envRef.Index == 0) spec.ApiKeyEnv ??= envRef.Groups["n"].Value;
            else if (value.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase)) spec.ApiKey ??= value[7..].Trim();
            else if (value.Length >= 8 && !value.Contains(' ')) spec.ApiKey ??= value;
            // OPENAI_API_KEY=..., ANTHROPIC_API_KEY=... name the provider too.
            type ??= k switch
            {
                _ when k.StartsWith("anthropic", StringComparison.Ordinal) => "anthropic",
                _ when k.StartsWith("openrouter", StringComparison.Ordinal) => "openrouter",
                _ when k.StartsWith("deepseek", StringComparison.Ordinal) => "deepseek",
                _ when k.StartsWith("gemini", StringComparison.Ordinal) || k.StartsWith("google", StringComparison.Ordinal) => "gemini",
                _ when k.StartsWith("azure", StringComparison.Ordinal) => "azure",
                _ when k.StartsWith("groq", StringComparison.Ordinal) => "groq",
                _ when k.StartsWith("openai", StringComparison.Ordinal) => "openai",
                _ => null,
            };
        }
        else if (k is "baseurl" or "apibase" or "apiurl" or "url" or "endpoint" or "host" or "baseuri" or "apiendpoint" or "serverurl" or "apihost"
                 || k.EndsWith("baseurl", StringComparison.Ordinal) || k.EndsWith("endpoint", StringComparison.Ordinal) || k.EndsWith("apibase", StringComparison.Ordinal)
                 || k.EndsWith("host", StringComparison.Ordinal) && value.StartsWith("http", StringComparison.OrdinalIgnoreCase))
        {
            if (value.StartsWith("http", StringComparison.OrdinalIgnoreCase)) url ??= value;
        }
        else if (IsModelLabel(k) || k.EndsWith("model", StringComparison.Ordinal) && k.Length <= 16)
        {
            foreach (var part in value.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries)) AddModel(spec, part);
        }
        else if (k is "provider" or "type" or "providertype" or "vendor" or "platform" or "kind")
        {
            type ??= value.Trim().ToLowerInvariant();
        }
        else if (k is "name" or "providername" or "alias" or "id" && spec.Name is null && Regex.IsMatch(value, @"^[A-Za-z][A-Za-z0-9_\-]{0,30}$") && !FamilyRx().IsMatch(value))
        {
            spec.Name = value.ToLowerInvariant();
        }
        else if (k is "workspaceid" or "workspace" or "anthropicworkspaceid")
        {
            if (Regex.IsMatch(value, @"^[A-Za-z0-9_\-]{4,100}$")) spec.Headers.TryAdd("anthropic-workspace-id", value);
        }
        else if (k is "organization" or "organizationid" or "orgid" or "openaiorganization")
        {
            if (Regex.IsMatch(value, @"^org-[A-Za-z0-9]{6,}$")) spec.Headers.TryAdd("OpenAI-Organization", value);
        }
        else if (k is "projectid" or "openaiproject")
        {
            if (Regex.IsMatch(value, @"^proj_[A-Za-z0-9]{6,}$")) spec.Headers.TryAdd("OpenAI-Project", value);
        }
        else if (k is "api" or "apitype" or "apistyle" && value.ToLowerInvariant() is "chat" or "responses")
        {
            spec.Api = value.ToLowerInvariant();
        }
    }

    private static readonly HashSet<string> NotModels = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "ids", "name", "the", "is", "and", "or", "to", "for", "a", "an", "list", "models", "model", "string", "true", "false", "null", "none",
        "yang", "dan", "untuk", "nya", "ini", "itu", "adalah", "default", "auto", "json", "your-model", "model-name", "model_id", "modelid",
    };

    private static void AddModel(ExtractedModelSpec spec, string raw)
    {
        var v = raw.Trim().Trim('"', '\'', '`', '.', ',', ';', ')', '(');
        if (v.Length < 2 || v.Length > 100 || NotModels.Contains(v) || v.Contains("://", StringComparison.Ordinal) || v.StartsWith("$", StringComparison.Ordinal)) return;
        if (KnownKeyRx().IsMatch(v) || v.All(char.IsDigit)) return;
        if (!spec.Models.Contains(v, StringComparer.OrdinalIgnoreCase)) spec.Models.Add(v);
    }

    private static bool LooksLikeSecret(string v) =>
        v.Length >= 24 && v.Any(char.IsDigit) && v.Any(char.IsLetter) && !v.Contains("://", StringComparison.Ordinal) && !FamilyRx().IsMatch(v);

    private static int ApiUrlScore(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u)) return 0;
        var host = u.Host.ToLowerInvariant();
        var path = u.AbsolutePath.ToLowerInvariant();
        var score = 0;
        if (Hosts.Any(h => host.EndsWith(h.Host, StringComparison.Ordinal) || host.Contains(h.Host, StringComparison.Ordinal))) score += 5;
        if (host.StartsWith("api.", StringComparison.Ordinal) || host.Contains("inference", StringComparison.Ordinal)) score += 3;
        if (Regex.IsMatch(path, @"/v\d+(beta)?(/|$)") || path.Contains("/openai", StringComparison.Ordinal) || path.Contains("/api/", StringComparison.Ordinal)) score += 3;
        if (EndpointSuffixes.Any(s => path.EndsWith(s, StringComparison.Ordinal))) score += 2;
        if (u.IsLoopback || host.EndsWith(".local", StringComparison.Ordinal) || Regex.IsMatch(host, @"^\d+\.\d+\.\d+\.\d+$")) score += 4;
        if (host.StartsWith("docs.", StringComparison.Ordinal) || path.Contains("/docs", StringComparison.Ordinal) || host is "github.com" or "huggingface.co" or "www.youtube.com") score -= 6;
        if (host is "openrouter.ai" && !path.StartsWith("/api", StringComparison.Ordinal)) score -= 6;
        return score;
    }

    /// <summary>Strips endpoint paths so the URL is the base the provider adapters append to.</summary>
    public static string NormalizeBaseUrl(string url, string? type)
    {
        url = url.Trim().TrimEnd('/');
        var q = url.IndexOfAny(['?', '#']);
        if (q > 0) url = url[..q];
        var lower = url.ToLowerInvariant();
        // Gemini: .../v1beta/models/gemini-2.5-pro:generateContent → .../v1beta
        var modelsAt = lower.IndexOf("/models/", StringComparison.Ordinal);
        if (modelsAt > 0 && type is "gemini") return url[..modelsAt];
        foreach (var suffix in EndpointSuffixes)
            if (lower.EndsWith(suffix, StringComparison.Ordinal)) { url = url[..^suffix.Length]; lower = url.ToLowerInvariant(); break; }
        if (type is "anthropic" && lower.EndsWith("/v1", StringComparison.Ordinal)) url = url[..^3];
        if (type is "ollama" && lower.EndsWith("/v1", StringComparison.Ordinal)) url = url[..^3];
        // Azure resource URLs need the v1 OpenAI-compatible path.
        if (type is "azure" && !lower.Contains("/openai", StringComparison.Ordinal)) url += "/openai/v1";
        return url.TrimEnd('/');
    }

    private static void Infer(ExtractedModelSpec spec, string? explicitType, string? url)
    {
        // An explicit provider/type label: a known adapter type or an OpenAI-compatible profile name.
        if (explicitType is { } t)
        {
            t = t.Replace(" ", "-");
            if (t is "google" or "google-gemini" or "gemini-api") t = "gemini";
            if (t is "claude") t = "anthropic";
            if (t is "openai-compat" or "compatible" or "openai_compatible") t = "openai-compatible";
            if (ProviderFactory.KnownTypes.Contains(t)) spec.Type = t;
            else if (t is "openrouter" or "groq" or "together" or "fireworks" or "mistral" or "lmstudio" or "vllm" or "sglang" or "litellm" or "llamacpp")
            {
                spec.Type = "openai-compatible";
                spec.Profile = t;
                spec.Name ??= t;
            }
        }

        if (url is not null && Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            var host = uri.Host.ToLowerInvariant();
            var hit = Hosts.FirstOrDefault(h => host.EndsWith(h.Host, StringComparison.Ordinal) || host.Contains(h.Host, StringComparison.Ordinal));
            if (hit.Type is not null)
            {
                spec.Type ??= hit.Type;
                if (spec.Type == "openai-compatible") spec.Profile ??= hit.Profile;
                spec.Name ??= hit.Name;
            }
            else if (uri.IsLoopback || host.EndsWith(".local", StringComparison.Ordinal) || Regex.IsMatch(host, @"^\d+\.\d+\.\d+\.\d+$"))
            {
                (string type, string? profile, string name) local = uri.Port switch
                {
                    11434 => ("ollama", null, "ollama"),
                    1234 => ("openai-compatible", "lmstudio", "lmstudio"),
                    8080 => ("openai-compatible", "llamacpp", "llamacpp"),
                    4000 => ("openai-compatible", "litellm", "litellm"),
                    30000 => ("openai-compatible", "sglang", "sglang"),
                    _ => ("openai-compatible", "vllm", "local"),
                };
                spec.Type ??= local.type;
                if (spec.Type == "openai-compatible") spec.Profile ??= local.profile;
                spec.Name ??= local.name;
            }
            else
            {
                spec.Type ??= "openai-compatible";
                // api.example.com → "example"
                var labels = host.Split('.');
                spec.Name ??= labels.Length >= 2 ? labels[^2] : labels[0];
            }
        }

        // No URL: the key's prefix or the model family says which service it is.
        if (spec.Type is null && spec.ApiKey is { } key)
        {
            (string type, string? profile, string name, string? baseUrl)? byKey = key switch
            {
                _ when key.StartsWith("sk-ant-", StringComparison.Ordinal) => ("anthropic", null, "anthropic", null),
                _ when key.StartsWith("sk-or-", StringComparison.Ordinal) => ("openai-compatible", "openrouter", "openrouter", "https://openrouter.ai/api/v1"),
                _ when key.StartsWith("AIza", StringComparison.Ordinal) => ("gemini", null, "gemini", null),
                _ when key.StartsWith("gsk_", StringComparison.Ordinal) => ("openai-compatible", "groq", "groq", "https://api.groq.com/openai/v1"),
                _ when key.StartsWith("xai-", StringComparison.Ordinal) => ("openai-compatible", null, "xai", "https://api.x.ai/v1"),
                _ when key.StartsWith("nvapi-", StringComparison.Ordinal) => ("openai-compatible", null, "nvidia", "https://integrate.api.nvidia.com/v1"),
                _ when key.StartsWith("pplx-", StringComparison.Ordinal) => ("openai-compatible", null, "perplexity", "https://api.perplexity.ai"),
                _ when key.StartsWith("csk-", StringComparison.Ordinal) => ("openai-compatible", null, "cerebras", "https://api.cerebras.ai/v1"),
                _ when key.StartsWith("fw_", StringComparison.Ordinal) => ("openai-compatible", "fireworks", "fireworks", "https://api.fireworks.ai/inference/v1"),
                _ when key.StartsWith("hf_", StringComparison.Ordinal) => ("openai-compatible", null, "huggingface", "https://router.huggingface.co/v1"),
                _ when key.StartsWith("ghp_", StringComparison.Ordinal) || key.StartsWith("github_pat_", StringComparison.Ordinal) => ("openai-compatible", null, "github-models", "https://models.github.ai/inference"),
                _ when key.StartsWith("sk-", StringComparison.Ordinal) && spec.Models.Any(m => m.StartsWith("deepseek", StringComparison.OrdinalIgnoreCase)) => ("deepseek", null, "deepseek", null),
                _ when key.StartsWith("sk-", StringComparison.Ordinal) => ("openai", null, "openai", null),
                _ => null,
            };
            if (byKey is { } k)
            {
                spec.Type = k.type;
                spec.Profile ??= k.profile;
                spec.Name ??= k.name;
                url ??= k.baseUrl;
            }
        }
        if (spec.Type is null && spec.Models.FirstOrDefault() is { } model)
        {
            var m = model.ToLowerInvariant();
            spec.Type = m.StartsWith("claude", StringComparison.Ordinal) ? "anthropic"
                : m.StartsWith("gemini", StringComparison.Ordinal) ? "gemini"
                : m.StartsWith("deepseek", StringComparison.Ordinal) ? "deepseek"
                : m.StartsWith("gpt-", StringComparison.Ordinal) || Regex.IsMatch(m, @"^o[134]\b") ? "openai"
                : null;
            if (spec.Type is null) spec.Notes.Add("Could not tell which service this is; give a base URL or provider type.");
        }
        spec.Type ??= url is not null ? "openai-compatible" : null;
        if (spec.Type is "openai-compatible" && spec.Profile is null && spec.Name is "deepseek") spec.Profile = "deepseek";
        spec.Name ??= spec.Type is { } ty && ty != "openai-compatible" ? ty : null;
        if (url is not null) spec.BaseUrl = NormalizeBaseUrl(url, spec.Type);

        // Default endpoints don't need to be written out.
        if (spec.BaseUrl is { } b && (spec.Type, b.ToLowerInvariant()) is ("anthropic", "https://api.anthropic.com") or ("openai", "https://api.openai.com/v1")
            or ("gemini", "https://generativelanguage.googleapis.com/v1beta") or ("deepseek", "https://api.deepseek.com") or ("deepseek", "https://api.deepseek.com/v1"))
            spec.BaseUrl = null;
        if (spec.Type is "gemini" && spec.BaseUrl is { } g && g.EndsWith("googleapis.com", StringComparison.OrdinalIgnoreCase)) spec.BaseUrl = null;

        if (spec.NeedsKey && spec.ApiKey is null && spec.ApiKeyEnv is null) spec.Notes.Add("No API key found.");
        if (spec.Models.Count == 0) spec.Notes.Add("No model id found.");
        if (spec.Name is { } n) spec.Name = Regex.Replace(n.ToLowerInvariant(), "[^a-z0-9_-]+", "-").Trim('-') is { Length: > 0 } clean ? clean : null;
    }

    /// <summary>Reads text from an HTML page (tags, scripts and styles removed) for extraction.</summary>
    public static string HtmlToText(string html)
    {
        var s = Regex.Replace(html, @"<(script|style|noscript)[^>]*>.*?</\1>", " ", RegexOptions.Singleline | RegexOptions.IgnoreCase);
        s = Regex.Replace(s, @"<br\s*/?>|</(p|div|li|tr|h\d|pre)>", "\n", RegexOptions.IgnoreCase);
        s = Regex.Replace(s, "<[^>]+>", " ");
        s = System.Net.WebUtility.HtmlDecode(s);
        return Regex.Replace(s, @"[ \t]+", " ");
    }
}
