using System.Globalization;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Providers.Http;

namespace DotCode.Providers;

/// <summary>What the "auto" model knows about a candidate: capability scores (1–10) plus the model's limits and
/// prices. <see cref="Source"/> says where the scores came from: settings, the built-in catalog, internet data
/// (models.dev / OpenRouter, cached) or an estimate from price and reasoning support.</summary>
public sealed record ModelProfile
{
    public required string Provider { get; init; }
    public required string Model { get; init; }
    public string Qualified => $"{Provider}:{Model}";
    public int Intelligence { get; init; }
    public int Coding { get; init; }
    public int Speed { get; init; }
    public required ModelCapabilities Caps { get; init; }
    /// <summary>settings | catalog | internet | estimate</summary>
    public string Source { get; init; } = "estimate";
    /// <summary>Blended USD per million tokens, weighted 3:1 input:output (agent turns are input-heavy).</summary>
    public decimal BlendedPrice => (Caps.InputPricePerMTok * 3 + Caps.OutputPricePerMTok) / 4;
}

/// <summary>Builds <see cref="ModelProfile"/>s from settings overrides, the built-in score table and cached internet
/// data. Internet data fills models the catalog doesn't know (context window, prices, vision, reasoning).</summary>
public static class ModelProfiles
{
    private sealed record Score(string[] AllOf, int Intelligence, int Coding, int Speed);

    // Most specific first; every fragment must occur in the lower-cased model id (after any "vendor/" prefix).
    private static readonly Score[] Scores =
    [
        new(["claude", "opus"], 10, 10, 4),
        new(["claude", "sonnet"], 9, 9, 6),
        new(["claude", "fable"], 9, 9, 6),
        new(["claude", "haiku"], 7, 7, 9),
        new(["claude"], 8, 8, 6),
        new(["gpt-5", "nano"], 5, 5, 9),
        new(["gpt-5", "mini"], 7, 7, 8),
        new(["gpt-5", "codex"], 9, 10, 5),
        new(["gpt-5"], 9, 9, 5),
        new(["gpt-4.1", "nano"], 4, 4, 10),
        new(["gpt-4.1", "mini"], 6, 6, 9),
        new(["gpt-4.1"], 7, 7, 7),
        new(["gpt-4o", "mini"], 5, 5, 9),
        new(["gpt-4o"], 7, 6, 7),
        new(["gpt-oss"], 6, 6, 7),
        new(["o4-mini"], 8, 8, 6),
        new(["o3", "mini"], 7, 7, 6),
        new(["o3"], 9, 8, 4),
        new(["gemini", "flash-lite"], 5, 5, 10),
        new(["gemini", "flash"], 7, 7, 9),
        new(["gemini", "pro"], 9, 8, 5),
        new(["gemini"], 7, 7, 7),
        new(["gemma"], 4, 4, 8),
        new(["deepseek", "reasoner"], 8, 8, 4),
        new(["deepseek", "r1"], 8, 8, 4),
        new(["deepseek"], 7, 8, 6),
        new(["qwen", "coder"], 6, 7, 6),
        new(["qwen"], 5, 5, 6),
        new(["kimi"], 8, 8, 6),
        new(["glm"], 7, 8, 6),
        new(["grok"], 8, 8, 6),
        new(["codestral"], 5, 7, 8),
        new(["devstral"], 6, 7, 7),
        new(["mistral", "large"], 7, 7, 6),
        new(["mistral"], 5, 5, 7),
        new(["llama"], 5, 4, 6),
        new(["phi"], 4, 4, 8),
    ];

    private static string Bare(string modelId)
    {
        var id = modelId.ToLowerInvariant();
        var slash = id.LastIndexOf('/');
        return slash >= 0 ? id[(slash + 1)..] : id;
    }

    public static bool InCatalog(string modelId)
    {
        var id = Bare(modelId);
        return Scores.Any(s => s.AllOf.All(f => id.Contains(f, StringComparison.Ordinal)));
    }

