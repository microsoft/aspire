// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Text.Json.Nodes;
using static Infrastructure.Tests.TestServices.GitHubHttpMessageHandler;
using static Infrastructure.Tests.TestServices.GitHubScenarioFixture;

namespace Infrastructure.Tests.TestServices;

internal sealed class PublicationGitHubFixture(string workspace, bool failIssueCreation = false)
{
    private const string Prefix = "/repos/microsoft/aspire/";
    private const string RepositoryUrl = "https://github.com/microsoft/aspire";
    private GitHubScenarioFixture? _handler;

    internal GitHubScenarioFixture Handler => _handler ??= new(RespondAsync);
    internal ConcurrentQueue<JsonObject> Mutations { get; } = new();

    private async Task<HttpResponseMessage> RespondAsync(
        HttpRequestMessage request, GitHubScenarioFixture fixture, CancellationToken cancellationToken)
    {
        var uri = request.RequestUri!;
        if (!uri.AbsolutePath.StartsWith(Prefix, StringComparison.Ordinal))
        {
            throw Unexpected(request);
        }

        var endpoint = uri.AbsolutePath[Prefix.Length..];
        if (request.Method == HttpMethod.Get)
        {
            if (endpoint != "labels/main-ci-break" && Exists("invalidate-evidence-on-lookup"))
            {
                foreach (var name in new[] { "run-context.json", "diagnostics/run.json", "diagnostics/failed-jobs.json" })
                {
                    File.WriteAllText(At("ci-failure-analysis/evidence/" + name), "not JSON");
                }
            }

            if (IsNumberAfter(endpoint, "issues/") && Exists("issue-lookup-stalls"))
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
                throw new InvalidOperationException("The stalled issue lookup did not observe cancellation.");
            }

            if (endpoint == "issues/456" && Exists("advance-pr-head-on-issue-lookup"))
            {
                File.WriteAllText(At("pr-head.txt"), "new-pr-head");
            }

            return endpoint switch
            {
                "labels/main-ci-break" => Exists("existing-main-label")
                    ? Json("""{"name":"main-ci-break","color":"000000"}""") : Failure(HttpStatusCode.NotFound),
                "pulls/42" => Json($$$"""{"state":"{{{(Exists("pr-closed") ? "closed" : "open")}}}","locked":{{{(Exists("pr-locked") ? "true" : "false")}}},"head":{"sha":"{{{Read("pr-head.txt", "pr-head")}}}"}}"""),
                _ when IsNumberAfter(endpoint, "actions/runs/") => Exists("main-run-attempt")
                    ? Json($$"""{"id":{{endpoint["actions/runs/".Length..]}},"run_attempt":{{Read("main-run-attempt", "1")}},"status":"completed","conclusion":"failure","head_sha":"main-head","workflow_id":7,"path":".github/workflows/ci.yml","event":"push","head_branch":"main"}""")
                    : Json($$"""{"id":{{endpoint["actions/runs/".Length..]}},"run_attempt":{{Read("pr-run-attempt", "1")}},"status":"completed","conclusion":"failure","head_sha":"pr-head","workflow_id":7,"path":".github/workflows/ci.yml"}"""),
                "git/ref/heads/main" => Json("""{"object":{"sha":"main-head"}}"""),
                "issues/42/comments" => fixture.Pages(request, Read("comments.json", "[[]]")),
                "issues/77/comments" => Json(Read("overflow-comments.json", "[]")),
                "issues" => Json(Read("issue.json", "[]")),
                _ when IsNumberAfter(endpoint, "issues/") => Exists("issue-lookup-failure")
                    ? Failure()
                    : Json(Exists("issue-details.json") ? File.ReadAllText(At("issue-details.json")) :
                        ReadArray("issue.json").FirstOrDefault(issue => issue?["number"]?.ToJsonString() == endpoint["issues/".Length..])?.ToJsonString() ?? "null"),
                _ => throw Unexpected(request),
            };
        }

