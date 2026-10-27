# Marbots

**Marbots** (Marvelous Bots) is a multi-agent collaboration platform on .NET 10. You give goals to **Boss Man**, who
plans the work and hands it to a team of AI coworkers. Each has its own persona, memory, skills, MCP tools and
permission boundaries.

| Package | What it is |
|---|---|
| `Marbots.Sdk` | Typed .NET client for the Marbots REST + SSE API (bots, threads, tasks, approvals, skills, hosts, tenancy, push) |
| `Marbots.Abstractions` | Shared contracts and the source-generated JSON context |
| `Marbots.Cli` | The `marbots` command line (`dotnet tool install -g Marbots.Cli`) |

```csharp
using var mb = new MarbotsClient(new Uri("http://localhost:5170"));
var thread = await mb.Threads.CreateAsync("boss-man");
var reply = await mb.Threads.SendAsync(thread.Id, "Plan a product launch", wait: true);
```

Install the server, docs and other SDKs (Python, TypeScript, Go, Java, Rust):
https://github.com/DotNetVibeCoderz/Vibe_Dev/tree/main/Marbots

*Created by Gravicode Studios, led by Kang Fadhil.*
