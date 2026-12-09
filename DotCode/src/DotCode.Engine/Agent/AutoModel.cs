using System.Globalization;
using System.Text.RegularExpressions;
using DotCode.Abstractions;
using DotCode.Engine.Configuration;
using DotCode.Providers;

namespace DotCode.Engine.Agent;

/// <summary>What a prompt needs from a model. <see cref="Complexity"/>: 1 simple, 2 normal, 3 hard.</summary>
public sealed record TaskNeeds(int Complexity, bool Coding, bool Vision, long MinContext, string Reason)
{
    public string Level => Complexity switch { 1 => "simple", 2 => "normal", _ => "hard" };
}

public sealed record AutoChoice(ModelProfile Profile, TaskNeeds Needs, int Required, string Reason)
{
    public string Reference => Profile.Qualified;
}

/// <summary>Reads a prompt and estimates how demanding it is: no model call, so classification costs no tokens.</summary>
public static partial class TaskAnalyzer
{
    // English and Indonesian cues. Hard: design/debug/multi-file work. Simple: lookups, renames, short answers.
    [GeneratedRegex(@"\b(architect\w*|design\w*|refactor\w*|debug\w*|investigat\w*|root[- ]cause|race condition|deadlock|concurren\w*|optimi[sz]\w*|performance|security|vulnerab\w*|migrat\w*|implement\w*|algorithm\w*|prove|proof|rewrite|end[- ]to[- ]end|from scratch|whole (?:project|codebase|repo)|across (?:the )?(?:codebase|files)|rancang\w*|arsitektur|refaktor\w*|selidik\w*|telusur\w*|optimasi|implementasi\w*|migrasi|keamanan|bangun\w*|buatkan aplikasi|seluruh (?:proyek|kode))\b", RegexOptions.IgnoreCase)]
    private static partial Regex HardRx();

    [GeneratedRegex(@"^\s*(hi|hello|hey|thanks|thank you|halo|hai|terima kasih|makasih|ok|oke|yes|no|ya|tidak)\b|\b(typo|rename|ganti nama|format\w*|translate|terjemah\w*|summari[sz]e|ringkas\w*|what is|what's|apa itu|apa arti|explain briefly|jelaskan singkat|list (?:the )?files|daftar file|commit message|pesan commit|spell\w*|version of)\b", RegexOptions.IgnoreCase)]
    private static partial Regex SimpleRx();

    [GeneratedRegex(@"\b(code|kode|function|fungsi|class|kelas|method|bug|error|exception|stack ?trace|test\w*|compile\w*|build|api|endpoint|script|query|sql|regex|\w+\.(?:cs|ts|tsx|js|py|go|rs|java|kt|cpp|c|h|rb|php|swift|sql|json|ya?ml))\b", RegexOptions.IgnoreCase)]
    private static partial Regex CodingRx();

    [GeneratedRegex(@"(?m)^\s*(?:\d+[.)]|[-*•])\s+\S")]
    private static partial Regex ListItemRx();

    public static TaskNeeds Analyze(string prompt, bool hasImages = false, long contextTokens = 0, bool planMode = false)
    {
        var reasons = new List<string>();
        var score = 0;
        var hard = HardRx().Matches(prompt).Select(m => m.Value.ToLowerInvariant()).Distinct().ToList();
        if (hard.Count > 0) { score += hard.Count >= 2 ? 2 : 1; reasons.Add(string.Join("/", hard.Take(3))); }
        var simple = SimpleRx().IsMatch(prompt);
        if (simple && hard.Count == 0) { score -= 2; reasons.Add("simple request"); }
        var coding = CodingRx().IsMatch(prompt);
        if (prompt.Length > 1500) { score++; reasons.Add("long prompt"); }
        else if (prompt.Length < 60 && hard.Count == 0 && !coding) score--;
        if (prompt.Contains("```", StringComparison.Ordinal) || Regex.IsMatch(prompt, @"\bat \S+\(.*\)|Traceback|Exception:")) { score++; reasons.Add("code/trace"); }
        if (ListItemRx().Matches(prompt).Count >= 3) { score++; reasons.Add("multi-step"); }
        if (planMode) { score += 2; reasons.Add("plan mode"); }
        // Long conversations carry more state to reason over.
        if (contextTokens > 60_000) { score++; reasons.Add("large context"); }

        var complexity = score <= -1 ? 1 : score <= 1 ? 2 : 3;
        // Room for the conversation plus the reply; at least 32k so agent tool loops fit.
        var minContext = Math.Max(32_000, (long)(contextTokens * 1.3) + 8_000);
        if (hasImages) reasons.Add("image");
        return new TaskNeeds(complexity, coding, hasImages, minContext, reasons.Count > 0 ? string.Join(", ", reasons) : "default");
    }
}