        var body = request.Content is { } content
            ? JsonNode.Parse(await content.ReadAsStringAsync(cancellationToken))!.AsObject() : null;
        Mutations.Enqueue(new JsonObject
        {
            ["method"] = request.Method.Method,
            ["path"] = uri.AbsolutePath,
            ["token"] = request.Headers.Authorization?.Parameter,
            ["body"] = body,
        });
        if (Exists("next-mutation-status"))
        {
            var status = int.Parse(Read("next-mutation-status", ""), CultureInfo.InvariantCulture);
            Consume("next-mutation-status");
            return Failure((HttpStatusCode)status);
        }
        return (request.Method.Method, endpoint) switch
        {
            ("POST", "actions/runs/123/rerun-failed-jobs") => Exists("fail-rerun") ? Failure() : Response(HttpStatusCode.Created),
            ("POST", "check-runs") => Exists("fail-check-run") ? Failure() : Response(HttpStatusCode.Created, new JsonObject { ["id"] = 1 }),
            ("POST", "labels") => Response(HttpStatusCode.Created),
            ("PATCH", "labels/main-ci-break") => Json("{}"),
            ("POST", "issues/42/comments") => CreateComment(body!, forOverflow: false),
            ("POST", "issues/77/comments") => CreateComment(body!, forOverflow: true),
            ("PATCH", _) when IsNumberAfter(endpoint, "issues/comments/") => EditComment(endpoint["issues/comments/".Length..], body!),
            ("POST", _) when endpoint.EndsWith("/labels", StringComparison.Ordinal) && IsNumberAfter(endpoint[..^"/labels".Length], "issues/")
                => Json(new JsonArray(body!["labels"]!.AsArray().Select(label => new JsonObject { ["name"] = label?.DeepClone() }).ToArray()).ToJsonString()),
            ("POST", "issues") => WriteIssue(body!, create: true),
            ("PATCH", _) when IsNumberAfter(endpoint, "issues/") => body!["state"]?.GetValue<string>() == "open"
                ? Json("{}") : WriteIssue(body, create: false, endpoint["issues/".Length..]),
            _ => throw Unexpected(request),
        };
    }

    private HttpResponseMessage CreateComment(JsonObject body, bool forOverflow)
    {
        var text = body["body"]!.GetValue<string>();
        File.WriteAllText(At("pr-comment.md"), text);
        if (!forOverflow)
        {
            var url = Read("comment-response", $"{RepositoryUrl}/pull/42#issuecomment-123").Trim();
            return Response(HttpStatusCode.Created, new JsonObject { ["id"] = 123, ["html_url"] = url });
        }

        if (Consume("fail-overflow-comment-once"))
        {
            return Failure();
        }
        var comments = ReadArray("overflow-comments.json");
        var id = comments.Count + 1000;
        comments.Add(new JsonObject { ["id"] = id, ["body"] = text, ["user"] = BotUser() });
        File.WriteAllText(At("overflow-comments.json"), comments.ToJsonString());
        return Response(HttpStatusCode.Created, new JsonObject { ["id"] = id, ["html_url"] = $"{RepositoryUrl}/issues/77#issuecomment-{id}" });
    }

    private HttpResponseMessage EditComment(string id, JsonObject body)
    {
        if (Exists("overflow-comments.json"))
        {
            var comments = ReadArray("overflow-comments.json");
            foreach (var comment in comments.Where(comment => comment?["id"]?.ToJsonString() == id))
            {
                comment!["body"] = body["body"]!.DeepClone();
            }
            File.WriteAllText(At("overflow-comments.json"), comments.ToJsonString());
        }
        return id == "99"
            ? Json($$"""{"id":99,"html_url":"{{RepositoryUrl}}/pull/42#issuecomment-99"}""") : Json("{}");
    }

    private HttpResponseMessage WriteIssue(JsonObject body, bool create, string? issueNumber = null)
    {
        if (Consume("fail-issue-create-once") || (Exists("fail-second-issue") && Exists("first-issue-published")))
        {
            return Failure();
        }
        if (Exists("fail-second-issue"))
        {
            File.WriteAllText(At("first-issue-published"), "");
        }
        var text = body["body"]?.GetValue<string>();
        if (text is not null)
        {
            File.WriteAllText(At("issue-body.md"), text);
        }
        if (create && failIssueCreation)
        {
            return Failure();
        }
        if (Exists("persist-individual-issues"))
        {
            var issues = ReadArray("issue.json");
            if (create)
            {
                var number = issues.Select(issue => issue!["number"]!.GetValue<int>()).DefaultIfEmpty(76).Max() + 1;
                var url = $"{RepositoryUrl}/issues/{number}";
                issues.Add(new JsonObject
                {
                    ["number"] = number, ["state"] = "open", ["html_url"] = url, ["body"] = text,
                    ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
                    ["user"] = BotUser(),
                });
                File.WriteAllText(At("issue.json"), issues.ToJsonString());
                return Response(HttpStatusCode.Created, new JsonObject { ["number"] = number, ["html_url"] = url });
            }
            var current = issues.Single(issue => issue!["number"]!.ToJsonString() == issueNumber)!;
            if (text is not null)
            {
                current["body"] = text;
            }
            File.WriteAllText(At("issue.json"), issues.ToJsonString());
            return Json("{}");
        }
        if (text?.Contains("<!-- ci-failure-overflow:", StringComparison.Ordinal) == true)
        {
            var issues = new JsonArray(new JsonObject
            {
                ["number"] = 77,
                ["state"] = "open",
                ["locked"] = false,
                ["html_url"] = $"{RepositoryUrl}/issues/77",
                ["body"] = text,
                ["labels"] = new JsonArray(new JsonObject { ["name"] = "ci-failure-cause" }),
                ["user"] = BotUser(),
            });
            File.WriteAllText(At("issue.json"), issues.ToJsonString());
        }
        return create
            ? Response(HttpStatusCode.Created, new JsonObject { ["number"] = 77, ["html_url"] = $"{RepositoryUrl}/issues/77" })
            : Json("{}");
    }

    private static JsonObject BotUser() => new() { ["login"] = "github-actions[bot]" };

    private static HttpResponseMessage Response(HttpStatusCode status, JsonObject? body = null)
        => new(status) { Content = new StringContent(body?.ToJsonString() ?? "{}") };

    private static bool IsNumberAfter(string path, string prefix) => path.StartsWith(prefix, StringComparison.Ordinal) &&
        long.TryParse(path.AsSpan(prefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out _);

    private static InvalidOperationException Unexpected(HttpRequestMessage request)
        => new($"Unexpected publication request: {request.Method} {request.RequestUri}");

    private string At(string name) => Path.Combine(workspace, name);
    private bool Exists(string name) => File.Exists(At(name));
    private string Read(string name, string fallback) => Exists(name) ? File.ReadAllText(At(name)) : fallback;
    private JsonArray ReadArray(string name) => JsonNode.Parse(Read(name, "[]"))!.AsArray();

    private bool Consume(string name)
    {
        if (!Exists(name))
        {
            return false;
        }
        File.Delete(At(name));
        return true;
    }
}
