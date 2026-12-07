// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

using System.Text.Json.Nodes;
using Aspire.PrDocsCheck;
using Xunit;

namespace Infrastructure.Tests.PrDocsCheck;

/// <summary>
/// Tests for the pr-docs-check <c>people</c> command, which resolves the docs PR assignees, SME
/// reviewer, and mention footer from the source PR.
/// </summary>
public sealed class PeopleTests(ITestOutputHelper output)
{
    [Fact]
    public void TeamAuthorIsAssignedWithoutMerger()
    {
        var people = Resolve(Pr(User("team-dev"), User("maintainer"), [User("helper")]), [], ["Team-Dev"]);

        Assert.Equal(["team-dev", "helper"], Strings(people["assignees"]));
        Assert.True(people["author_on_team"]!.GetValue<bool>());
        Assert.Equal("", people["merged_by"]!.GetValue<string>());
    }

    [Fact]
    public void CopilotPrWithTeamOriginatorSkipsMerger()
    {
        var source = Pr(User("Copilot", "Bot"), User("maintainer"), [User("originator")]);

        var people = Resolve(source, [], ["originator"]);

        Assert.Equal(["originator"], People.EffectiveAuthors(source));
        Assert.Equal(["originator"], Strings(people["assignees"]));
    }

    [Fact]
    public void CopilotPrWithCommunityOriginatorAssignsMerger()
    {
        var people = Resolve(Pr(User("Copilot", "Bot"), User("maintainer"), [User("originator")]), []);

        Assert.Equal(["maintainer", "originator"], Strings(people["assignees"]));
        Assert.False(people["author_on_team"]!.GetValue<bool>());
    }

    [Fact]
    public void SkippedMergerCanBeSme()
    {
        var people = Resolve(
            Pr(User("team-dev"), User("maintainer")),
            [Review("maintainer", "APPROVED", "2026-05-01T00:00:00Z")],
            ["team-dev"]);

        Assert.Equal("maintainer", people["sme_login"]!.GetValue<string>());
        Assert.Equal("approved_reviewer", people["sme_source"]!.GetValue<string>());
    }

    [Fact]
    public void CommunityAuthorMergerAndAssigneesAreInPriorityOrder()
    {
        var people = Resolve(
            Pr(User("community-dev"), User("maintainer"), [User("helper"), User("Maintainer")]),
            []);

        Assert.Equal(["community-dev", "maintainer", "helper"], Strings(people["assignees"]));
        Assert.Empty(Strings(people["overflow"]));
        Assert.Equal("community-dev", people["author"]!.GetValue<string>());
        Assert.Equal("maintainer", people["merged_by"]!.GetValue<string>());
        Assert.Equal(
            """{"community-dev":["author"],"maintainer":["merged_by","assignee"],"helper":["assignee"]}""",
            people["roles"]!.ToJsonString());
    }

    [Fact]
    public void AuthorWhoMergedIsListedOnce()
    {
        var people = Resolve(Pr(User("alice"), User("alice")), []);

        Assert.Equal(["alice"], Strings(people["assignees"]));
        Assert.Equal("""{"alice":["author","merged_by"]}""", people["roles"]!.ToJsonString());
    }

    [Fact]
    public void BotsAreNeverAssigned()
    {
        var people = Resolve(
            Pr(
                User("Copilot", "Bot"),
                User("merge-queue-app", "Bot"),
                [User("originator"), User("dependabot"), User("renovate[bot]"), User("some-unlisted-automation", "Bot")]),
            []);

        Assert.Equal(["originator"], Strings(people["assignees"]));
        Assert.Equal("", people["author"]!.GetValue<string>());
        Assert.Equal("", people["merged_by"]!.GetValue<string>());
    }

    [Fact]
    public void AssigneesPastGitHubCapOverflow()
    {
        var extra = Enumerable.Range(0, 12).Select(index => User($"dev{index}")).ToArray();

        var people = Resolve(Pr(User("author"), User("merger"), extra), []);

        Assert.Equal(
            ["author", "merger", .. Enumerable.Range(0, 8).Select(index => $"dev{index}")],
            Strings(people["assignees"]));
        Assert.Equal(
            Enumerable.Range(8, 4).Select(index => $"dev{index}"),
            Strings(people["overflow"]));
    }

    [Fact]
    public void InvalidLoginsAreIgnored()
    {
        var people = Resolve(
            Pr(User("alice"), User("bad login`"), [User("-leading"), new JsonObject { ["type"] = "User" }]),
            []);

        Assert.Equal(["alice"], Strings(people["assignees"]));
    }