/// <summary>The "auto" model: picks, per prompt, the cheapest candidate whose capability score meets what the task
/// needs (vision, context size, difficulty). Scores come from <see cref="ModelProfiles"/> (settings → built-in
/// catalog → public model data from the internet → estimate from price).</summary>
public sealed class AutoModelRouter
{
    public const string Reference = "auto";

    private readonly ModelRouter _router;
    private readonly Settings _settings;
    private readonly string _cachePath;
    private readonly Lock _gate = new();
    private List<ModelProfile>? _candidates;
    private InternetModelData? _internet;
    private bool _internetLoaded;
    private Task? _refresh;

    public AutoModelRouter(ModelRouter router, Settings settings, string cachePath)
    {
        _router = router;
        _settings = settings;
        _cachePath = cachePath;
    }

    public static bool IsAuto(string? reference) => reference is not null && reference.Trim().Equals(Reference, StringComparison.OrdinalIgnoreCase);

    public string Strategy => _settings.AutoModel?.Strategy?.ToLowerInvariant() ?? "balanced";

    public InternetModelData? Internet
    {
        get
        {
            lock (_gate)
            {
                if (!_internetLoaded) { _internet = InternetModelData.Load(_cachePath); _internetLoaded = true; }
                return _internet;
            }
        }
    }

    /// <summary>Candidate model references: <c>autoModel.candidates</c>, else role models plus every configured
    /// provider's declared models (or its usual lineup).</summary>
    public IReadOnlyList<string> CandidateReferences()
    {
        var refs = new List<string>();
        if (_settings.AutoModel?.Candidates is { Count: > 0 } explicitList)
            refs.AddRange(explicitList);
        else
        {
            if (_settings.Model is { Length: > 0 } m && !IsAuto(m)) refs.Add(m);
            if (_settings.Models is { } roles) refs.AddRange(roles.Values.Where(v => v is { Length: > 0 } && !IsAuto(v) && !ModelRouter.Roles.Contains(v)));
            foreach (var (name, cfg) in _router.Providers)
            {
                if (cfg.Models is { Count: > 0 } declared) { refs.AddRange(declared.Select(d => $"{name}:{d}")); continue; }
                if (name.Equals("mock", StringComparison.OrdinalIgnoreCase)) continue;
                refs.AddRange(DefaultLineup(cfg.Type ?? name).Select(d => $"{name}:{d}"));
            }
            if (refs.Count == 0) refs.Add("mock:echo");
        }
        return [.. refs.Where(r => !IsAuto(r)).Distinct(StringComparer.OrdinalIgnoreCase)];
    }

    private static string[] DefaultLineup(string type) => type.ToLowerInvariant() switch
    {
        "anthropic" => ["claude-opus-4-5", "claude-sonnet-4-5", "claude-haiku-4-5"],
        "openai" => ["gpt-5", "gpt-5-mini", "gpt-5-nano"],
        "gemini" or "vertex-gemini" => ["gemini-2.5-pro", "gemini-2.5-flash", "gemini-2.5-flash-lite"],
        "deepseek" => ["deepseek-chat", "deepseek-reasoner"],
        "ollama" => ["qwen3-coder"],
        "azure" => ["gpt-5-mini"],
        _ => [],
    };

    public IReadOnlyList<ModelProfile> Candidates()
    {
        lock (_gate)
        {
            if (_candidates is not null) return _candidates;
        }
        var internet = Internet;
        var list = new List<ModelProfile>();
        foreach (var reference in CandidateReferences())
        {
            var (provider, model) = Split(reference);
            if (provider is null || !_router.Providers.TryGetValue(provider, out var cfg)) continue;
            list.Add(ModelProfiles.Build(provider, model, cfg, internet));
        }
        lock (_gate) return _candidates = list;
    }

    private (string? Provider, string Model) Split(string reference)
    {
        var colon = reference.IndexOf(':');
        if (colon > 0 && _router.Providers.ContainsKey(reference[..colon])) return (reference[..colon], reference[(colon + 1)..]);
        try
        {
            var resolved = _router.Resolve(reference);
            return (resolved.ProviderName, resolved.Model);
        }
        catch (InvalidOperationException) { return (null, reference); }
    }

    /// <summary>Models whose scores are guesses (not in settings, the catalog or cached internet data).</summary>
    public IReadOnlyList<ModelProfile> UnknownCandidates() => [.. Candidates().Where(p => p.Source == "estimate" && !p.Provider.Equals("mock", StringComparison.OrdinalIgnoreCase))];

