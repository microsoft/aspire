#!/usr/bin/env dotnet
// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.

// Used by .github/workflows/pr-docs-check.md; run with --help for usage.
#:package System.CommandLine
#:include Lib/Json.cs

using System.CommandLine;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Aspire.PrDocsCheck;

var prArgument = new Argument<string>("pr.json") { Description = "Body of GET /repos/microsoft/aspire/pulls/{N}." };
var teamCandidates = new Command("team-candidates", "Prints the effective-author logins whose Aspire team membership decides whether the merger is assigned.")
{
    prArgument,
};
teamCandidates.SetAction(parseResult =>
{
    foreach (var login in People.EffectiveAuthors(Json.ParseFile(parseResult.GetRequiredValue(prArgument))))
    {
        Text.WriteLine(Console.Out, login);
    }
});

var resolvePrArgument = new Argument<string>("pr.json") { Description = "Body of GET /repos/microsoft/aspire/pulls/{N}." };
var reviewsArgument = new Argument<string>("reviews.json") { Description = "Paginated, JSON-arrayed body of GET .../pulls/{N}/reviews." };
var teamArgument = new Argument<string>("team.json") { Description = "JSON array of team-candidates logins that are on the Aspire team." };
var peopleOutArgument = new Argument<string>("people.json") { Description = "Where to write the resolved people." };
var resolve = new Command("resolve", "Writes people.json: docs PR assignees, overflow mentions, and the SME reviewer.")
{
    resolvePrArgument,
    reviewsArgument,
    teamArgument,
    peopleOutArgument,
};
resolve.SetAction(parseResult =>
{
    var people = People.Resolve(
        Json.ParseFile(parseResult.GetRequiredValue(resolvePrArgument)),
        Json.ParseFile(parseResult.GetRequiredValue(reviewsArgument)).Items(),
        Json.ParseFile(parseResult.GetRequiredValue(teamArgument)).Items());
    Json.WriteFile(parseResult.GetRequiredValue(peopleOutArgument), people);
});

var peopleArgument = new Argument<string>("people.json") { Description = "Output of `people.cs resolve`." };
var assignedArgument = new Argument<string>("assigned.json") { Description = "JSON array of the logins GitHub kept after the assign call." };
var bodyArgument = new Argument<string>("body.md") { Description = "Current docs PR or issue body." };
var bodyOutArgument = new Argument<string>("out.md") { Description = "Where to write the body with the People footer applied." };
var footer = new Command("footer", "Writes the docs PR or issue body with an up-to-date People footer.")
{
    peopleArgument,
    assignedArgument,
    bodyArgument,
    bodyOutArgument,
};
footer.SetAction(parseResult =>
{
    var rendered = People.RenderFooter(
        Json.ParseFile(parseResult.GetRequiredValue(peopleArgument)),
        Json.ParseFile(parseResult.GetRequiredValue(assignedArgument)).Items());
    var body = Text.ReadNormalized(parseResult.GetRequiredValue(bodyArgument));
    Text.WriteUtf8(parseResult.GetRequiredValue(bodyOutArgument), People.ApplyFooter(body, rendered));
});

var command = new RootCommand("Resolves who owns the docs PR (assignees, SME reviewer) and renders the People footer.")
{
    teamCandidates,
    resolve,
    footer,
};

// Response files (@path) are disabled: arguments are file paths and values from the workflow.
return command.Parse(args, new ParserConfiguration { ResponseFileTokenReplacer = null }).Invoke();

/// <summary>
/// Resolves who owns the documentation PR drafted by the pr-docs-check workflow.
/// </summary>
/// <remarks>
/// <para>
/// The workflow runs this twice: as a pre-agent step, so the agent can read
/// <c>.pr-docs-check/people.json</c> for context, and in the trusted <c>notify-source-pr</c>
/// safe-output job, which recomputes the result from the live source PR. Only that job's result
/// is used for assignment, review requests, and mentions. The agent never supplies logins,
/// because anything written by the agent job is untrusted.
/// </para>
/// <para>
/// Assignees are the de-duplicated union, in priority order, of:
/// (1) the source PR author (core team or community);
/// (2) the user who merged the source PR (<c>merged_by</c>), only when the effective author is
/// not on the Aspire team - a team author already owns the follow-up, so also assigning the
/// merger is redundant;
/// (3) the source PR assignees (for Copilot-authored PRs these are the humans who started the
/// Copilot session).
/// </para>
/// <para>
/// The effective author is the human author, or, for bot-authored PRs (Copilot coding agent), the
/// human source assignees. "On the Aspire team" means write, maintain, or admin permission on
/// microsoft/aspire. The workflow looks that up for the logins printed by
/// <c>people.cs team-candidates</c> and passes the team members in; a failed lookup counts as not
/// on the team, so the merger is assigned rather than nobody.
/// </para>
/// <para>
/// Bots are never assigned or mentioned. GitHub caps a pull request or issue at 10 assignees, so
/// anyone past the cap is returned as <c>overflow</c> and mentioned instead:
/// https://docs.github.com/en/rest/issues/assignees#add-assignees-to-an-issue
/// </para>
/// <para>
/// The SME reviewer is the most recent approver who is not already an intended assignee, else the
/// most recent reviewer whose standing decision is CHANGES_REQUESTED. A dismissed review is not an
/// active decision, and a reviewer who only ever commented is not a strong enough signal, so the
/// SME is left empty and aspire.dev CODEOWNERS plus Copilot code review cover the PR.
/// </para>
/// <para>
/// The only bot that is ever requested is Copilot code review, and only as a reviewer; the notify
/// job requests it directly, not through this code.
/// </para>
/// </remarks>
internal static partial class People
{
    public const int MaxAssignees = 10;