    [Fact]
    public void MostRecentApproverIsSme()
    {
        var people = Resolve(
            Pr(User("author"), User("merger")),
            [
                Review("older-approver", "APPROVED", "2026-05-01T00:00:00Z"),
                Review("newer-approver", "APPROVED", "2026-05-02T00:00:00Z"),
            ]);

        Assert.Equal("newer-approver", people["sme_login"]!.GetValue<string>());
        Assert.Equal("approved_reviewer", people["sme_source"]!.GetValue<string>());
    }

    [Fact]
    public void SmeSkipsReviewersWhoAreAssignees()
    {
        var people = Resolve(
            Pr(User("author"), User("merger"), [User("assigned-reviewer")]),
            [
                Review("merger", "APPROVED", "2026-05-03T00:00:00Z"),
                Review("assigned-reviewer", "APPROVED", "2026-05-04T00:00:00Z"),
                Review("other-approver", "APPROVED", "2026-05-01T00:00:00Z"),
            ]);

        Assert.Equal("other-approver", people["sme_login"]!.GetValue<string>());
        Assert.Equal(
            """
            [{"login":"assigned-reviewer","state":"APPROVED","is_assignee":true},{"login":"merger","state":"APPROVED","is_assignee":true},{"login":"other-approver","state":"APPROVED","is_assignee":false}]
            """,
            people["candidates"]!.ToJsonString());
    }

    [Fact]
    public void NoSmeWhenOnlyApproverIsAssigned()
    {
        var people = Resolve(
            Pr(User("author"), User("merger")),
            [Review("merger", "APPROVED", "2026-05-03T00:00:00Z")]);

        Assert.Equal("", people["sme_login"]!.GetValue<string>());
        Assert.Equal("none", people["sme_source"]!.GetValue<string>());
    }

    [Fact]
    public void LaterCommentDoesNotEraseApproval()
    {
        var people = Resolve(
            Pr(User("author"), User("merger")),
            [
                Review("approver", "APPROVED", "2026-05-01T00:00:00Z"),
                Review("approver", "COMMENTED", "2026-05-02T00:00:00Z"),
            ]);

        Assert.Equal("approver", people["sme_login"]!.GetValue<string>());
    }

    [Fact]
    public void ChangesRequestedReviewerIsFallbackSme()
    {
        var people = Resolve(
            Pr(User("author"), User("merger")),
            [
                Review("commenter", "COMMENTED", "2026-05-03T00:00:00Z"),
                Review("requester", "CHANGES_REQUESTED", "2026-05-01T00:00:00Z"),
            ]);

        Assert.Equal("requester", people["sme_login"]!.GetValue<string>());
        Assert.Equal("substantive_reviewer", people["sme_source"]!.GetValue<string>());
    }

    [Fact]
    public void DismissedReviewerIsNotFallbackSme()
    {
        var people = Resolve(
            Pr(User("author"), User("merger")),
            [
                Review("requester", "CHANGES_REQUESTED", "2026-05-01T00:00:00Z"),
                Review("dismissed", "DISMISSED", "2026-05-02T00:00:00Z"),
            ]);

        Assert.Equal("requester", people["sme_login"]!.GetValue<string>());
        Assert.Equal("substantive_reviewer", people["sme_source"]!.GetValue<string>());
    }

    [Fact]
    public void CommentOnlyReviewersAreNotSme()
    {
        var people = Resolve(
            Pr(User("author"), User("merger")),
            [Review("commenter", "COMMENTED", "2026-05-03T00:00:00Z")]);

        Assert.Equal("", people["sme_login"]!.GetValue<string>());
    }

    [Fact]
    public void BotReviewersAreNeverSme()
    {
        var people = Resolve(
            Pr(User("author"), User("merger")),
            [
                Review("copilot-pull-request-reviewer[bot]", "APPROVED", "2026-05-03T00:00:00Z", "Bot"),
                Review("unlisted-automation", "APPROVED", "2026-05-04T00:00:00Z", "Bot"),
            ]);

        Assert.Equal("", people["sme_login"]!.GetValue<string>());
        Assert.Empty(people["candidates"]!.AsArray());
    }

    [Fact]
    public void FooterMentionsSourcePeopleAndUnassignablePeople()
    {
        var people = Resolve(
            Pr(User("community-dev"), User("maintainer"), [User("helper"), User("outsider")]),
            []);

        var footer = People.RenderFooter(people, Logins("maintainer", "helper"));

        Assert.Equal(
            string.Join("\n",
                People.FooterStart,
                "",
                "---",
                "",
                "**Source PR:** @community-dev (author), @maintainer (merged by)",
                "",
                "**cc:** @outsider",
                "",
                People.FooterEnd),
            footer);
    }