    /// <summary>Starts a background download of public model data when some candidate is unknown and the cache is
    /// missing or stale (at most once per process).</summary>
    public void RefreshProfilesInBackground()
    {
        if (_settings.AutoModel?.FetchProfiles == false) return;
        lock (_gate) if (_refresh is not null) return;
        var internet = Internet;
        if (internet is { IsStale: false } || UnknownCandidates().Count == 0) return;
        lock (_gate)
            _refresh ??= Task.Run(async () =>
            {
                try { await RefreshProfilesAsync(CancellationToken.None).ConfigureAwait(false); }
                catch (Exception ex) when (ex is HttpRequestException or IOException or TaskCanceledException) { }
            });
    }

    /// <summary>Downloads public model data now and rebuilds the candidate profiles.</summary>
    public async Task<InternetModelData> RefreshProfilesAsync(CancellationToken ct)
    {
        var data = await InternetModelData.FetchAsync(_cachePath, ct).ConfigureAwait(false);
        lock (_gate)
        {
            _internet = data;
            _internetLoaded = true;
            _candidates = null;
        }
        return data;
    }

    public void Invalidate() { lock (_gate) _candidates = null; }

    private int RequiredScore(int complexity)
    {
        var required = complexity switch { 1 => 4, 2 => 6, _ => 8 };
        return Strategy switch { "quality" => required + 1, "economy" => required - 1, _ => required };
    }

    /// <summary>Chooses a model for <paramref name="needs"/>. <paramref name="current"/> (provider:model) is kept
    /// when it qualifies and isn't far above what's needed, so a conversation doesn't hop models (and caches).</summary>
    public AutoChoice? Choose(TaskNeeds needs, string? current = null)
    {
        var candidates = Candidates();
        if (candidates.Count == 0) return null;
        var required = RequiredScore(needs.Complexity);
        int ScoreOf(ModelProfile p) => needs.Coding ? (p.Intelligence + 2 * p.Coding + 1) / 3 : p.Intelligence;

        var eligible = candidates.Where(p => (!needs.Vision || p.Caps.Vision) && p.Caps.ContextWindow >= needs.MinContext).ToList();
        var note = "";
        if (eligible.Count == 0)
        {
            eligible = [.. candidates.Where(p => !needs.Vision || p.Caps.Vision)];
            if (eligible.Count == 0) eligible = [.. candidates];
            note = needs.Vision && !candidates.Any(p => p.Caps.Vision) ? "; no candidate supports images" : "; no candidate has enough context";
            // Largest context first when the conversation doesn't fit anywhere.
            if (!needs.Vision || eligible.Any(p => p.Caps.Vision)) eligible = [.. eligible.OrderByDescending(p => p.Caps.ContextWindow).Take(Math.Max(1, eligible.Count / 2))];
        }

        var good = eligible.Where(p => ScoreOf(p) >= required).ToList();
        ModelProfile pick;
        string why;
        if (_settings.AutoModel?.Sticky != false && current is not null
            && good.FirstOrDefault(p => p.Qualified.Equals(current, StringComparison.OrdinalIgnoreCase)) is { } stay
            && ScoreOf(stay) <= required + 2)
        {
            pick = stay;
            why = "kept";
        }
        else if (good.Count > 0)
        {
            pick = good.OrderBy(p => p.BlendedPrice).ThenByDescending(p => p.Speed).ThenByDescending(ScoreOf).First();
            why = "cheapest that fits";
        }
        else
        {
            pick = eligible.OrderByDescending(ScoreOf).ThenBy(p => p.BlendedPrice).First();
            why = "strongest available";
        }

        var reason = string.Create(CultureInfo.InvariantCulture,
            $"{needs.Level}{(needs.Coding ? " coding" : "")} task ({needs.Reason}) → {pick.Qualified} [{why}; score {ScoreOf(pick)}/{required} needed; ${pick.BlendedPrice:0.###}/Mtok]{note}");
        return new AutoChoice(pick, needs, required, reason);
    }

    public AutoChoice? ChooseFor(string prompt, bool hasImages = false, long contextTokens = 0, bool planMode = false, string? current = null) =>
        Choose(TaskAnalyzer.Analyze(prompt, hasImages, contextTokens, planMode), current);

    /// <summary>The model a new "auto" session starts on (before its first prompt): a normal-difficulty pick.</summary>
    public string InitialReference() =>
        Choose(new TaskNeeds(2, true, false, 32_000, "start"))?.Reference
        ?? throw new InvalidOperationException("The \"auto\" model has no candidates. Configure a provider or set autoModel.candidates.");
}