    public const string FooterStart = "<!-- pr-docs-check:people:start -->";
    public const string FooterEnd = "<!-- pr-docs-check:people:end -->";

    // GitHub usernames are 1-39 alphanumerics or single inner hyphens. Anything else (including
    // `name[bot]` App identities) is rejected, so a login can never inject markdown into the
    // footer or address an unexpected account.
    [GeneratedRegex(@"^[A-Za-z0-9](?:[A-Za-z0-9]|-(?=[A-Za-z0-9])){0,38}$", RegexOptions.CultureInvariant)]
    private static partial Regex LoginRegex();

    // Backstop for automation accounts that GitHub reports with `type: "User"`. The primary
    // check is the API's own `type == "Bot"`.
    private static readonly HashSet<string> s_botLogins = new(
        ["copilot", "copilot-swe-agent", "dependabot", "github-actions", "aspire-bot"],
        StringComparer.Ordinal);

    // Review states that represent a standing decision. A later COMMENTED review (which GitHub
    // also emits for plain thread replies) must not override one of these, mirroring GitHub's
    // own "latest decision wins" review-state rule.
    private static readonly HashSet<string> s_decisionStates = new(
        ["APPROVED", "CHANGES_REQUESTED", "DISMISSED"],
        StringComparer.Ordinal);

    private static readonly Dictionary<string, string> s_roleLabels = new(StringComparer.Ordinal)
    {
        ["author"] = "author",
        ["merged_by"] = "merged by",
    };

    public static bool IsValidLogin(string? login) => login is not null && LoginRegex().IsMatch(login);

    /// <summary>Returns true for bots, automation accounts, and unusable identities.</summary>
    public static bool IsBot(JsonNode? user)
    {
        JsonNode? login;
        if (user is JsonObject)
        {
            if (user.Get("type").AsString() == "Bot")
            {
                return true;
            }

            login = user.Get("login");
        }
        else
        {
            login = user;
        }

        var candidate = (login.AsString() ?? "").Trim().ToLowerInvariant();
        if (candidate.Length == 0)
        {
            return true;
        }

        if (candidate.EndsWith("[bot]", StringComparison.Ordinal) || s_botLogins.Contains(candidate))
        {
            return true;
        }

        // Any Copilot-family login is automation.
        return candidate.Contains("copilot", StringComparison.Ordinal);
    }

    /// <summary>Returns the human author, or the human assignees of a bot-authored PR.</summary>
    public static List<string> EffectiveAuthors(JsonNode? pr)
    {
        var author = HumanLogin(pr.Get("user"));
        if (author.Length > 0)
        {
            return [author];
        }

        var logins = new List<string>();
        foreach (var assignee in pr.GetArray("assignees"))
        {
            var login = HumanLogin(assignee);
            if (login.Length > 0 && !logins.Contains(login, StringComparer.OrdinalIgnoreCase))
            {
                logins.Add(login);
            }
        }

        return logins;
    }

