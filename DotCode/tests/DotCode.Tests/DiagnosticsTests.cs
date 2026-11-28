using DotCode.Engine.Agent;
using DotCode.Engine.Diagnostics;

namespace DotCode.Tests;

public sealed class DiagnosticsTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-diag-" + Guid.NewGuid().ToString("n")[..8]);

    public DiagnosticsTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        try { Directory.Delete(_dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private List<ConfigIssue> Check(string settings)
    {
        var runtime = AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:echo", SettingsJson = settings, NoMcp = true, PersistSession = false });
        try { return ConfigDiagnostics.Check(runtime); }
        finally { runtime.DisposeAsync().AsTask().GetAwaiter().GetResult(); }
    }

    [Fact]
    public void A_default_configuration_has_no_issues()
    {
        var issues = Check("{}");
        Assert.True(issues.Count == 0, string.Join("\n", issues));
    }

    [Fact]
    public void Sandbox_allowed_domains_that_do_nothing_are_reported()
    {
        var off = Check("""{"sandbox":{"allowedDomains":["github.com"]}}""");
        Assert.Contains(off, i => i.Area == "sandbox" && i.Message.Contains("disabled", StringComparison.Ordinal));
        var bad = Check("""{"sandbox":{"enabled":true,"allowedDomains":["https://github.com","api.*.com","*.npmjs.org"]}}""");
        Assert.Equal(2, bad.Count(i => i.Area == "sandbox" && i.Message.Contains("never matches", StringComparison.Ordinal)));
        Assert.Contains(Check("""{"sandbox":{"enabled":true,"network":"deny","allowedDomains":["a.com"]}}"""), i => i.Message.Contains("ignored", StringComparison.Ordinal));
    }

    [Fact]
    public void Rules_that_can_never_apply_are_reported()
    {
        var issues = Check("""
            {"permissions":{"allow":["Bsh(ls:*)","Bash(git:* --x)","Read()","mcp__github","Edit(src/**)"],"deny":["Edit(src/**)","Bash((("]}}
            """);
        Assert.Contains(issues, i => i.Message.Contains("\"Bsh(ls:*)\" names no known tool", StringComparison.Ordinal) && i.Message.Contains("\"Bash\"", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("':*' is a prefix wildcard only at the end", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("both allow and deny", StringComparison.Ordinal));
        Assert.DoesNotContain(issues, i => i.Message.Contains("mcp__github", StringComparison.Ordinal));
    }

    [Fact]
    public void Hooks_that_never_run_or_never_match_are_reported()
    {
        var issues = Check("""
            {"hooks":{
              "PreToolUSe":[{"hooks":[{"type":"command","command":"true"}]}],
              "PreToolUse":[{"matcher":"Bash|Wrtie","hooks":[{"type":"command","command":"true"}]},{"matcher":"Edit(","hooks":[{"type":"command","command":"true"}]}],
              "UserPromptSubmit":[{"matcher":"Bash","hooks":[{"type":"command","command":"true"}]}],
              "SessionStart":[{"matcher":"boot","hooks":[{"type":"http"}]}],
              "Stop":[{"hooks":[{"type":"mcp_tool","server":"nope","tool":"t"},{"type":"shell","command":"x"}]}]}}
            """);
        Assert.Contains(issues, i => i.Level == IssueLevel.Error && i.Message.Contains("unknown hook event \"PreToolUSe\"", StringComparison.Ordinal) && i.Message.Contains("PreToolUse", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("matcher \"Wrtie\" matches no tool", StringComparison.Ordinal) && i.Message.Contains("\"Write\"", StringComparison.Ordinal));
        Assert.DoesNotContain(issues, i => i.Message.Contains("matcher \"Bash\" matches no tool", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("not a valid regex", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("UserPromptSubmit: matcher \"Bash\" is ignored", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("matcher \"boot\" never matches", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("http hook without \"url\"", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("server \"nope\", which isn't configured", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Message.Contains("unknown type \"shell\"", StringComparison.Ordinal));
    }

    [Fact]
    public void Agents_and_skills_with_problems_are_reported()
    {
        Directory.CreateDirectory(Path.Combine(_dir, ".dotcode", "agents"));
        File.WriteAllText(Path.Combine(_dir, ".dotcode", "agents", "helper.md"), "---\nname: helper\ndescription: helps\ntools: Read, Grpe\nmodel: nosuch:model\n---\nYou help.");
        Directory.CreateDirectory(Path.Combine(_dir, ".dotcode", "skills", "quiet"));
        File.WriteAllText(Path.Combine(_dir, ".dotcode", "skills", "quiet", "SKILL.md"), "---\nname: quiet\n---\nDo it.");
        var issues = Check("{}");
        Assert.Contains(issues, i => i.Area == "agents" && i.Message.Contains("unknown tool \"Grpe\"", StringComparison.Ordinal) && i.Message.Contains("\"Grep\"", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == "agents" && i.Message.Contains("doesn't resolve", StringComparison.Ordinal));
        Assert.Contains(issues, i => i.Area == "skills" && i.Message.Contains("\"quiet\" has no description", StringComparison.Ordinal));
    }
}
