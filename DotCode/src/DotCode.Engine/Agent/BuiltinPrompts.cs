using System.Text;

namespace DotCode.Engine.Agent;

/// <summary>Built-in prompt commands (<c>/init</c>, <c>/review</c>, <c>/security-review</c>, <c>/code-review</c>),
/// expanded by <see cref="CommandExpander"/> so every surface (TUI, <c>-p</c>, SDKs) has them. A custom command or
/// skill with the same name takes precedence.</summary>
public static class BuiltinPrompts
{
    public static readonly IReadOnlyList<(string Name, string Description)> All =
    [
        ("init", "Initialize a new DOTCODE.md file with codebase documentation"),
        ("review", "Review the current code changes"),
        ("security-review", "Complete a security review of the pending changes"),
        ("code-review", "Find and verify bugs in a diff: /code-review [low|medium|high] [PR#|branch|path] [--fix] [--comment]"),
    ];

    public static bool Has(string name) => All.Any(c => c.Name == name);

    public static string? Render(string name, string args) => name switch
    {
        "init" => Init,
        "review" => $"Review the current code changes in this repository. Run `git status` and `git diff` (and `git diff --staged`){(args.Length > 0 ? $" focusing on: {args}" : "")}. Report correctness bugs, risky changes, missing tests and simplifications, most severe first, with file:line references. Be concise; do not modify files.",
        "security-review" => "Perform a security review of the pending changes on the current branch (use git diff against the main branch and read the affected code). Look for injection, auth/authz flaws, secrets in code, unsafe deserialization, path traversal, SSRF, insecure crypto and dependency risks. For each finding give severity, file:line, exploit scenario and fix. Do not modify files.",
        "code-review" => CodeReview(CodeReviewOptions.Parse(args)),
        _ => null,
    };

    /// <summary>Parsed <c>/code-review</c> arguments.</summary>
    public sealed record CodeReviewOptions(string Level, string? Target, bool Fix, bool Comment)
    {
        public static CodeReviewOptions Parse(string args)
        {
            var level = "medium";
            string? target = null;
            bool fix = false, comment = false;
            foreach (var token in args.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (token is "low" or "medium" or "high") level = token;
                else if (token == "--fix") fix = true;
                else if (token == "--comment") comment = true;
                else target = target is null ? token : target + " " + token;
            }
            return new CodeReviewOptions(level, target, fix, comment);
        }

        public bool TargetIsPullRequest => Target is { } t && (t.TrimStart('#').All(char.IsDigit) || t.Contains("/pull/", StringComparison.Ordinal));
    }

    private static string CodeReview(CodeReviewOptions o)
    {
        var sb = new StringBuilder();
        sb.Append("Run a code review that finds real defects and verifies each one before reporting it.\n\n");
        sb.Append("## 1. Get the diff\n");
        if (o.Target is null)
            sb.Append("Review the local changes: `git diff HEAD` (staged and unstaged) plus untracked files from `git status --porcelain`. If there are none, review the current branch against its base: `git diff $(git merge-base HEAD origin/HEAD 2>/dev/null || git merge-base HEAD main)...HEAD`.\n");
        else if (o.TargetIsPullRequest)
            sb.Append($"Review pull request {o.Target}: `gh pr view {o.Target.TrimStart('#')}` for the description and `gh pr diff {o.Target.TrimStart('#')}` for the diff. Read the changed files at the PR's head when you need context.\n");
        else
            sb.Append($"Review `{o.Target}`: if it is a branch, `git diff $(git merge-base HEAD {o.Target})...{o.Target}`; if it is a path, the changes under it (`git diff HEAD -- {o.Target}`), or the files themselves when nothing changed.\n");
        sb.Append("Also read the project's instruction files (DOTCODE.md, CLAUDE.md, AGENTS.md) that apply to the changed paths: breaking a rule written there counts as a finding.\n\n");

        sb.Append("## 2. Find candidates\n");
        if (o.Level == "low")
            sb.Append("Read the diff and the code around each change yourself. Keep only issues you are confident about.\n\n");
        else
            sb.Append($"""
                Launch {(o.Level == "high" ? "four" : "two")} read-only subagents in parallel (Agent tool, subagent_type "Explore", all in one response), each with the diff location and one angle:
                - correctness: logic errors, wrong conditions, off-by-one, null/empty cases, error handling, concurrency, resource leaks
                - contracts: broken callers, changed behaviour other code relies on, instruction-file rules
                {(o.Level == "high" ? "- tests and edge cases: inputs the change mishandles, missing or wrong tests\n- security and data: injection, path handling, secrets, unsafe defaults\n" : "")}Each subagent returns candidate findings as: file:line, what is wrong, the concrete input or state that triggers it, and what happens.


                """);

        sb.Append("""
            ## 3. Verify
            For every candidate, read the actual code (and callers if needed) and decide: CONFIRMED (you can state the failing scenario and it follows from the code), PLAUSIBLE (likely but depends on something you couldn't check) or REJECTED (drop it). Don't report style preferences, speculation, or pre-existing issues the diff didn't touch unless they are severe.

            ## 4. Report
            List the surviving findings, most severe first. For each: severity (important · pre-existing · nit), verdict, `file:line`, one-sentence defect, and the failure scenario (concrete inputs/state → wrong output or crash). End with one line saying what you checked. If nothing survived, say so plainly — an empty review is a valid result.

            """);
        if (o.Fix)
            sb.Append("## 5. Fix\nAfter the report, fix the CONFIRMED findings in the working tree with minimal changes, run the relevant build/tests, and report what you changed and the test result. Leave PLAUSIBLE ones for the user.\n");
        else
            sb.Append("Do not modify files.\n");
        if (o.Comment)
            sb.Append(o.TargetIsPullRequest
                ? $"\nThen post each finding as an inline review comment on the PR with `gh api repos/{{owner}}/{{repo}}/pulls/{o.Target!.TrimStart('#')}/comments` (body, commit_id from `gh pr view --json headRefOid`, path, line, side RIGHT). Ask before posting if you are unsure the user wants that.\n"
                : "\n(--comment only applies to a pull request target; report in the conversation instead.)\n");
        return sb.ToString();
    }

    public const string Init = """
        Please analyze this codebase and create a DOTCODE.md file, which will be given to future instances of DotCode to operate in this repository.

        What to add:
        1. Commands that will be commonly used, such as how to build, lint, and run tests, including how to run a single test.
        2. High-level code architecture and structure so that future instances can be productive more quickly. Focus on the "big picture" architecture that requires reading multiple files to understand.

        Usage notes:
        - If there's already a DOTCODE.md (or CLAUDE.md / AGENTS.md), suggest improvements to it instead.
        - Do not repeat yourself and do not include obvious instructions or generic development practices.
        - Avoid listing every component or file structure that can be easily discovered.
        - If there are Cursor rules (.cursor/rules/ or .cursorrules) or Copilot rules (.github/copilot-instructions.md), include the important parts.
        - If there is a README.md, include the important parts.
        - Do not make up information that is not in the files you read.
        - Prefix the file with:

        ```
        # DOTCODE.md

        This file provides guidance to DotCode when working with code in this repository.
        ```
        """;
}