    /// <summary>Resolves docs PR assignees and the SME reviewer from the raw source PR.</summary>
    public static JsonObject Resolve(JsonNode? pr, IReadOnlyList<JsonNode?> reviews, IReadOnlyList<JsonNode?> team)
    {
        var people = new List<string>();
        var roles = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        void Add(JsonNode? user, string role)
        {
            var login = HumanLogin(user);
            if (login.Length == 0)
            {
                return;
            }

            var key = login.ToLowerInvariant();
            if (!roles.TryGetValue(key, out var loginRoles))
            {
                people.Add(login);
                roles[key] = loginRoles = [];
            }

            if (!loginRoles.Contains(role))
            {
                loginRoles.Add(role);
            }
        }

        var teamKeys = team
            .Select(login => login.AsString())
            .OfType<string>()
            .Select(login => login.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        var authorOnTeam = EffectiveAuthors(pr).Any(login => teamKeys.Contains(login.ToLowerInvariant()));

        Add(pr.Get("user"), "author");
        if (!authorOnTeam)
        {
            Add(pr.Get("merged_by"), "merged_by");
        }

        foreach (var assignee in pr.GetArray("assignees"))
        {
            Add(assignee, "assignee");
        }

        var author = HumanLogin(pr.Get("user"));
        var authorKey = author.ToLowerInvariant();
        var mergedBy = HumanLogin(pr.Get("merged_by"));
        var intended = people.Select(login => login.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

        var latestReviews = LatestReviewByReviewer(reviews);
        var candidates = new JsonArray();
        foreach (var (key, review) in latestReviews.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (key != authorKey)
            {
                candidates.Add(new JsonObject
                {
                    ["login"] = review.Login,
                    ["state"] = review.State,
                    ["is_assignee"] = intended.Contains(key),
                });
            }
        }

        var eligible = latestReviews
            .Where(pair => !intended.Contains(pair.Key) && pair.Key != authorKey)
            .Select(pair => pair.Value)
            .ToList();

        var smeLogin = "";
        var smeSource = "none";
        // DISMISSED stays a decision state so it supersedes an earlier approval when collapsing
        // review history, but a dismissed reviewer is not an active SME.
        if (MostRecent(eligible, "APPROVED") is { } approved)
        {
            smeLogin = approved.Login;
            smeSource = "approved_reviewer";
        }
        else if (MostRecent(eligible, "CHANGES_REQUESTED") is { } substantive)
        {
            smeLogin = substantive.Login;
            smeSource = "substantive_reviewer";
        }

        var rolesObject = new JsonObject();
        foreach (var login in people)
        {
            rolesObject[login] = new JsonArray([.. roles[login.ToLowerInvariant()].Select(role => (JsonNode)role)]);
        }

        return new JsonObject
        {
            ["author"] = author,
            ["author_on_team"] = authorOnTeam,
            // Empty when the merger is not assigned, so the footer does not mention them.
            ["merged_by"] = authorOnTeam ? "" : mergedBy,
            ["assignees"] = ToArray(people.Take(MaxAssignees)),
            ["overflow"] = ToArray(people.Skip(MaxAssignees)),
            ["roles"] = rolesObject,
            ["sme_login"] = smeLogin,
            ["sme_source"] = smeSource,
            ["candidates"] = candidates,
        };
    }

    /// <summary>Renders the People footer for the docs PR or fallback issue body.</summary>
    /// <remarks>
    /// Example (rendered as plain markdown; mentions are never placed in code spans or blocks,
    /// because GitHub does not notify mentions inside code):
    /// <code>
    /// &lt;!-- pr-docs-check:people:start --&gt;
    ///
    /// ---
    ///
    /// **Source PR:** @alice (author, merged by)
    ///
    /// **cc:** @carol @dave
    ///
    /// &lt;!-- pr-docs-check:people:end --&gt;
    /// </code>
    /// The source PR author is always mentioned, and so is the merger when they were assigned
    /// (non-team author). Every other intended assignee that GitHub did not keep (no access to the
    /// docs repository, or past the assignee cap) is mentioned on the cc line so they are still
    /// notified. Returns "" when there is nobody to mention.
    /// </remarks>
    public static string RenderFooter(JsonNode? people, IReadOnlyList<JsonNode?> assigned)
    {
        var assignedKeys = assigned
            .Select(login => login.AsString())
            .Where(IsValidLogin)
            .Select(login => login!.ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);

        var source = new List<(string Login, List<string> Roles)>();
        foreach (var role in (string[])["author", "merged_by"])
        {
            var login = people.Get(role).AsString();
            if (!IsValidLogin(login))
            {
                continue;
            }

            var index = source.FindIndex(entry => string.Equals(entry.Login, login, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                source.Add((login!, [role]));
            }
            else
            {
                source[index].Roles.Add(role);
            }
        }

        var mentioned = source.Select(entry => entry.Login.ToLowerInvariant()).ToHashSet(StringComparer.Ordinal);

        var cc = new List<string>();
        foreach (var node in people.GetArray("assignees").Concat(people.GetArray("overflow")))
        {
            var login = node.AsString();
            if (!IsValidLogin(login))
            {
                continue;
            }

            var key = login!.ToLowerInvariant();
            if (assignedKeys.Contains(key) || !mentioned.Add(key))
            {
                continue;
            }

            cc.Add(login);
        }

        if (source.Count == 0 && cc.Count == 0)
        {
            return "";
        }

        List<string> lines = [FooterStart, "", "---", ""];
        if (source.Count > 0)
        {
            var rendered = string.Join(", ", source.Select(entry =>
                $"@{entry.Login} ({string.Join(", ", entry.Roles.Select(role => s_roleLabels[role]))})"));
            lines.AddRange([$"**Source PR:** {rendered}", ""]);
        }

        if (cc.Count > 0)
        {
            lines.AddRange(["**cc:** " + string.Join(" ", cc.Select(login => $"@{login}")), ""]);
        }

        lines.Add(FooterEnd);
        return string.Join("\n", lines);
    }

    /// <summary>Replaces any previous People footer in <paramref name="body"/> (idempotent on reruns).</summary>
    public static string ApplyFooter(string? body, string footer)
    {
        body ??= "";
        var start = body.IndexOf(FooterStart, StringComparison.Ordinal);
        var end = start >= 0 ? body.IndexOf(FooterEnd, start, StringComparison.Ordinal) : -1;
        if (start >= 0 && end >= 0)
        {
            body = body[..start] + body[(end + FooterEnd.Length)..];
        }

        body = body.TrimEnd();
        if (footer.Length == 0)
        {
            return body.Length > 0 ? body + "\n" : "";
        }

        return body.Length > 0 ? $"{body}\n\n{footer}\n" : $"{footer}\n";
    }

    /// <summary>Returns the login of a human GitHub user, or "" for bots and invalid data.</summary>
    private static string HumanLogin(JsonNode? user)
    {
        if (user is not JsonObject || IsBot(user))
        {
            return "";
        }

        var login = user.Get("login").AsString();
        return IsValidLogin(login) ? login! : "";
    }

    /// <summary>
    /// Collapses review events to each human reviewer's effective latest review.
    /// </summary>
    /// <remarks>
    /// GitHub returns one entry per review event, so a reviewer can appear several times (for
    /// example COMMENTED then APPROVED, or APPROVED then COMMENTED). A bare COMMENTED event must
    /// not erase an earlier decision: GitHub emits one for ordinary thread replies ("thanks!"),
    /// and its own review state keeps the latest APPROVED or CHANGES_REQUESTED as the reviewer's
    /// standing. Without this, a lone approver who later comments would drop out of the approved
    /// set. ISO-8601 timestamps such as "2026-05-10T18:34:22Z" sort correctly as ordinal strings.
    /// </remarks>
    private static List<KeyValuePair<string, Review>> LatestReviewByReviewer(IReadOnlyList<JsonNode?> reviews)
    {
        // Preserve first-seen order; SME tie-breaking picks the earliest reviewer.
        var order = new List<string>();
        var latest = new Dictionary<string, Review>(StringComparer.Ordinal);
        foreach (var review in reviews)
        {
            if (review is not JsonObject)
            {
                continue;
            }

            var login = HumanLogin(review.Get("user"));
            if (login.Length == 0)
            {
                continue;
            }

            var candidate = new Review(login, review.GetString("state"), review.GetString("submitted_at"));
            var key = login.ToLowerInvariant();
            if (!latest.TryGetValue(key, out var existing))
            {
                order.Add(key);
                latest[key] = candidate;
                continue;
            }

            var existingIsDecision = s_decisionStates.Contains(existing.State);
            var candidateIsDecision = s_decisionStates.Contains(candidate.State);
            if (existingIsDecision && !candidateIsDecision)
            {
                continue;
            }

            if ((candidateIsDecision && !existingIsDecision)
                || string.CompareOrdinal(candidate.SubmittedAt, existing.SubmittedAt) >= 0)
            {
                latest[key] = candidate;
            }
        }

        return [.. order.Select(key => KeyValuePair.Create(key, latest[key]))];
    }

    /// <summary>Returns the most recent review in <paramref name="state"/>; ties keep the first.</summary>
    private static Review? MostRecent(IEnumerable<Review> reviews, string state)
    {
        Review? best = null;
        foreach (var review in reviews.Where(review => review.State == state))
        {
            if (best is null || string.CompareOrdinal(review.SubmittedAt, best.SubmittedAt) > 0)
            {
                best = review;
            }
        }

        return best;
    }

    private static JsonArray ToArray(IEnumerable<string> values) => new([.. values.Select(value => (JsonNode)value)]);

    private sealed record Review(string Login, string State, string SubmittedAt);
}