    /// <summary>Profile for <paramref name="modelId"/> on provider <paramref name="provider"/>.</summary>
    public static ModelProfile Build(string provider, string modelId, ProviderConfig? config, InternetModelData? internet = null)
    {
        var id = Bare(modelId);
        var caps = ModelCatalog.Lookup(modelId, config);
        var known = Scores.FirstOrDefault(s => s.AllOf.All(f => id.Contains(f, StringComparison.Ordinal)));
        var source = known is null ? "estimate" : "catalog";

        // Internet data replaces generic defaults for models the built-in catalog doesn't describe.
        if (!ModelCatalog.IsKnown(modelId) && internet?.Find(modelId) is { } net)
        {
            caps = caps with
            {
                ContextWindow = net.Context > 0 ? net.Context : caps.ContextWindow,
                MaxOutputTokens = net.MaxOutput > 0 ? net.MaxOutput : caps.MaxOutputTokens,
                Vision = net.Vision ?? caps.Vision,
                Tools = net.ToolCall ?? caps.Tools,
                Reasoning = net.Reasoning == true && caps.Reasoning == ReasoningSupport.None ? ReasoningSupport.Effort : caps.Reasoning,
                InputPricePerMTok = config?.Type is "ollama" ? 0 : net.InputPrice ?? caps.InputPricePerMTok,
                OutputPricePerMTok = config?.Type is "ollama" ? 0 : net.OutputPrice ?? caps.OutputPricePerMTok,
                CacheReadPricePerMTok = config?.Type is "ollama" ? 0 : net.CacheReadPrice ?? caps.CacheReadPricePerMTok,
            };
            if (known is null) source = "internet";
        }

        var (intel, coding, speed) = known is { } k ? (k.Intelligence, k.Coding, k.Speed) : Estimate(caps);
        // Local models run on the user's hardware: slower and usually smaller than their cloud namesakes.
        if (config?.Type is "ollama" && known is not null) speed = Math.Min(speed, 5);

        if (config?.ModelOverrides is { } overrides && (overrides.TryGetValue(modelId, out var o) || overrides.TryGetValue("*", out o)))
        {
            if (o.Intelligence is { } i) { intel = Clamp(i); source = "settings"; }
            if (o.Coding is { } c) { coding = Clamp(c); source = "settings"; }
            if (o.Speed is { } sp) { speed = Clamp(sp); source = "settings"; }
            if (o.Intelligence is not null && o.Coding is null) coding = intel;
        }
        return new ModelProfile { Provider = provider, Model = modelId, Intelligence = intel, Coding = coding, Speed = speed, Caps = caps, Source = source };
    }

    /// <summary>Scores from price and reasoning support: across vendors, output price tracks model size/quality.</summary>
    internal static (int Intelligence, int Coding, int Speed) Estimate(ModelCapabilities caps)
    {
        var output = (double)caps.OutputPricePerMTok;
        var intel = output <= 0 ? 4 : (int)Math.Round(3 + 1.5 * Math.Log2(output + 1));
        if (caps.Reasoning != ReasoningSupport.None) intel++;
        var speed = output <= 0 ? 5 : (int)Math.Round(10 - 1.3 * Math.Log2(output + 1));
        return (Clamp(intel), Clamp(intel), Clamp(speed));
    }

    private static int Clamp(int v) => Math.Clamp(v, 1, 10);

    public static string Describe(ModelProfile p) => string.Create(CultureInfo.InvariantCulture,
        $"{p.Qualified}: intelligence {p.Intelligence}, coding {p.Coding}, speed {p.Speed}, context {p.Caps.ContextWindow / 1000}k{(p.Caps.Vision ? ", vision" : "")}{(p.Caps.Reasoning != ReasoningSupport.None ? ", reasoning" : "")}, ${p.Caps.InputPricePerMTok:0.###}/${p.Caps.OutputPricePerMTok:0.###} per Mtok [{p.Source}]");
}

/// <summary>One model's public metadata.</summary>
public sealed record InternetModelInfo(int Context, int MaxOutput, decimal? InputPrice, decimal? OutputPrice, decimal? CacheReadPrice, bool? Reasoning, bool? ToolCall, bool? Vision);

/// <summary>Model metadata from public catalogs (models.dev, falling back to OpenRouter's model list), cached on disk.
/// Used to fill in capabilities for models DotCode's built-in catalog doesn't know.</summary>
public sealed class InternetModelData
{
    public const string ModelsDevUrl = "https://models.dev/api.json";
    public const string OpenRouterUrl = "https://openrouter.ai/api/v1/models";
    public static readonly TimeSpan MaxAge = TimeSpan.FromDays(7);

    private readonly Dictionary<string, InternetModelInfo> _models;
    public DateTimeOffset FetchedAt { get; }
    public string Source { get; }
    public int Count => _models.Count;

    private InternetModelData(Dictionary<string, InternetModelInfo> models, DateTimeOffset fetchedAt, string source)
    {
        _models = models;
        FetchedAt = fetchedAt;
        Source = source;
    }