    [Fact]
    public void FooterCollapsesAuthorWhoMerged()
    {
        var people = Resolve(Pr(User("alice"), User("alice")), []);

        var footer = People.RenderFooter(people, Logins("alice"));

        Assert.Equal(
            string.Join("\n",
                People.FooterStart,
                "",
                "---",
                "",
                "**Source PR:** @alice (author, merged by)",
                "",
                People.FooterEnd),
            footer);
    }

    [Fact]
    public void FooterCcIncludesOverflow()
    {
        var extra = Enumerable.Range(0, 10).Select(index => User($"dev{index}")).ToArray();
        var people = Resolve(Pr(User("author"), User("merger"), extra), []);

        var footer = People.RenderFooter(people, people["assignees"].Items());

        Assert.Contains("**cc:** @dev8 @dev9\n", footer);
    }

    [Fact]
    public void FooterIsEmptyWithoutHumans()
    {
        var people = Resolve(Pr(User("Copilot", "Bot"), User("merge-app", "Bot")), []);

        Assert.Equal("", People.RenderFooter(people, []));
    }

    [Fact]
    public void ApplyFooterReplacesPreviousFooter()
    {
        var people = Resolve(Pr(User("alice"), User("bob")), []);
        var footer = People.RenderFooter(people, []);
        var once = People.ApplyFooter("Docs body\n", footer);

        var twice = People.ApplyFooter(once, footer);

        Assert.Equal(once, twice);
        Assert.Equal($"Docs body\n\n{footer}\n", once);
    }

    [Fact]
    public void FooterOmitsMergerForTeamAuthor()
    {
        var people = Resolve(Pr(User("team-dev"), User("maintainer")), [], ["team-dev"]);

        var footer = People.RenderFooter(people, Logins("team-dev"));

        Assert.Equal(
            string.Join("\n",
                People.FooterStart,
                "",
                "---",
                "",
                "**Source PR:** @team-dev (author)",
                "",
                People.FooterEnd),
            footer);
    }

    [Fact]
    public void ApplyFooterRemovesFooterWhenEmpty()
    {
        var body = $"Docs body\n\n{People.FooterStart}\nold\n{People.FooterEnd}\n";

        Assert.Equal("Docs body\n", People.ApplyFooter(body, ""));
    }

    [Fact]
    public void CliResolveThenFooter()
    {
        using var workspace = TemporaryWorkspace.Create(output);
        string PathOf(string name) => Path.Combine(workspace.Path, name);
        File.WriteAllText(PathOf("pr.json"), Pr(User("alice"), User("bob")).ToJsonString());
        File.WriteAllText(PathOf("reviews.json"), "[]");
        File.WriteAllText(PathOf("team.json"), "[]");
        File.WriteAllText(PathOf("assigned.json"), """["bob"]""");
        File.WriteAllText(PathOf("body.md"), "Docs body");
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var cli = new Cli(stdout, stderr, _ => null, workspace.Path);

        var resolveExit = cli.RunPeople(["resolve", PathOf("pr.json"), PathOf("reviews.json"), PathOf("team.json"), PathOf("people.json")]);
        var footerExit = cli.RunPeople(["footer", PathOf("people.json"), PathOf("assigned.json"), PathOf("body.md"), PathOf("out.md")]);

        Assert.Equal(0, resolveExit);
        Assert.Equal(0, footerExit);
        Assert.Equal("", stderr.ToString());
        var people = JsonNode.Parse(File.ReadAllText(PathOf("people.json")));
        Assert.Equal(["alice", "bob"], Strings(people!["assignees"]));
        Assert.Equal(
            string.Join("\n",
                "Docs body",
                "",
                People.FooterStart,
                "",
                "---",
                "",
                "**Source PR:** @alice (author), @bob (merged by)",
                "",
                People.FooterEnd,
                ""),
            File.ReadAllText(PathOf("out.md")));
    }

    private static JsonObject Resolve(JsonObject source, JsonObject[] reviews, string[]? team = null)
        => People.Resolve(source, reviews, Logins(team ?? []));

    private static JsonObject User(string login, string type = "User") => new() { ["login"] = login, ["type"] = type };

    private static JsonObject Review(string login, string state, string submittedAt, string type = "User") => new()
    {
        ["user"] = User(login, type),
        ["state"] = state,
        ["submitted_at"] = submittedAt,
    };

    private static JsonObject Pr(JsonObject author, JsonObject? mergedBy = null, JsonObject[]? assignees = null) => new()
    {
        ["user"] = author,
        ["merged_by"] = mergedBy,
        ["assignees"] = new JsonArray([.. assignees ?? []]),
    };

    private static JsonNode?[] Logins(params string[] logins) => [.. logins.Select(login => (JsonNode?)login)];

    private static List<string> Strings(JsonNode? array) => [.. array!.AsArray().Select(item => item!.GetValue<string>())];
}
