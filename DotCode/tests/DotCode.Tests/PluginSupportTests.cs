using DotCode.Engine;
using DotCode.Engine.Agent;
using DotCode.Engine.Extensibility;

namespace DotCode.Tests;

public sealed class PluginSupportTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-plug-" + Guid.NewGuid().ToString("n")[..8]);

    public PluginSupportTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private string MakePlugin(string name, string manifestExtra = "", Action<string>? files = null)
    {
        var root = Path.Combine(_dir, "src", name);
        Directory.CreateDirectory(Path.Combine(root, ".claude-plugin"));
        File.WriteAllText(Path.Combine(root, ".claude-plugin", "plugin.json"), $$$"""{"name":"{{{name}}}","version":"1.0.0","description":"test plugin"{{{manifestExtra}}}}""");
        files?.Invoke(root);
        return root;
    }

    [Theory]
    [InlineData("0.7.2", ">=0.7.0", true)]
    [InlineData("0.6.9", ">=0.7.0", false)]
    [InlineData("0.7.5", "^0.7.0", true)]
    [InlineData("0.8.0", "^0.7.0", false)]
    [InlineData("1.4.0", "^1.2", true)]
    [InlineData("2.0.0", "^1.2", false)]
    [InlineData("1.2.9", "~1.2.3", true)]
    [InlineData("1.3.0", "~1.2.3", false)]
    [InlineData("0.7.3", "0.7.x", true)]
    [InlineData("0.8.0", ">=0.6 <0.8", false)]
    [InlineData("0.5.0", "<0.6 || >=1.0", true)]
    [InlineData("3.1.4", "*", true)]
    [InlineData("0.7.0-beta.1", ">=0.7.0", true)]
    public void Version_ranges_follow_npm_semantics(string version, string range, bool expected) =>
        Assert.Equal(expected, VersionRange.Satisfies(version, range));

    [Fact]
    public void Invalid_ranges_are_rejected()
    {
        Assert.False(VersionRange.IsValid(">=banana"));
        Assert.False(VersionRange.IsValid(""));
        Assert.True(VersionRange.IsValid(">=0.6.0 <1"));
    }

    [Fact]
    public void Install_checks_engines_and_dependencies()
    {
        var tooNew = MakePlugin("future", ""","engines":{"dotcode":">=99.0.0"}""");
        var ex = Assert.Throws<InvalidOperationException>(() => PluginManager.Install(tooNew, _dir));
        Assert.Contains(">=99.0.0", ex.Message, StringComparison.Ordinal);
        Assert.Equal("future", PluginManager.Install(tooNew, _dir, force: true).Name);

        var needsBase = MakePlugin("addon", ""","dependencies":["base"],"optionalDependencies":["extras"]""");
        Assert.Contains("depends on base", Assert.Throws<InvalidOperationException>(() => PluginManager.Install(needsBase, _dir)).Message, StringComparison.Ordinal);
        PluginManager.Install(MakePlugin("base"), _dir);
        var notes = new List<string>();
        PluginManager.Install(needsBase, _dir, notes: notes);
        Assert.Contains(notes, n => n.Contains("extras is not installed", StringComparison.Ordinal));
    }

    [Fact]
    public void User_config_is_required_before_load_and_substituted()
    {
        var root = MakePlugin("weather", ""","userConfig":{"API_KEY":{"type":"string","required":true,"sensitive":true,"description":"key"},"UNITS":{"type":"string","default":"metric","description":"units"}}""", r =>
        {
            Directory.CreateDirectory(Path.Combine(r, "hooks"));
            File.WriteAllText(Path.Combine(r, "hooks", "hooks.json"), """{"hooks":{"Stop":[{"hooks":[{"type":"command","command":"echo ${user_config.API_KEY} ${user_config.UNITS}"}]}]}}""");
        });
        var notes = new List<string>();
        PluginManager.Install(root, _dir, notes: notes);
        Assert.Contains(notes, n => n.Contains("dotcode plugin configure weather", StringComparison.Ordinal));

        var unconfigured = ExtensionRegistry.Load(_dir, new Engine.Configuration.Settings());
        Assert.Contains(unconfigured.Errors, e => e.Contains("needs configuration (API_KEY)", StringComparison.Ordinal));
        Assert.Empty(unconfigured.PluginHooks);

        PluginConfig.Save("weather", new Dictionary<string, string> { ["API_KEY"] = "k\"1" });
        var loaded = ExtensionRegistry.Load(_dir, new Engine.Configuration.Settings());
        Assert.Empty(loaded.Errors);
        Assert.Equal("echo k\"1 metric", loaded.PluginHooks["Stop"][0].Hooks[0].Command);
    }

    [Fact]
    public void Validate_reports_broken_plugins_and_strict_fails_on_warnings()
    {
        var root = MakePlugin("Bad_Name", ""","engines":{"dotcode":"nope"},"dependencies":["a b"],"colour":"red","userConfig":{"k":{"type":"color"}}""", r =>
        {
            Directory.CreateDirectory(Path.Combine(r, "hooks"));
            File.WriteAllText(Path.Combine(r, "hooks", "hooks.json"), """{"hooks":{"Stopp":[{"hooks":[{"type":"command","command":"${CLAUDE_PLUGIN_ROOT}/scripts/missing.sh ${user_config.TOKEN}"}]}]}}""");
            Directory.CreateDirectory(Path.Combine(r, "agents"));
            File.WriteAllText(Path.Combine(r, "agents", "a.md"), "---\nname: a\n---\nhi");
        });
        var issues = PluginValidator.Validate(root, strict: false);
        Assert.Contains(issues, i => i.Error && i.Message.Contains("\"nope\" is not a valid version range", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Error && i.Message.Contains("unknown event \"Stopp\"", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Error && i.Message.Contains("\"a b\" is not a plugin name", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Error && i.Message.Contains("unknown type \"color\"", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Error && i.Message.Contains("user_config.TOKEN} is used but not declared", StringComparison.Ordinal));
        Assert.Contains(issues, i => !i.Error && i.Message.Contains("scripts/missing.sh", StringComparison.Ordinal));
        Assert.Contains(issues, i => !i.Error && i.Message.Contains("kebab-case", StringComparison.Ordinal));
        Assert.Contains(issues, i => !i.Error && i.Message.Contains("agents/a.md: no description", StringComparison.Ordinal));
        Assert.DoesNotContain(issues, i => i.Message.Contains("colour", StringComparison.Ordinal));

        var strict = PluginValidator.Validate(root, strict: true);
        Assert.Contains(strict, i => i.Error && i.Message.Contains("unknown field \"colour\"", StringComparison.Ordinal));
        Assert.Contains(strict, i => i.Error && i.Message.Contains("kebab-case", StringComparison.Ordinal));

        Assert.Empty(PluginValidator.Validate(MakePlugin("good"), strict: true));
    }
}