    public bool IsStale => DateTimeOffset.UtcNow - FetchedAt > MaxAge;

    /// <summary>Exact id first, then the id without a vendor prefix or date/version suffix.</summary>
    public InternetModelInfo? Find(string modelId)
    {
        var id = modelId.ToLowerInvariant();
        if (_models.TryGetValue(id, out var hit)) return hit;
        var slash = id.LastIndexOf('/');
        if (slash >= 0 && _models.TryGetValue(id[(slash + 1)..], out hit)) return hit;
        var colon = id.IndexOf(':');   // ollama tags ("qwen3:8b") → "qwen3-8b" / "qwen3"
        if (colon > 0 && (_models.TryGetValue(id.Replace(':', '-'), out hit) || _models.TryGetValue(id[..colon], out hit))) return hit;
        var dated = System.Text.RegularExpressions.Regex.Replace(id, @"-(\d{8}|\d{4}-\d{2}-\d{2}|latest)$", "");
        return dated != id && _models.TryGetValue(dated, out hit) ? hit : null;
    }

    public static InternetModelData? Load(string cachePath)
    {
        try
        {
            if (!File.Exists(cachePath)) return null;
            using var doc = JsonDocument.Parse(File.ReadAllText(cachePath));
            var root = doc.RootElement;
            var models = new Dictionary<string, InternetModelInfo>(StringComparer.OrdinalIgnoreCase);
            if (root.TryGetProperty("models", out var m) && m.ValueKind == JsonValueKind.Object)
                foreach (var p in m.EnumerateObject())
                {
                    var e = p.Value;
                    models[p.Name] = new InternetModelInfo(Int(e, "context"), Int(e, "maxOutput"), Dec(e, "input"), Dec(e, "output"), Dec(e, "cacheRead"),
                        Bool(e, "reasoning"), Bool(e, "toolCall"), Bool(e, "vision"));
                }
            var fetched = root.TryGetProperty("fetchedAt", out var f) && f.TryGetDateTimeOffset(out var at) ? at : DateTimeOffset.MinValue;
            return new InternetModelData(models, fetched, root.TryGetProperty("source", out var s) ? s.GetString() ?? "" : "");
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>Downloads model metadata and writes the cache. Throws on network failure.</summary>
    public static async Task<InternetModelData> FetchAsync(string cachePath, CancellationToken ct)
    {
        var models = new Dictionary<string, InternetModelInfo>(StringComparer.OrdinalIgnoreCase);
        var sources = new List<string>();
        Exception? last = null;
        try
        {
            ParseModelsDev(await GetAsync(ModelsDevUrl, ct).ConfigureAwait(false), models);
            sources.Add("models.dev");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested) { last = ex; }
        try
        {
            var before = models.Count;
            ParseOpenRouter(await GetAsync(OpenRouterUrl, ct).ConfigureAwait(false), models);
            if (models.Count > before || sources.Count == 0) sources.Add("openrouter");
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or TaskCanceledException && !ct.IsCancellationRequested) { last ??= ex; }
        if (models.Count == 0) throw new HttpRequestException($"Could not download model metadata: {last?.Message}", last);

        var data = new InternetModelData(models, DateTimeOffset.UtcNow, string.Join("+", sources));
        data.Save(cachePath);
        return data;
    }

    private static async Task<string> GetAsync(string url, CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(20));
        using var resp = await ProviderHttp.GetClient().GetAsync(url, cts.Token).ConfigureAwait(false);
        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(cts.Token).ConfigureAwait(false);
    }

    /// <summary>models.dev: <c>{provider: {models: {id: {reasoning, tool_call, modalities:{input:[]}, cost:{input,output,cache_read}, limit:{context,output}}}}}</c>.</summary>
    internal static void ParseModelsDev(string json, Dictionary<string, InternetModelInfo> into)
    {
        using var doc = JsonDocument.Parse(json);
        foreach (var provider in doc.RootElement.EnumerateObject())
        {
            if (provider.Value.ValueKind != JsonValueKind.Object || !provider.Value.TryGetProperty("models", out var models) || models.ValueKind != JsonValueKind.Object) continue;
            foreach (var m in models.EnumerateObject())
            {
                var e = m.Value;
                if (e.ValueKind != JsonValueKind.Object) continue;
                var limit = e.TryGetProperty("limit", out var l) ? l : default;
                var cost = e.TryGetProperty("cost", out var c) ? c : default;
                bool? vision = e.TryGetProperty("modalities", out var mod) && mod.TryGetProperty("input", out var inputs) && inputs.ValueKind == JsonValueKind.Array
                    ? inputs.EnumerateArray().Any(x => x.GetString() == "image")
                    : e.TryGetProperty("attachment", out var att) && att.ValueKind is JsonValueKind.True or JsonValueKind.False ? att.GetBoolean() : null;
                var info = new InternetModelInfo(Int(limit, "context"), Int(limit, "output"), Dec(cost, "input"), Dec(cost, "output"), Dec(cost, "cache_read"),
                    Bool(e, "reasoning"), Bool(e, "tool_call"), vision);
                var key = m.Name.ToLowerInvariant();
                // The first-party listing usually comes under the vendor's own provider; keep the most complete entry.
                if (!into.TryGetValue(key, out var existing) || existing.InputPrice is null && info.InputPrice is not null) into[key] = info;
                var slash = key.LastIndexOf('/');
                if (slash >= 0) into.TryAdd(key[(slash + 1)..], info);
            }
        }
    }

    /// <summary>OpenRouter: <c>{data:[{id:"vendor/model", context_length, pricing:{prompt,completion,input_cache_read}, architecture:{input_modalities:[]}, supported_parameters:[], top_provider:{max_completion_tokens}}]}</c> (prices per token).</summary>
    internal static void ParseOpenRouter(string json, Dictionary<string, InternetModelInfo> into)
    {
        using var doc = JsonDocument.Parse(json);
        if (!doc.RootElement.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Array) return;
        foreach (var e in data.EnumerateArray())
        {
            if (!e.TryGetProperty("id", out var idEl) || idEl.GetString() is not { } id) continue;
            var pricing = e.TryGetProperty("pricing", out var p) ? p : default;
            decimal? PerM(string name) => StrDec(pricing, name) is { } v ? v * 1_000_000m : null;
            var parameters = e.TryGetProperty("supported_parameters", out var sp) && sp.ValueKind == JsonValueKind.Array ? sp.EnumerateArray().Select(x => x.GetString()).ToHashSet() : [];
            bool? vision = e.TryGetProperty("architecture", out var arch) && arch.TryGetProperty("input_modalities", out var im) && im.ValueKind == JsonValueKind.Array
                ? im.EnumerateArray().Any(x => x.GetString() == "image") : null;
            var maxOut = e.TryGetProperty("top_provider", out var tp) ? Int(tp, "max_completion_tokens") : 0;
            var info = new InternetModelInfo(Int(e, "context_length"), maxOut, PerM("prompt"), PerM("completion"), PerM("input_cache_read"),
                parameters.Count > 0 ? parameters.Contains("reasoning") || parameters.Contains("include_reasoning") : null,
                parameters.Count > 0 ? parameters.Contains("tools") : null, vision);
            var key = id.ToLowerInvariant();
            into.TryAdd(key, info);
            var slash = key.LastIndexOf('/');
            if (slash >= 0) into.TryAdd(key[(slash + 1)..], info);
        }
    }

    private void Save(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        using var stream = File.Create(path);
        using var w = new Utf8JsonWriter(stream);
        w.WriteStartObject();
        w.WriteString("fetchedAt", FetchedAt);
        w.WriteString("source", Source);
        w.WriteStartObject("models");
        foreach (var (id, m) in _models)
        {
            w.WriteStartObject(id);
            if (m.Context > 0) w.WriteNumber("context", m.Context);
            if (m.MaxOutput > 0) w.WriteNumber("maxOutput", m.MaxOutput);
            if (m.InputPrice is { } i) w.WriteNumber("input", i);
            if (m.OutputPrice is { } o) w.WriteNumber("output", o);
            if (m.CacheReadPrice is { } cr) w.WriteNumber("cacheRead", cr);
            if (m.Reasoning is { } r) w.WriteBoolean("reasoning", r);
            if (m.ToolCall is { } t) w.WriteBoolean("toolCall", t);
            if (m.Vision is { } v) w.WriteBoolean("vision", v);
            w.WriteEndObject();
        }
        w.WriteEndObject();
        w.WriteEndObject();
    }

    private static int Int(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt64(out var n) ? (int)Math.Min(n, int.MaxValue) : 0;

    private static decimal? Dec(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d : null;

    private static decimal? StrDec(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v)
            ? v.ValueKind == JsonValueKind.Number && v.TryGetDecimal(out var d) ? d
            : v.ValueKind == JsonValueKind.String && decimal.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var s) && s >= 0 ? s : null
            : null;

    private static bool? Bool(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
}
