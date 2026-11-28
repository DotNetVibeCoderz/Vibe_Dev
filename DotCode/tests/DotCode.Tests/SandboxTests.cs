using System.Diagnostics;
using System.Text.Json;
using DotCode.Abstractions;
using DotCode.Engine.Agent;
using DotCode.Engine.Permissions;
using DotCode.Engine.Sandbox;

namespace DotCode.Tests;

public sealed class SandboxTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "dc-sbx-" + Guid.NewGuid().ToString("n")[..8]);

    public SandboxTests()
    {
        Directory.CreateDirectory(_dir);
        Environment.SetEnvironmentVariable("DOTCODE_CONFIG_DIR", Path.Combine(_dir, ".cfg"));
    }

    public void Dispose()
    {
        ShellSandbox.OverrideKind = null;
        try { Directory.Delete(_dir, true); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    private AgentRuntime Runtime(string sandboxJson, string script = """{"responses":[]}""", bool bypass = false)
    {
        var scriptPath = Path.Combine(_dir, "script.json");
        File.WriteAllText(scriptPath, script);
        var settings = $$$"""{"providers":{"mock":{"type":"mock","script":{{{JsonSerializer.Serialize(scriptPath, TestJson.Default.String)}}}}},"autoCompact":false,"sandbox":{{{sandboxJson}}}}""";
        return AgentRuntime.Create(new RuntimeOptions { Cwd = _dir, Model = "mock:scripted", SettingsJson = settings, NoMcp = true, PersistSession = false, DangerouslySkipPermissions = bypass });
    }

    private static JsonElement Cmd(string command, bool disable = false) =>
        DotCodeJson.Parse(disable ? $$"""{"command":{{JsonSerializer.Serialize(command, TestJson.Default.String)}},"dangerously_disable_sandbox":true}""" : $$"""{"command":{{JsonSerializer.Serialize(command, TestJson.Default.String)}}}""");

    [Fact]
    public void Bubblewrap_arguments_confine_writes_and_hide_credentials()
    {
        var writable = Path.Combine(_dir, "work");
        var hidden = Path.Combine(_dir, "secrets");
        Directory.CreateDirectory(writable);
        Directory.CreateDirectory(hidden);
        var args = ShellSandbox.BubblewrapArgs(new SandboxPolicy([writable, Path.Combine(_dir, "missing")], [hidden], DenyNetwork: true, null, null), writable);
        Assert.Equal(["--ro-bind", "/", "/"], args.Take(3));
        var joined = string.Join(' ', args);
        Assert.Contains($"--bind {writable} {writable}", joined);
        Assert.DoesNotContain("missing", joined);                 // only existing paths are bound
        Assert.Contains($"--tmpfs {hidden}", joined);
        Assert.True(args.IndexOf("--tmpfs") > args.IndexOf("--bind")); // masks win over binds
        Assert.Contains("--unshare-net", args);
        Assert.Equal(["--chdir", writable], args.TakeLast(2));
    }

    [Fact]
    public void Seatbelt_profile_denies_writes_outside_writable_paths()
    {
        var profile = ShellSandbox.SeatbeltProfile(new SandboxPolicy(["/Users/dev/app", "/tmp"], ["/Users/dev/.ssh"], DenyNetwork: true, null, null));
        Assert.StartsWith("(version 1)\n(allow default)\n(deny file-write*)", profile);
        Assert.Contains("(subpath \"/Users/dev/app\")", profile);
        Assert.Contains("(subpath \"/private/tmp\")", profile);
        Assert.Contains("(deny file-read* file-write*\n  (subpath \"/Users/dev/.ssh\")", profile);
        Assert.Contains("(deny network-outbound (remote ip))", profile);
        Assert.DoesNotContain("network", ShellSandbox.SeatbeltProfile(new SandboxPolicy(["/a"], [], false, null, null)));
    }

    [Fact]
    public async Task Sandboxed_shell_commands_are_auto_allowed_only_with_file_system_isolation()
    {
        await using var runtime = Runtime("""{"enabled":true,"excludedCommands":["docker"]}""");
        var session = runtime.CreateSession(persist: false);
        var shell = session.FindTool("Bash") ?? session.FindTool("PowerShell")!;
        PermissionCheck Check(JsonElement input) => session.Permissions.Evaluate(shell, input, PermissionMode.Default, session);

        ShellSandbox.OverrideKind = SandboxKind.Bubblewrap;
        var allowed = Check(Cmd("npm install && npm test"));
        Assert.Equal(PermissionBehavior.Allow, allowed.Behavior);
        Assert.Equal(PermissionEngine.SandboxedReason, allowed.Reason);
        Assert.Equal(PermissionBehavior.Ask, Check(Cmd("npm install", disable: true)).Behavior);   // escape hatch asks
        Assert.Equal(PermissionBehavior.Ask, Check(Cmd("docker build .")).Behavior);             // excluded command
        Assert.Contains("DotCode sandbox", ShellSandbox.FailureHint(ShellSandbox.Plan(session, "touch /etc/x", false), "touch: cannot touch '/etc/x': Read-only file system", true));

        session.Permissions.AddSessionRule("Bash(rm:*)", PermissionBehavior.Deny);
        session.Permissions.AddSessionRule("PowerShell(rm:*)", PermissionBehavior.Deny);
        Assert.Equal(PermissionBehavior.Deny, Check(Cmd("rm -rf build")).Behavior);               // deny rules still win

        ShellSandbox.OverrideKind = SandboxKind.JobObject;                                         // no FS isolation → normal prompts
        Assert.Equal(PermissionBehavior.Ask, Check(Cmd("npm install")).Behavior);
        ShellSandbox.OverrideKind = SandboxKind.None;
        Assert.False(ShellSandbox.Plan(session, "npm install", false).Active);
    }

    [Theory]
    [InlineData("github.com", "github.com", true)]
    [InlineData("github.com", "GitHub.com.", true)]
    [InlineData("github.com", "api.github.com", false)]
    [InlineData("*.github.com", "api.github.com", true)]
    [InlineData("*.github.com", "github.com", false)]
    [InlineData("*.github.com", "evilgithub.com", false)]
    [InlineData("*", "anything.example", true)]
    public void Allowed_domain_patterns(string pattern, string host, bool expected) =>
        Assert.Equal(expected, NetworkProxy.Matches([pattern], host));

    [Fact]
    public async Task Allowlist_proxy_forwards_allowed_hosts_and_refuses_the_rest()
    {
        // A tiny origin server on localhost.
        var origin = new System.Net.Sockets.TcpListener(System.Net.IPAddress.Loopback, 0);
        origin.Start();
        var originPort = ((System.Net.IPEndPoint)origin.LocalEndpoint).Port;
        var serve = Task.Run(async () =>
        {
            for (var i = 0; i < 2; i++)
            {
                using var c = await origin.AcceptTcpClientAsync();
                var s = c.GetStream();
                var buf = new byte[4096];
                var n = await s.ReadAsync(buf);
                var path = System.Text.Encoding.ASCII.GetString(buf, 0, n).Split(' ')[1];
                var body = "hello " + path;
                await s.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {body.Length}\r\nConnection: close\r\n\r\n{body}"));
            }
        });

        var proxy = NetworkProxy.For(["localhost", $"*.blocked-{Guid.NewGuid():n}.test"]);
        using var http = new HttpClient(new HttpClientHandler { Proxy = new System.Net.WebProxy(proxy.Url) { BypassProxyOnLocal = false }, UseProxy = true });

        Assert.Equal("hello /ok?x=1", await http.GetStringAsync($"http://localhost:{originPort}/ok?x=1"));

        var mark = proxy.DeniedCount;
        var denied = await http.GetAsync("http://not-allowed.example/");
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, denied.StatusCode);
        Assert.Contains("not in sandbox.allowedDomains", await denied.Content.ReadAsStringAsync());
        Assert.Equal(["not-allowed.example"], proxy.DeniedSince(mark));

        // CONNECT (what HTTPS clients send) is checked the same way, before any connection is made.
        using var raw = new System.Net.Sockets.TcpClient();
        await raw.ConnectAsync(System.Net.IPAddress.Loopback, proxy.Port);
        var rs = raw.GetStream();
        await rs.WriteAsync("CONNECT secret.example:443 HTTP/1.1\r\nHost: secret.example:443\r\n\r\n"u8.ToArray());
        var reply = new byte[512];
        var got = await rs.ReadAsync(reply);
        Assert.StartsWith("HTTP/1.1 403", System.Text.Encoding.ASCII.GetString(reply, 0, got));

        using var raw2 = new System.Net.Sockets.TcpClient();
        await raw2.ConnectAsync(System.Net.IPAddress.Loopback, proxy.Port);
        var rs2 = raw2.GetStream();
        await rs2.WriteAsync(System.Text.Encoding.ASCII.GetBytes($"CONNECT localhost:{originPort} HTTP/1.1\r\n\r\nGET /tunnel HTTP/1.1\r\nHost: x\r\n\r\n"));
        var all = new MemoryStream();
        var b = new byte[1024];
        int k;
        while ((k = await rs2.ReadAsync(b)) > 0) all.Write(b, 0, k);
        var text = System.Text.Encoding.ASCII.GetString(all.ToArray());
        Assert.StartsWith("HTTP/1.1 200 Connection established", text);
        Assert.EndsWith("hello /tunnel", text);
        await serve.WaitAsync(TimeSpan.FromSeconds(10));
        origin.Stop();
    }

    [Fact]
    public async Task Allowed_domains_route_sandboxed_shells_through_the_proxy()
    {
        await using var runtime = Runtime("""{"enabled":true,"allowedDomains":["registry.npmjs.org","*.github.com"]}""");
        var session = runtime.CreateSession(persist: false);
        ShellSandbox.OverrideKind = SandboxKind.JobObject;
        var plan = ShellSandbox.Plan(session, "npm install", false);
        Assert.True(plan.Policy!.FiltersDomains);
        var psi = new ProcessStartInfo("sh");
        plan.Apply(psi);
        var proxy = NetworkProxy.For(["registry.npmjs.org", "*.github.com"]);
        Assert.Equal(proxy.Url, psi.Environment["HTTPS_PROXY"]);
        Assert.Equal(proxy.Url, psi.Environment["http_proxy"]);
        Assert.Contains("localhost", psi.Environment["NO_PROXY"]);
        Assert.Contains("sandbox.allowedDomains", plan.Describe());

        // macOS: direct connections are blocked so only the proxy (on localhost) is reachable.
        Assert.Contains("(deny network-outbound (remote ip))", ShellSandbox.SeatbeltProfile(plan.Policy));

        // "network": "deny" wins over an allowlist.
        await using var denyRuntime = Runtime("""{"enabled":true,"network":"deny","allowedDomains":["github.com"]}""");
        var denyPlan = ShellSandbox.Plan(denyRuntime.CreateSession(persist: false), "curl x", false);
        var psi2 = new ProcessStartInfo("sh");
        denyPlan.Apply(psi2);
        Assert.False(denyPlan.Policy!.FiltersDomains);
        Assert.False(psi2.Environment.ContainsKey("HTTPS_PROXY") && psi2.Environment["HTTPS_PROXY"] == proxy.Url);
    }

    [Fact]
    public async Task Escape_hatch_can_be_disabled_by_policy()
    {
        await using var runtime = Runtime("""{"enabled":true,"allowUnsandboxedCommands":false}""");
        var session = runtime.CreateSession(persist: false);
        var shell = session.FindTool("Bash") ?? session.FindTool("PowerShell")!;
        Assert.Contains("disabled by policy", shell.Validate(Cmd("npm install", disable: true), session));
        Assert.Null(shell.Validate(Cmd("npm install"), session));
    }

    [Fact]
    public void Windows_job_object_contains_and_kills_the_process_tree()
    {
        if (!OperatingSystem.IsWindows()) return;
        var psi = new ProcessStartInfo("cmd.exe", "/c ping -n 30 127.0.0.1 > nul") { UseShellExecute = false, CreateNoWindow = true };
        using var process = Process.Start(psi)!;
        var job = JobObject.Attach(process, new SandboxPolicy([], [], false, 512L * 1024 * 1024, 16));
        Assert.NotNull(job);
        Assert.True(JobObject.IsInJob(process));
        job!.Dispose();                                   // closing the job kills everything in it
        Assert.True(process.WaitForExit(5000));
    }

    [Fact]
    public async Task Os_sandbox_blocks_writes_outside_the_working_directory()
    {
        // Runs where bubblewrap (Linux) or sandbox-exec (macOS) works. CI sets DOTCODE_REQUIRE_SANDBOX on its Linux and
        // macOS jobs so the test cannot silently skip there.
        if (!ShellSandbox.IsolatesFileSystem(ShellSandbox.Available))
        {
            Assert.False(Environment.GetEnvironmentVariable("DOTCODE_REQUIRE_SANDBOX") == "1", $"an OS sandbox is required but not usable ({ShellSandbox.Available})");
            return;
        }
        var outside = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), $"dotcode-escape-{Guid.NewGuid():n}.txt");
        await using var runtime = Runtime("""{"enabled":true}""", $$$"""
            {"responses":[
              {"toolCalls":[{"name":"Bash","input":{"command":"echo inside > inside.txt; echo outside > {{{outside}}}"}}]},
              {"text":"done"}
            ]}
            """);
        var session = runtime.CreateSession(persist: false);
        await session.RunTurnAsync("write files");
        var result = session.Messages.SelectMany(m => m.ToolResults).Single().TextContent;
        Assert.True(File.Exists(Path.Combine(_dir, "inside.txt")), result);
        Assert.False(File.Exists(outside), result);
        Assert.True(result.Contains("Read-only file system") || result.Contains("Operation not permitted"), result);
        Assert.Contains("DotCode sandbox", result);
    }
}
