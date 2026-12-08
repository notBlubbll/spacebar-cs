// SPDX-License-Identifier: AGPL-3.0-or-later
using System.Text.Json;

namespace Spacebar.Server;

public static partial class ApplicationEndpoints
{
    // Receive GitHub-compatible payloads locally. Links are display metadata; no request is sent to GitHub.
    private static async Task<IResult> GithubMessage(Request r)
    {
        var hook = await AccessHook(r);
        if (hook.Int("type") != 1) throw GuildError.Denied();
        await AssertHookOwnerActive(r, hook);
        var channel = await TargetChannel(r, hook);
        var header = r.Http.Request.Headers["X-GitHub-Event"];
        string? kind = header.Count == 1 ? header[0] : null;
        if (string.IsNullOrWhiteSpace(kind)) throw GuildError.Invalid("X-GitHub-Event");
        var input = await r.Body();
        string? Read(string path)
        {
            var value = input;
            foreach (var key in path.Split('.'))
                if (value.ValueKind != JsonValueKind.Object || !value.TryGetProperty(key, out value)) return null;
            return value.ValueKind is JsonValueKind.String or JsonValueKind.Number ? value.ToString() : null;
        }
        string Field(string path) => Read(path) ?? throw GuildError.Invalid(path);
        string? Link(string key) => Read(key) is string text ? PublicUrl(JsonSerializer.SerializeToElement(text), key) : null;
        static string Short(string text, int limit) => text.Length <= limit ? text : text[..(limit-3)] + "...";
        string? action = Read("action");
        string repo = Read("repository.full_name") ?? Read("repository.name") ?? "";
        string title; string? url = null, description = null; int? color = null;
        switch (kind)
        {
            case "commit_comment" when action == "created":
                title = $"[{repo}] New comment on commit `{Field("comment.commit_id")[..Math.Min(7, Field("comment.commit_id").Length)]}`";
                url = Link("comment.html_url"); description = Read("comment.body"); break;
            case "create": case "delete": title = $"[{repo}] {Field("ref_type")} {(kind == "create" ? "created" : "deleted")}: {Field("ref")}"; break;
            case "fork": title = $"[{repo}] Fork created: {Field("forkee.full_name")}"; url = Link("forkee.html_url"); break;
            case "issue_comment" when action == "created":
                bool pull = input.TryGetProperty("issue", out var issue) && issue.ValueKind == JsonValueKind.Object && issue.TryGetProperty("pull_request", out _);
                title = $"[{repo}] New comment on {(pull ? "pull request" : "issue")} #{Field("issue.number")}: {Short(Field("issue.title"),150)}";
                url = Link("comment.html_url"); color = pull ? 12576191 : 15109472; description = Read("comment.body"); break;
            case "issues" when action is "opened" or "closed":
                title = $"[{repo}] Issue {action} #{Field("issue.number")}: {Short(Field("issue.title"),150)}"; url = Link("issue.html_url");
                if (action == "opened") { color = 15426592; description = Read("issue.body"); } break;
            case "member" when action == "added": title = $"[{repo}] New collaborator added: {Field("member.login")}"; url = Link("member.html_url"); break;
            case "public": title = $"[{repo}] Now open sourced!"; break;
            case "pull_request" when action is "opened" or "closed":
                title = $"[{repo}] Pull request {action}: #{Field("number")} {Short(Field("pull_request.title"),216)}"; url = Link("pull_request.html_url");
                if (action == "opened") { color = 38912; description = Read("pull_request.body"); } break;
            case "pull_request_review" when action == "submitted": case "pull_request_review_comment" when action == "created":
                bool review = kind == "pull_request_review";
                title = $"[{repo}] {(review ? "Pull request review submitted" : "New review comment on pull request")}: #{Field("pull_request.number")} {Short(Field("pull_request.title"),216)}";
                url = Link(review ? "review.html_url" : "comment.html_url"); description = Read(review ? "review.body" : "comment.body"); if (!review) color = 12576191; break;
            case "push":
                if (!Field("ref").StartsWith("refs/heads/", StringComparison.Ordinal)) return Results.NoContent();
                var branch = Field("ref")[11..];
                if (!input.TryGetProperty("commits", out var commits) || commits.ValueKind != JsonValueKind.Array) throw GuildError.Invalid("commits");
                if (input.TryGetProperty("forced", out var force) && GuildInput.Bool(force,"forced"))
                {
                    var head = Field("head_commit.id"); title = $"[{repo}] Branch {branch} was force-pushed to `{head[..Math.Min(7,head.Length)]}`"; color = 16525609; url = Link("compare");
                }
                else
                {
                    title = $"[{Read("repository.name") ?? repo}:{branch}] {commits.GetArrayLength()} new commit{(commits.GetArrayLength()==1 ? "" : "s")}";
                    color = 7506394; url = Link(commits.GetArrayLength() == 1 ? "head_commit.url" : "compare");
                    description = string.Join("\n", commits.EnumerateArray().Take(5).Select(c => {
                        if (c.ValueKind != JsonValueKind.Object) throw GuildError.Invalid("commits");
                        var sha = RequiredText(c, "id", 1, 128); var text = RequiredText(c, "message", 0, 1048576).Split('\n')[0];
                        return $"`{sha[..Math.Min(7,sha.Length)]}` {Short(text,49)}";
                    }));
                }
                break;
            case "release" when action == "created": title = $"[{repo}] New release published: {Field("release.tag_name")}"; url = Link("release.html_url"); break;
            case "watch" when action == "started": title = $"[{repo}] New star added"; break;
            case "check_run" when action == "completed": case "check_suite" when action == "completed":
                var conclusion = Field(kind + ".conclusion"); color = conclusion == "success" ? 38912 : 16525609;
                title = kind == "check_run" ? $"[{repo}] {Field("check_run.name")} {conclusion} on {Field("check_run.check_suite.head_branch")}" : $"[{repo}] GitHub Actions checks {conclusion} on {Field("check_suite.head_branch")}";
                url = Link(kind == "check_run" ? "check_run.html_url" : "repository.html_url"); break;
            case "discussion" when action == "created": case "discussion_comment" when action == "created":
                title = $"[{repo}] {(kind == "discussion" ? "New discussion" : "New comment on discussion")} #{Field("discussion.number")}: {Short(Field("discussion.title"),150)}";
                url = Link(kind == "discussion" ? "discussion.html_url" : "comment.html_url"); description = Read(kind == "discussion" ? "discussion.body" : "comment.body"); color = 15109472; break;
            default: return Results.NoContent(); // GitHub sends events/actions that do not result in a message.
        }
        var embed = new Dictionary<string,object?> { ["type"] = "rich", ["title"] = Short(title,256) };
        if (description != null) embed["description"] = Short(description,500);
        if (color != null) embed["color"] = color;
        if (url != null) embed["url"] = url;
        if (Read("sender.login") is string sender) embed["author"] = new { name = Short(sender,256), url = Link("sender.html_url"), icon_url = Link("sender.avatar_url") };
        var body = JsonSerializer.SerializeToElement(new { username = "GitHub", embeds = new[] { embed }, allowed_mentions = new { parse = Array.Empty<string>() } });
        return await SaveHookMessage(r, hook, channel, null, body, null, true);
    }
}
