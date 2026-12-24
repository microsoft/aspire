"""Public aggregate projection and deterministic, self-contained Pages rendering."""
import datetime as dt
from html import escape
import math
import re

if __package__:
    from . import ci_health as health
else:
    import ci_health as health


def _timestamp(value):
    parsed = health._parse(value)
    if parsed is None or parsed.tzinfo is None:
        raise ValueError("report timestamps must include a timezone")
    return parsed.astimezone(dt.timezone.utc)


def _dates(end, count):
    return [(end - dt.timedelta(days=offset)).isoformat()
            for offset in range(count - 1, -1, -1)]


def _period(records, dates, covered, start, end):
    if not set(dates) <= covered:
        return None
    selected = [row for row in records if start <= _timestamp(row["created_at"]) <= end]
    evaluated = [row for row in selected if row.get("counted")]
    passed = sum(row["initial_conclusion"] == "success" for row in evaluated)
    return {"passed": passed, "evaluated": len(evaluated),
            "failed": len(evaluated) - passed,
            "rate": 100 * passed / len(evaluated) if evaluated else None,
            "carried_forward": sum(bool(row.get("source_refresh")) for row in selected)}


def _run_url(row, lane=None):
    # Construct only approved build landing pages; never copy URLs from private records.
    if type(row["id"]) is not int or row["id"] <= 0:
        raise ValueError("public build links require a positive integer build ID")
    if row.get("source") == "github":
        return f'https://github.com/{health.github_repository()}/actions/runs/{row["id"]}'
    if row.get("source") == "azure-devops":
        return f'{health._azdo_project_url(lane)}/_build/results?buildId={row["id"]}'
    raise ValueError("public build link source is not supported")


def _recent(records, cutoff, covered, freshness, lane):
    rows = sorted(
        (row for row in records if row.get("counted")
         and row.get("initial_conclusion") in ("success", "failure")
         and row["created_at"][:10] in covered and _timestamp(row["created_at"]) <= cutoff),
        key=lambda row: (_timestamp(row["created_at"]), row["id"]))[-10:]
    return [{
        "triggered_at": _timestamp(row["created_at"]).isoformat(),
        "initial": row["initial_conclusion"], "url": _run_url(row, lane),
        "carried_forward": bool(row.get("source_refresh")),
        "cached": row["created_at"][:10] in freshness.get("reused_dates", []),
    } for row in rows]


def _latest(records, cutoff, *, pr=False, lane=None):
    rows = [row for row in records if _timestamp(row["created_at"]) <= cutoff
            and row.get("final_status") == "completed"]
    statuses = {
        None, "success", "failure", "succeeded", "failed", "partiallySucceeded",
        "cancelled", "canceled", "skipped", "neutral", "timed_out", "action_required",
        "startup_failure", "stale", "queued", "pending", "requested", "waiting",
        "in_progress", "completed", "notStarted", "inProgress", "cancelling", "postponed",
    }
    initial_statuses = {None, "success", "failure"}
    if pr:
        initial_statuses.update({
            "cancelled", "skipped", "neutral", "timed_out", "action_required",
            "startup_failure", "stale",
        })
    for row in rows:
        observed = row.get("provider_result") or row.get("final_conclusion") or row.get("final_status")
        if row.get("initial_conclusion") not in initial_statuses or observed not in statuses:
            raise ValueError("public latest status is outside the provider status allowlist")
    rows = [row for row in rows if (row.get("provider_result") or row.get("final_conclusion"))
            in (_PASSED | _FAILED)]
    if not rows:
        return None
    row = max(rows, key=lambda row: (_timestamp(row["created_at"]), row["id"]))
    result = {"triggered_at": _timestamp(row["created_at"]).isoformat(),
            "initial": (row.get("initial_conclusion")
                        if row.get("initial_conclusion") in ("success", "failure") else None),
            "observed": row.get("provider_result") or row.get("final_conclusion"),
            "carried_forward": bool(row.get("source_refresh"))}
    result["url"] = _run_url(row, lane)
    return result


def _is_release(lane):
    """Release lanes run on a release/<major>.<minor> branch; everything else is main."""
    branch = lane.get("branch")
    if isinstance(branch, str):
        return health._is_versioned_release_branch(branch.removeprefix("refs/heads/"))
    # Reports written before lanes recorded their branch.
    return "-release-" in lane["id"]


def build_report(data, state, *, rendered_at):
    # Run and workflow links point at the repository this collection describes.
    health.configure_repository(data["config"])
    cutoff = _timestamp(data["now"])
    today = cutoff.date()
    current = _dates(today, 7)
    prior = _dates(today - dt.timedelta(days=7), 7)
    chart_dates = _dates(today, health.ROLLING_DISPLAY_DAYS)
    start48 = cutoff - dt.timedelta(hours=48)
    lane_coverage = state.get("lane_coverage", state.get("seed_lane_coverage"))

    def latest(records, coverage, *, pr=False, lane=None):
        result = _latest(records, cutoff, pr=pr, lane=lane)
        if result is not None:
            day = result["triggered_at"][:10]
            result["collection_cutoff"] = coverage.get(day)
            result["cached"] = day in data.get("collection", {}).get("reused_dates", [])
        return result

    delivery = {"github-actions": [], "azure-devops": []}
    delivery_coverage = None
    lower = []
    for lane in data["config"]["lanes"]:
        observation = lane_coverage.get(lane["id"], {}) if lane_coverage is not None else {
            "dates": state.get("complete_dates", []), "date_observed_at": state.get("date_observed_at") or {}}
        covered = set(observation.get("dates", ()))
        records = [row for row in state["records"] if row["lane_id"] == lane["id"]]
        activity = [_timestamp(row["created_at"]) for row in records]
        last_activity = max((timestamp for timestamp in activity if timestamp <= cutoff
                             and timestamp.date().isoformat() in covered), default=None)
        summary = {
            "id": lane["id"], "label": lane["label"], "branch": lane.get("branch"),
            **({"critical": lane["critical"]} if "critical" in lane else {}),
            "has_displayed_builds": any(
                _timestamp(chart_dates[0] + "T00:00:00Z")
                <= timestamp <= cutoff for timestamp in activity),
            "has_current_builds": any(
                _timestamp(current[0] + "T00:00:00Z")
                <= timestamp <= cutoff for timestamp in activity),
            "last_activity_at": last_activity.isoformat() if last_activity else None,
            "last_48h": _period(records, _dates(today, (today - start48.date()).days + 1),
                                covered, start48, cutoff),
            "current": _period(records, current, covered,
                               _timestamp(current[0] + "T00:00:00Z"), cutoff),
            "prior": _period(records, prior, covered,
                             _timestamp(prior[0] + "T00:00:00Z"),
                             _timestamp(current[0] + "T00:00:00Z") - dt.timedelta(microseconds=1)),
            "latest": latest(records, observation.get("date_observed_at", {}), lane=lane),
            "recent": _recent(records, cutoff, covered, data.get("collection", {}), lane),
            "recent_coverage": sorted(day for day in covered if day <= today.isoformat()),
            "daily": [],
            "trend": [],
        }
        summary["url"] = health._rolling_lane_url(lane)
        for day in chart_dates:
            start = _timestamp(day + "T00:00:00Z")
            end = min(cutoff, start + dt.timedelta(days=1) - dt.timedelta(microseconds=1))
            summary["daily"].append({"date": day, "partial": day == today.isoformat(),
                                     "outcome": _period(records, [day], covered, start, end)})
        for day in chart_dates:
            end_day = dt.date.fromisoformat(day)
            dates = _dates(end_day, 7)
            summary["trend"].append({
                "date": day, "partial": end_day == today,
                "outcome": _period(
                    records, dates, covered, _timestamp(dates[0] + "T00:00:00Z"),
                    min(cutoff, _timestamp(day + "T00:00:00Z") + dt.timedelta(days=1)
                        - dt.timedelta(microseconds=1))),
            })
        eligible = [row for row in records if row.get("counted")
                    and current[0] <= row["created_at"][:10] <= current[-1]
                    and _timestamp(row["created_at"]) <= cutoff]
        summary["rerun_tracking"] = "tracked" if lane["provider"] == "github-actions" else "not_tracked"
        summary["reruns"] = {
            "evaluated": len(eligible),
            "rerun": sum(row.get("latest_attempt", 1) > 1 for row in eligible),
            "recovered": sum(row["initial_conclusion"] == "failure"
                             and row.get("final_conclusion") == "success" for row in eligible),
        } if lane["provider"] == "github-actions" and set(current) <= covered else None
        evidence = data.get("failure_evidence_lanes", {}).get(lane["id"])
        summary["failure_evidence"] = (
            {kind: {window: evidence[kind][window] for window in ("current", "prior")}
             for kind in ("test", "other")} if evidence else None)
        if lane.get("event") == "schedule" or lane.get("eligible_reasons") == ["schedule"]:
            lower.append(summary)
        else:
            delivery[lane["provider"]].append(summary)
            delivery_coverage = covered if delivery_coverage is None else delivery_coverage & covered
    lower.sort(key=lambda lane: (not lane["id"].startswith("github-"), lane["id"]))
    pr_config = data["config"].get("pr_ci", {})
    pr_observation = lane_coverage.get(pr_config.get("id"), {}) if lane_coverage is not None else {
        "dates": state.get("pr_ci_complete_dates", []), "date_observed_at": state.get("date_observed_at") or {}}
    pr_covered = set(pr_observation.get("dates", ()))
    pr_records = []
    for row in state.get("pr_ci_records", []):
        created_at = _timestamp(row["created_at"])
        if created_at <= cutoff:
            pr_records.append((row, created_at))

    def pr_period(dates, *, start=None):
        dates = set(dates)
        if not dates <= pr_covered:
            return None
        stats = health._pr_ci_period_stats(
            [row for row, created_at in pr_records if created_at.date().isoformat() in dates
             and (start is None or created_at >= start)],
            pr_config.get("skip_success_under_minutes"))
        return {key: stats[key] for key in (
            "evaluated", "initial_green", "initial_failed", "final_green", "final_failed",
            "rerun_recovered", "final_cancelled_after_rerun", "green_minutes", "red_minutes",
            "attempt_one_minutes", "duration_unreliable")} | {
                "selected_exclusions": {key: stats["excluded"][key] for key in (
                    "superseded", "ci_skipped", "startup_failure")}}

    pr_trend = [{"date": day, "stats": pr_period(_dates(dt.date.fromisoformat(day), 7))}
                for day in _dates(today, 21)]
    pr_daily = [{"date": day, "stats": pr_period([day])} for day in _dates(today, 21)]
    collection_cutoffs = state.get("date_observed_at") or {}
    primary = next(lane for lanes in (*delivery.values(), lower) for lane in lanes
                   if lane["id"] == data["config"]["primary_lane"])
    primary_current, primary_prior = primary["current"], primary["prior"]
    headline = {
        "lane": primary["label"], "current": primary_current,
        "health": (health._health_signal([primary_current["passed"], primary_current["evaluated"]],
                                         data["config"]["health_thresholds"]) if primary_current is not None
                   else {"level": "unavailable", "label": "Coverage unavailable"}),
        "change": (health._meaningful_delta([primary_current["passed"], primary_current["evaluated"]],
                                            [primary_prior["passed"], primary_prior["evaluated"]])
                   if primary_current is not None and primary_prior is not None
                   else {"label": "—", "delta": None, "meaningful": False}),
    }
    return {"schema": 1, "cutoff": cutoff.isoformat(), "rendered_at": _timestamp(rendered_at).isoformat(),
            "current_dates": current, "prior_dates": prior, "last_48h_start": start48.isoformat(),
            "headline": headline, "health_thresholds": data["config"]["health_thresholds"],
            "health_targets": dict(health.ROLLING_HEALTH_TARGETS),
            "delivery": delivery, "lower_cadence": lower,
            "pr_ci": {
                "last_48h": pr_period(_dates(today, (today - start48.date()).days + 1), start=start48),
                "current": pr_period(current), "prior": pr_period(prior), "trend": pr_trend,
                "daily": pr_daily,
                "latest": latest([row for row, _ in pr_records], pr_observation.get("date_observed_at", {}), pr=True),
                "url": (f"https://github.com/{health.github_repository()}/actions/workflows/"
                        f'{pr_config.get("workflow", "ci.yml")}'
                        f'?query=event%3A{pr_config.get("event", "pull_request")}')},
            "freshness": {
                "mode": data.get("collection", {}).get("mode", "unavailable"),
                "collection_cutoffs": {day: collection_cutoffs.get(day) for day in state.get("complete_dates", ())},
                "cached_dates": data.get("collection", {}).get("reused_dates", []),
                "last_full_reconciliation": data.get("collection", {}).get(
                    "reuse_provenance", {}).get("last_full_reconciliation"),
            },
            "release_coverage": data.get("release_discovery", {
                "status": "unavailable", "github-actions": [], "azure-devops": []}),
            "covered_dates": sorted(delivery_coverage or ()), "pr_covered_dates": sorted(pr_covered)}


def _date(value):
    """Standalone English date; keep ISO dates in the aggregate snapshot."""
    day = dt.date.fromisoformat(value)
    month = ("Jan", "Feb", "Mar", "Apr", "May", "Jun",
             "Jul", "Aug", "Sep", "Oct", "Nov", "Dec")[day.month - 1]
    return f"{month} {day.day}, {day.year}"


def _when(value, *, localize=True):
    """Readable UTC fallback; only marked timestamps are localized in the browser."""
    if not value:
        return "Unavailable"
    parsed = _timestamp(value)
    local = " data-local-time" if localize else ""
    return (f'<time datetime="{escape(parsed.isoformat())}"{local}>'
            f'{_date(parsed.date().isoformat())}, {parsed.hour % 12 or 12}:{parsed:%M} '
            f'{"AM" if parsed.hour < 12 else "PM"} UTC</time>')


def _plain_when(value):
    """Portable plain-text UTC timestamp for escaped coverage notices."""
    parsed = _timestamp(value)
    return (f'{_date(parsed.date().isoformat())}, {parsed.hour % 12 or 12}:'
            f'{parsed:%M} {"AM" if parsed.hour < 12 else "PM"} UTC')


def _span(dates):
    """Compact inclusive range, with both years when it crosses New Year."""
    first, last = dt.date.fromisoformat(dates[0]), dt.date.fromisoformat(dates[-1])
    if first.year != last.year:
        return f"{_date(dates[0])}–{_date(dates[-1])}"
    end = f"{last.day}" if first.month == last.month else f"{last:%b} {last.day}"
    return f"{first:%b} {first.day}–{end}"


def _tick(day, dates):
    if dt.date.fromisoformat(dates[0]).year != dt.date.fromisoformat(dates[-1]).year:
        return _date(day)
    return _date(day).rsplit(", ", 1)[0]


def _rate(period):
    if period is None:
        return "unavailable"
    return f"{period['rate']:.1f}%" if period["rate"] is not None else "N/A"


def _cell(period, *, failed_noun="failed", passed_noun="passed on first try"):
    if period is None:
        return "Unavailable"
    failed = period["failed"]
    warning = (f' &middot; {period["carried_forward"]} carried forward, unverified'
               if period["carried_forward"] else "")
    # Visually hidden text gives screen readers the meaning of the colored numerator;
    # aria-label on a plain span is not reliably announced.
    return (f'<span class="pass-text">{period["passed"]}</span>/{period["evaluated"]}'
            f'<span class="sr"> {passed_noun}</span> &middot; <strong>{_rate(period)}</strong>'
            f'<br><span class="failed-count">{failed} {failed_noun} '
            f'{"build" if failed == 1 else "builds"}</span>'
            + (f'<span class="sub">{warning}</span>' if warning else ""))


def _compact_rate(period):
    if period is None:
        return "unavailable"
    return f'{_rate(period)} ({period["passed"]}/{period["evaluated"]})'


def _compact_cell(period):
    """“22/34 · 64.7%” with failed count in the hover title instead of a second line."""
    if period is None:
        return "Unavailable"
    failed = period["failed"]
    warning = (f' <span class="sub">&middot; {period["carried_forward"]} carried forward, unverified</span>'
               if period["carried_forward"] else "")
    return (f'<span title="{failed} failed {"build" if failed == 1 else "builds"}">'
            f'<span class="pass-text">{period["passed"]}</span>/{period["evaluated"]}'
            f'<span class="sr"> passed on first try</span> &middot; <strong>{_rate(period)}</strong></span>'
            + warning)


def _change(current, prior):
    if current is None or prior is None:
        return {"label": "—", "delta": None, "meaningful": False}
    return health._meaningful_delta([current["passed"], current["evaluated"]],
                                    [prior["passed"], prior["evaluated"]])


def _metric_rows(current, prior, report, *, noun="passed on first try"):
    def box(period, label, dates, css=""):
        value = "Unavailable" if period is None else _rate(period)
        ratio = ("" if period is None else
                 f'{period["passed"]}/{period["evaluated"]} {noun}')
        warning = (f' · {period["carried_forward"]} carried forward, unverified'
                   if period and period["carried_forward"] else "")
        return (f'<div class="metric-box {css}" title="{escape(_span(dates))}">'
                f'<span class="k">{label}</span><strong>{value}</strong>'
                f'<span class="sub">{ratio}{warning}</span></div>')

    return ('<div class="metrics card-metrics">'
            + box(prior, "Prior 7 days", report["prior_dates"])
            + '<div class="metric-arrow"><span aria-hidden="true">→</span>'
            '<span class="sr">Change vs prior 7 days: </span>'
            + _change_cell(current, prior, arithmetic=True) + '</div>'
            + box(current, "Last 7 days", report["current_dates"], "metric-current")
            + '</div>')


def _change_cell(current, prior, *, arithmetic=False):
    change = _change(current, prior)
    if change["delta"] is None:
        return '<span class="sub">—</span>'
    label = f'{change["delta"]:+.1f} pp'
    if change["meaningful"]:
        css = "pass-text" if change["delta"] > 0 else "fail-text"
        return f'<strong class="{css}">{escape(label)}</strong>'
    if arithmetic:
        return f'<span class="sub">{label}</span>'
    # Small samples (release lanes run a handful of builds a week) swing by many points
    # without meaning much, so non-meaningful deltas stay muted instead of red/green.
    return f'<span>{label} <span class="sub">≈ flat</span></span>'


_PASSED = {"success", "succeeded", "partiallySucceeded"}
_FAILED = {"failure", "failed", "timed_out", "startup_failure"}
_CANCELLED = {"cancelled", "canceled"}


def _latest_cell(latest):
    if latest is None:
        return "No passed or failed run observed"
    initial, observed = latest["initial"], latest["observed"] or "unknown"
    if observed == "partiallySucceeded":
        status = '<span class="pass-text">✓ partially succeeded</span>'
    elif observed in _PASSED and initial == "failure":
        status = '<span class="fail-text">✗</span> → <span class="pass-text">✓ passed on rerun</span>'
    elif observed in _PASSED:
        status = '<span class="pass-text">✓ passed</span>'
    elif observed in _FAILED:
        status = '<span class="fail-text">✗ failed</span>'
    elif observed in _CANCELLED:
        status = "⊘ cancelled"
    else:
        status = escape(observed)
    if "url" in latest:
        status = f'<a href="{escape(latest["url"])}">{status}</a>'
    notes = [_when(latest["triggered_at"])]
    if latest.get("cached"):
        notes.append("cached, not reverified")
    if latest["carried_forward"]:
        notes.append("carried forward, unverified")
    return status + '<br><span class="sub">' + " &middot; ".join(notes) + "</span>"


def _lane_health(lane, report, *, window="current"):
    thresholds = report.get("health_thresholds") or health.ROLLING_DEFAULT_CONFIG["health_thresholds"]
    current = lane[window]
    if current is None:
        return {"level": "unavailable", "label": "Unavailable"}
    return health._health_signal([current["passed"], current["evaluated"]], thresholds,
                                 target=report["health_targets"]["rolling_ci"])


def _pr_health(pr, report, *, window="current"):
    stats = pr[window]
    return health._health_signal(
        [stats["initial_green"], stats["evaluated"]] if stats is not None else None,
        report["health_thresholds"], target=report["health_targets"]["pr_first_try"])


def _idle(lane):
    # Missing coverage is not evidence that no builds ran.
    return (lane["current"] is not None and not lane["current"]["evaluated"]
            and not lane.get("has_current_builds", False))


def _idle_since(lane, report):
    recent = lane["recent"]
    activity = lane.get("last_activity_at", recent[-1]["triggered_at"] if recent else None)
    if not activity:
        return "No evaluated builds in the last 7 days"
    day = activity[:10]
    label = _date(day)
    if day[:4] == report["current_dates"][-1][:4]:
        label = label.rsplit(", ", 1)[0]
    return f"idle since {label}"


def _overview_status(lane, report):
    current = _lane_health(lane, report)
    if _idle(lane):
        icon = ("🔴" if lane["recent"][-1]["initial"] == "failure" else "🟢") if lane["recent"] else "⚪"
        return f"{icon} Idle"
    if current["level"] == "red":
        prior = _lane_health(lane, report, window="prior")
        if prior["level"] == "red":
            return "🔴 Still red"
        if prior["level"] in ("green", "orange"):
            return "🟢→🔴 Turned red" if prior["level"] == "green" else "🟠→🔴 Turned red"
        return "🔴 Unhealthy"
    return current["label"]


def _lane_anchor(lane):
    return "lane-" + lane["id"]


def _overview_rate(period, *, current=False, idle=False):
    if period is None:
        return "Unavailable"
    if idle:
        return "<strong>No builds</strong>"
    tag = "strong" if current else "span"
    warning = (f' · {period["carried_forward"]} carried forward, unverified'
               if period["carried_forward"] else "")
    return (f'<{tag}>{_rate(period)}</{tag}> '
            f'<span class="sub">{period["passed"]}/{period["evaluated"]}{warning}</span>')


def _overview(report):
    def row(label, current, prior, anchor, status=None, idle=None):
        return ('<tr>' + (f'<td data-label="Status">{escape(status)}</td>' if status else "")
                + f'<th scope="row"><a href="#{escape(anchor)}">{escape(label)}</a></th>'
                f'<td data-label="Prior 7 days" class="period-prior">{_overview_rate(prior)}</td>'
                f'<td data-label="Change">{escape(idle) if idle else _change_cell(current, prior)}</td>'
                f'<td data-label="Last 7 days" class="period-current">{_overview_rate(current, current=True, idle=bool(idle))}</td></tr>')

    def table(body, *, heading):
        return ('<div class="scroll"><table class="summary overview-table"><thead><tr>'
                + f'<th>Status</th><th>{heading}</th>'
                + '<th class="period-prior">Prior 7 days</th><th>→ Change</th>'
                '<th class="period-current">Last 7 days</th></tr></thead><tbody>'
                + body + '</tbody></table></div>')

    groups = _delivery_groups(report["delivery"])
    main = [lane for group in groups for lane in group
            if not _is_release(lane)]
    releases = [lane for group in groups for lane in group if lane not in main]
    body = ""
    for label, lanes in (("Main", main), ("Release", releases),
                         ("Scheduled and outerloop", report["lower_cadence"])):
        if not lanes:
            continue
        body += f'<tr class="overview-group"><td colspan="5">{label}</td></tr>'
        body += "".join(row(lane["label"], lane["current"], lane["prior"], _lane_anchor(lane),
                            _overview_status(lane, report),
                            _idle_since(lane, report) if _idle(lane) else None) for lane in lanes)
    pr = report["pr_ci"]
    pr_rows = ""
    for label, key, failed in (("First try", "initial_green", "initial_failed"),
                               ("After reruns", "final_green", "final_failed")):
        periods = {name: _pr_rate_period(pr[name], key, failed) if pr[name] is not None else None
                   for name in ("current", "prior")}
        status = _pr_health(pr, report)["label"] if key == "initial_green" else "Not rated"
        pr_rows += row(label, periods["current"], periods["prior"], "lane-pr", status)
    return ('<section id="overview" data-ci-view="overview" aria-label="CI overview">'
            f'<p class="sub">First-try pass rate, prior 7 days ({_span(report["prior_dates"])}) → '
            f'last 7 days ({_span(report["current_dates"])}, today partial). '
            f'Targets: every watched workflow/pipeline {report["health_targets"]["rolling_ci"]}%; '
            f'PR first try {report["health_targets"]["pr_first_try"]}%. '
            'Click a lane or a tab for details.</p><h2>Rolling CI</h2>'
            + table(body, heading="Lane")
            + '<h3 class="pr-overview-heading">PR CI <span class="sub">all pull requests · after reruns not rated</span></h3>'
            + table(pr_rows, heading="Metric") + '</section>')


def _health_marker(lane, report):
    # Signal labels start with a colored emoji ("🔴 Unhealthy"); keep the word for screen
    # readers and hover so color is not the only cue.
    label = _overview_status(lane, report) if _idle(lane) else _lane_health(lane, report)["label"]
    icon, _, word = label.partition(" ")
    if not word:
        return ""
    return f'<span title="{escape(word)}" aria-hidden="true">{icon}</span><span class="sr">{escape(word)}: </span> '


def _table(lanes, report):
    rows = "".join(
        f'<tr id="{escape(_lane_anchor(lane))}"><th scope="row">' + _health_marker(lane, report)
        + (f'<a href="{escape(lane["url"])}">{escape(lane["label"])}</a>'
           if "url" in lane else escape(lane["label"])) + '</th>'
        f"<td data-label=\"Prior 7 days\" class=\"period-prior\">{_cell(lane['prior'])}</td>"
        f"<td data-label=\"Change\">{_change_cell(lane['current'], lane['prior'])}</td>"
        f"<td data-label=\"Last 7 days\" class=\"period-current\">{_cell(lane['current'])}</td>"
        f"<td data-label=\"Latest completed\">{_latest_cell(lane['latest'])}</td></tr>"
        for lane in lanes)
    return ('<div class="scroll"><table class="summary"><thead><tr><th>Lane</th>'
            f'<th>Prior 7 days<br><span class="sub">{_span(report["prior_dates"])}</span></th><th>→ Change</th>'
            f'<th>Last 7 days<br><span class="sub">{_span(report["current_dates"])}, today partial</span></th>'
            '<th>Latest completed<br><span class="sub">by trigger time</span></th>'
            '</tr></thead><tbody>' + rows + '</tbody></table></div>')


def _cards(lanes, report):
    cards = []
    for lane in lanes:
        recent = lane["recent"]
        builds = []
        for row in recent:
            passed = row["initial"] == "success"
            label = lane["label"] + ": " + (
                "Passed on first evaluated attempt" if passed else "Failed on first evaluated attempt")
            label += f' · triggered {row["triggered_at"]}'
            if row["cached"]:
                label += " · cached, not reverified"
            if row["carried_forward"]:
                label += " · carried forward, unverified"
            builds.append(
                f'<li><a class="run {"pass-text" if passed else "fail-text"}" '
                f'href="{escape(row["url"])}" aria-label="{escape(label)}" title="{escape(label)}">'
                f'<span aria-hidden="true">{"✓" if passed else "×"}</span></a></li>')
        coverage = lane["recent_coverage"]
        # Retained coverage usually reaches far beyond the 21-date chart window; name
        # both ranges so the chart start is not mistaken for where coverage begins.
        chart_dates = [row["date"] for row in lane["daily"]]
        history = (f'Retained coverage: {_span(coverage)} (UTC, through report cutoff).'
                   if coverage else "Retained coverage unavailable.")
        if chart_dates:
            history += (f' Chart window: {_span(chart_dates)} ({len(chart_dates)} UTC dates, '
                        'today partial).')
        warnings = []
        if coverage:
            end_day = dt.date.fromisoformat(report["current_dates"][-1])
            expected = _dates(end_day,
                              (end_day
                               - dt.date.fromisoformat(coverage[0])).days + 1)
            if set(expected) - set(coverage):
                warnings.append("Gaps in coverage; newer eligible builds may be missing.")
        if len(recent) < 10:
            noun = "build" if len(recent) == 1 else "builds"
            warnings.append(f'Limited history: only {len(recent)} eligible {noun} available.')
        warning = " ".join(warnings)
        current, prior = lane["current"], lane["prior"]
        latest = lane["latest"]
        # Failed counts and date spans live in hover titles, the chart values table
        # and "How to read this page".
        idle = _idle(lane) and "release/" in lane["label"]
        cards.append(
            f'<article class="lane-card{" idle-card" if idle else ""}" id="{escape(_lane_anchor(lane))}"><div class="card-head">'
            f'<h3>{_health_marker(lane, report)}{escape(lane["label"])}</h3>'
            f'<a href="{escape(lane["url"])}" aria-label="{escape(lane["label"])} pipeline">Pipeline ↗</a></div>'
            f'<p class="sub">Target: {report["health_targets"]["rolling_ci"]}%</p>'
            + (f'<p class="idle-status">{_overview_status(lane, report)} · {_idle_since(lane, report)}. '
               f'Latest completed outcome (separate): {_latest_cell(latest)}</p>' if idle else
               _metric_rows(current, prior, report)) +
            '<div class="runs-row">'
            f'<span class="sub" title="First evaluated attempt, oldest → newest by trigger time">'
            f'Latest {len(recent)} builds · Oldest → newest</span>'
            '<ol class="runs" aria-label="First evaluated attempt outcomes">' + "".join(builds) + '</ol>'
            '</div>'
            + (f'<p class="sub warn">{escape(warning)}</p>' if warning else "")
            + '<details class="notes"><summary>Build notes</summary>'
            '<p class="sub">Oldest → newest by trigger time. Pass/fail eligibility matches the rates; '
            'reruns do not erase initial failures. Includes covered retained history.</p>'
            f'<p class="sub">{escape(history)}</p>'
            f'<p class="sub">Latest completed outcome (separate): {_latest_cell(latest)}</p></details>'
            + ("" if idle else _daily_chart(lane, with_trend=True)
               + _lane_notes(lane) + _values_table(lane)) + '</article>')
    return '<div class="lane-cards">' + "".join(cards) + '</div>'


# Shared chart frame (SVG user units). Charts are drawn at their natural width on wide
# screens, so one unit is one CSS pixel and the 11px label size set in CSS matches the
# canvas text; on narrow screens the SVG scales down and CSS enlarges the labels.
_LEFT, _RIGHT, _TOP, _BOTTOM = 112, 688, 40, 240
# The viewBox drops the empty space left of the y-axis labels and above the plot.
_VIEW_LEFT, _VIEW_TOP, _VIEW_WIDTH = 60, 28, 700
# Horizontal date labels at 11px are about 6.2 units per character; keep a gap between them.
_TICK_CHAR_WIDTH, _TICK_GAP = 6.2, 12


def _view_box(bottom):
    """Viewbox from the top of the plot to just below the date labels under `bottom`."""
    return f"{_VIEW_LEFT} {_VIEW_TOP} {_VIEW_WIDTH} {bottom + 26 - _VIEW_TOP}"


def _y(rate):
    return _BOTTOM - (_BOTTOM - _TOP) * rate / 100


def _x(index, count):
    # Half a date of padding keeps endpoint dots, bars and today's band inside the axes.
    return _LEFT + (index + .5) * (_RIGHT - _LEFT) / max(1, count)


def _partial_bands(dates, partial_dates):
    width = (_RIGHT - _LEFT) / max(1, len(dates))
    return [f'<rect x="{_x(index, len(dates)) - width / 2}" y="{_TOP}" '
            f'width="{width}" height="{_BOTTOM - _TOP}" class="partial-date"/>'
            for index, date in enumerate(dates) if date in partial_dates]


def _date_axis(dates, partial_dates=(), *, bottom=_BOTTOM, tick_step=2):
    """Horizontal date labels, spaced so the longest one (a cross-year date) never overlaps."""
    parts = []
    labels = [_tick(day, dates) + ("*" if day in partial_dates else "") for day in dates]
    if labels:
        slot = (_RIGHT - _LEFT) / len(labels)
        longest = max(len(label) for label in labels) * _TICK_CHAR_WIDTH + _TICK_GAP
        tick_step = max(tick_step, math.ceil(longest / slot))
    ticks = sorted({*range(0, len(dates), tick_step), len(dates) - 1}) if dates else []
    # The final date is always labeled; drop the regular tick just before it if they would touch.
    if len(ticks) > 1 and (ticks[-1] - ticks[-2]) * slot < longest:
        del ticks[-2]
    for index in ticks:
        x = _x(index, len(dates))
        parts.append(f'<line x1="{x}" y1="{_TOP}" x2="{x}" y2="{bottom}" class="grid"/>'
                     f'<text x="{x}" y="{bottom + 18}" text-anchor="middle" class="date-tick">'
                     f'{labels[index]}</text>')
    return parts


def _rate_frame(dates, partial_dates=()):
    """Rate axes shared by delivery and PR charts."""
    parts = _partial_bands(dates, partial_dates)
    for rate in range(0, 101, 20):
        parts.append(f'<line x1="{_LEFT}" y1="{_y(rate)}" x2="{_RIGHT}" y2="{_y(rate)}" '
                     f'class="{"axis" if rate == 0 else "grid"}"/>'
                     f'<text x="{_LEFT - 8}" y="{_y(rate) + 5}" text-anchor="end">{rate}%</text>')
    return parts + _date_axis(dates, partial_dates)


def _rate_series(points, css, *, marker="circle", top=_TOP, bottom=_BOTTOM, halo=False):
    """points: (index, count, passed, evaluated, date, partial) with gaps as None."""
    lines, markers, previous, last = [], [], None, None
    for point in points:
        if point is None:
            previous = None
            continue
        index, count, passed, evaluated, date, partial = point
        x = _x(index, count)
        y = bottom - (bottom - top) * passed / evaluated
        if previous is not None:
            if halo:
                lines.append(f'<line x1="{previous[0]}" y1="{previous[1]}" x2="{x}" y2="{y}" '
                             'class="trend-halo" aria-hidden="true"/>')
            line_class = f"{css} overlay-trend" if halo else css
            lines.append(f'<line x1="{previous[0]}" y1="{previous[1]}" x2="{x}" y2="{y}" class="{line_class}"/>')
        title = (f'<title>{_date(date)}: {passed}/{evaluated} {100 * passed / evaluated:.1f}%'
                 f'{" (partial)" if partial else ""}</title>')
        classes = f'dot {css}{" hollow" if partial else ""}'
        if marker == "halo-circle":
            classes += " pr-initial"
        # Nested hollow outlines need actual clearance, not the filled-circle halo.
        partial_pr = partial and marker in ("halo-circle", "diamond")
        stroke = ' style="stroke-width:2"' if partial_pr else ""
        if marker == "diamond":
            radius = 6.5 if partial_pr else 6
            markers.append(f'<path d="M {x} {y - radius} L {x + radius} {y} L {x} {y + radius} L {x - radius} {y} Z" '
                           f'class="{classes}"{stroke}>{title}</path>')
        else:
            radius = 4 if halo else 2.5 if partial_pr else 4
            if halo:
                classes += " overlay-trend"
            point = f'<circle cx="{x}" cy="{y}" r="{radius}" class="{classes}"{stroke}>{title}</circle>'
            if halo:
                label = (f'Trailing 7-day window ending {_date(date)}: {passed}/{evaluated} passed, '
                         f'{100 * passed / evaluated:.1f}%{" (partial)" if partial else ""}')
                point = (f'<g tabindex="0" role="img" aria-label="{label}">'
                         f'<circle cx="{x}" cy="{y}" r="{radius}" class="trend-halo point-halo" aria-hidden="true"/>'
                         + point + '</g>')
            markers.append(point)
        previous = (x, y)
        last = (x, y, 100 * passed / evaluated, date)
    return lines, markers, last


def _endpoint_value(last):
    """Keep endpoint values in wrapping HTML, outside the scaled SVG plot."""
    if last is None:
        return "no evaluated windows"
    return f'latest plotted: <strong>{last[2]:.0f}%</strong> (window ending {_date(last[3])})'


def _values_table(lane):
    table = ('<details><summary>Chart values</summary><div class="scroll"><table>'
             '<caption>Daily outcomes</caption><tr><th>UTC date</th><th>Passed/evaluated &middot; rate</th></tr>')
    for row in lane["daily"]:
        table += (f'<tr><th scope="row">{_date(row["date"])}{" (partial)" if row["partial"] else ""}</th>'
                  f'<td>{_cell(row["outcome"])}</td></tr>')
    table += ('</table><table><caption>7-day pass rate</caption>'
              '<tr><th>Window ending</th><th>Passed/evaluated &middot; rate</th></tr>')
    for row in lane["trend"]:
        table += (f'<tr><th scope="row">{_date(row["date"])}{" (partial)" if row["partial"] else ""}</th>'
                  f'<td>{_cell(row["outcome"])}</td></tr>')
    return table + "</table></div></details>"


def _daily_chart(lane, *, with_trend=False):
    rows = lane["daily"]
    # Azure exposes builds rather than numbered reruns.
    failed_key = "failed on first try" if lane.get("rerun_tracking") == "tracked" else "failed"
    maximum = max((row["outcome"]["evaluated"] for row in rows if row["outcome"] is not None),
                  default=0) or 1
    # Round up to a 1/2/5 step so count labels stay integral and easy to scan.
    rough_step = max(1, maximum / 5)
    magnitude = 10 ** math.floor(math.log10(rough_step))
    step = next(factor * magnitude for factor in (1, 2, 5, 10)
                if factor * magnitude >= rough_step)
    maximum = math.ceil(maximum / step) * step
    dates = [row["date"] for row in rows]
    partial_dates = [row["date"] for row in rows if row["partial"]]
    rate_bottom = _BOTTOM
    volume_top, volume_bottom = 290, 350
    # Overlay the daily and seven-date rates on the identical fixed 0–100% axis.
    # Volume has its own aligned count scale, never a second percentage scale.
    trend_top, trend_bottom = _TOP, rate_bottom
    plot_bottom = volume_bottom
    svg = [f'<svg viewBox="{_view_box(plot_bottom)}" role="img" aria-label="{escape(lane["label"])}: '
           'daily outcomes, normalized passed and failed percentages with aligned evaluated build counts '
           + ('and separate 7-day first-try pass rate ' if with_trend else '')
           + 'per UTC date. Values are in the table below.">']
    pattern_id = "failed-" + re.sub(r"[^a-zA-Z0-9_-]", "-", lane.get("id", lane["label"]))
    svg.append(f'<defs><pattern id="{pattern_id}" width="8" height="8" patternUnits="userSpaceOnUse">'
               '<rect width="8" height="8" class="hatch-background"/>'
               '<path d="M-2 2L2-2M0 8L8 0M6 10L10 6" class="hatch-line"/>'
               '</pattern></defs>')
    svg += _partial_bands(dates, partial_dates)
    for rate in (0, 50, 100):
        y = rate_bottom - (rate_bottom - _TOP) * rate / 100
        svg.append(f'<line x1="{_LEFT}" y1="{y}" x2="{_RIGHT}" y2="{y}" class="grid"/>'
                   f'<text x="{_LEFT - 8}" y="{y + 5}" text-anchor="end">{rate}%</text>')
    svg.append(f'<text x="{_LEFT}" y="{volume_top - 12}" class="axis-title">Evaluated builds (lane scale)</text>')
    for count in (0, maximum):
        y = volume_bottom - (volume_bottom - volume_top) * count / maximum
        svg.append(f'<line x1="{_LEFT}" y1="{y}" x2="{_RIGHT}" y2="{y}" '
                   f'class="{"axis" if count == 0 else "grid"}"/>'
                   f'<text x="{_LEFT - 8}" y="{y + 5}" text-anchor="end">{count}</text>')
    width = min(64, (_RIGHT - _LEFT) / max(1, len(rows)) * .65)
    svg += _date_axis(dates, partial_dates, bottom=plot_bottom, tick_step=7 if with_trend else 2)
    for index, row in enumerate(rows):
        center = _x(index, len(rows))
        x = center - width / 2
        outcome = row["outcome"]
        if outcome is not None and outcome["evaluated"]:
            passed = (rate_bottom - _TOP) * outcome["passed"] / outcome["evaluated"]
            # The unrecovered PR segment includes canceled or unfinished reruns,
            # not just runs whose final conclusion was failure.
            recovered_count = outcome.get("recovered", 0)
            recovered = (rate_bottom - _TOP) * recovered_count / outcome["evaluated"]
            failed = (rate_bottom - _TOP) - passed - recovered
            recovered_text = f', {recovered_count} fixed by rerun' if "recovered" in outcome else ""
            opacity = min(1, .35 + .65 * outcome["evaluated"] / 10)
            volume = (volume_bottom - volume_top) * outcome["evaluated"] / maximum
            svg.extend([
                f'<g tabindex="0" role="img" aria-label="{_date(row["date"])}: '
                f'{outcome["passed"]}/{outcome["evaluated"]} passed, '
                f'{100 * outcome["passed"] / outcome["evaluated"]:.1f}%, '
                f'{outcome["failed"]} failed{recovered_text}{" (partial)" if row["partial"] else ""}">'
                f'<title>{_date(row["date"])}: {outcome["passed"]}/{outcome["evaluated"]} passed, '
                f'{outcome["failed"]} failed{recovered_text}{" (partial)" if row["partial"] else ""}</title>',
                f'<rect x="{x}" y="{rate_bottom - passed}" width="{width}" height="{passed}" '
                f'class="passed" fill-opacity="{opacity}"/>',
                *([f'<rect x="{x}" y="{rate_bottom - passed - recovered}" width="{width}" '
                   f'height="{recovered}" class="recovered" fill-opacity="{opacity}"/>']
                  if "recovered" in outcome else []),
                f'<rect x="{x}" y="{_TOP}" width="{width}" height="{failed}" '
                f'class="failed" style="fill:url(#{pattern_id})" fill-opacity="{opacity}"/>',
                f'<rect x="{x}" y="{_TOP}" width="{width}" height="{rate_bottom - _TOP}" class="bar-outline"/>',
                f'<rect x="{x}" y="{volume_bottom - volume}" width="{width}" height="{volume}" '
                'class="volume"/></g>'])
        else:
            label = "0 evaluated builds, N/A" if outcome is not None else "missing coverage"
            # A quiet day has no rate, so leave its rate slot blank instead of drawing
            # a "0" on the baseline that reads as a 0% day. The transparent hit area
            # keeps the date hoverable/focusable; the volume strip still shows 0.
            rate_mark = (f'<rect x="{x}" y="{_TOP}" width="{width}" height="{rate_bottom - _TOP}" '
                         'class="hit" fill="transparent"/>' if outcome is not None else
                         f'<text x="{center}" y="{rate_bottom - 5}" text-anchor="middle">?</text>')
            volume_mark = "0" if outcome is not None else "?"
            svg.append(f'<g tabindex="0" role="img" aria-label="{_date(row["date"])}: {label}">'
                       f'<title>{_date(row["date"])}: {label}</title>' + rate_mark
                       + f'<text x="{center}" y="{volume_bottom - 5}" text-anchor="middle">{volume_mark}</text></g>')
    trend_note = ""
    if with_trend:
        points = [(index, len(lane["trend"]), row["outcome"]["passed"],
                   row["outcome"]["evaluated"], row["date"], row["partial"])
                  if row["outcome"] is not None and row["outcome"]["evaluated"] else None
                  for index, row in enumerate(lane["trend"])]
        lines, markers, last = _rate_series(points, "trend", top=trend_top, bottom=trend_bottom, halo=True)
        svg += lines + markers
        trend_note = ('<p class="sub trend-text">Blue line = trailing 7-day ' + lane.get("trend_noun", "pass rate") + '; ' + _endpoint_value(last)
                      + '. Each point pools seven UTC dates, not the daily rate. '
                      'Gaps = no evaluated builds or missing coverage; hollow = includes today.</p>')
    svg.append("</svg>")
    window = (f' &middot; {_span(dates)} ({len(dates)} UTC dates, today partial)'
              if dates else "")
    caption = ('<strong>Daily rate + trailing 7-day trend</strong>' + window + ' &middot; volume below'
               if with_trend else
               '<strong>Daily outcomes and volume</strong> &middot; UTC dates &middot; '
               f'<span class="key passed"></span>passed <span class="key failed"></span>{failed_key}; '
               '100% stacks; fade by evaluated count (provisional: full opacity at 10 builds). '
               'Count is not statistical confidence. Hover/focus for counts; '
               'blank rate with 0 volume = no evaluated builds, ? = missing coverage; * today, partial')
    return ('<figure><figcaption>' + caption + '</figcaption><div class="chart">'
            + "".join(svg) + '</div>' + trend_note + '</figure>')


def _trend_chart(lane):
    rows = lane["trend"]
    svg = [f'<svg viewBox="{_view_box(_BOTTOM)}" role="img" aria-label="{escape(lane["label"])}: '
           '7-day first-try pass rate over 21 days. Gaps mean no evaluated builds or missing coverage. '
           'Values are in the table below.">']
    svg += _rate_frame([row["date"] for row in rows],
                       [row["date"] for row in rows if row["partial"]])
    points = [(index, len(rows), row["outcome"]["passed"], row["outcome"]["evaluated"],
               row["date"], row["partial"])
              if row["outcome"] is not None and row["outcome"]["evaluated"] else None
              for index, row in enumerate(rows)]
    lines, markers, last = _rate_series(points, "trend")
    svg += lines + markers + ["</svg>"]
    gaps = any(row["outcome"] is None or not row["outcome"]["evaluated"] for row in rows)
    return ('<figure><figcaption><strong>7-day pass rate</strong> &middot; UTC dates &middot; each point = first-try '
            'pass rate over the 7 days ending that date; hollow = includes today'
            + f'; <span class="trend-text">{_endpoint_value(last)}</span>'
            + ('; breaks = no evaluated builds or missing coverage, not 0%' if gaps else "") + '</figcaption>'
            '<div class="chart">' + "".join(svg) + '</div></figure>')


def _lane_notes(lane):
    notes = []
    reruns = lane["reruns"]
    if lane["rerun_tracking"] == "tracked" and reruns and reruns["rerun"]:
        notes.append(f'Last 7 days: {reruns["rerun"]} of {reruns["evaluated"]} builds rerun; '
                     f'{reruns["recovered"]} first-try failures later passed.')
    elif lane["rerun_tracking"] == "tracked" and reruns:
        notes.append("No reruns in the last 7 days.")
    evidence = lane["failure_evidence"]
    evidence_detail = (
        '<details><summary>Failed-build evidence</summary>'
        f'<p class="sub">Failed-build evidence in the last 7 days: {evidence["test"]["current"][0]} test, '
        f'{evidence["other"]["current"][0]} other (7 days before: '
        f'{evidence["test"]["prior"][0]} test, {evidence["other"]["prior"][0]} other). '
        '“Other” includes failures with unavailable test artifacts; '
        'it does not confirm a non-test cause.</p></details>' if evidence else "")
    return "".join(f'<p class="sub">{note}</p>' for note in notes) + evidence_detail


def _panels(lanes):
    result = []
    for lane in lanes:
        result.append(f'<article><h3>{escape(lane["label"])}</h3>'
                      + _daily_chart(lane) + _trend_chart(lane)
                      + _lane_notes(lane) + _values_table(lane) + '</article>')
    return '<div class="lane-panels">' + "".join(result) + '</div>'


def _delivery_groups(delivery):
    main = []
    releases = {}
    for provider in ("github-actions", "azure-devops"):
        for lane in delivery.get(provider, []):
            if not _is_release(lane):
                main.append(lane)
            else:
                # resolve_rolling_config labels releases as "GitHub CI — release/17.0"
                # or "AzDO internal — release/17.0"; pair matching branches only.
                branch = lane["label"].rsplit(" — ", 1)[-1]
                releases.setdefault(branch, []).append(lane)
    return ([main] if main else []) + [releases[branch] for branch in sorted(releases)]


def _has_displayed_builds(lane):
    """Whether any eligible build, evaluated or not, falls inside the chart window."""
    return lane["has_displayed_builds"]


def _visible_delivery_groups(delivery):
    # Every discovered release remains reachable from the overview, including idle lanes.
    return _delivery_groups(delivery), []


def displayed_delivery_lane_count(delivery):
    return sum(len(group) for group in _visible_delivery_groups(delivery)[0])


def _minutes(value):
    return "N/A" if value is None else f"{round(value)} min"


def _duration(sample):
    return f'{_minutes(sample["p50"])} / {_minutes(sample["p90"])}'


def _pr_rate_period(stats, key, failed_key):
    return {"passed": stats[key], "evaluated": stats["evaluated"],
            "failed": stats[failed_key], "carried_forward": 0,
            "rate": 100 * stats[key] / stats["evaluated"] if stats["evaluated"] else None}


def _pr_lane(pr):
    """Shape PR stats like a delivery lane so the shared card chart can draw them.

    Daily bars use first-try outcomes plus a "recovered" count (fixed by rerun);
    the overlay is the trailing seven-day first-try rate.
    """
    def outcome(stats):
        if stats is None:
            return None
        return _pr_rate_period(stats, "initial_green", "initial_failed") | {
            "recovered": stats["rerun_recovered"]}

    last = pr["trend"][-1]["date"] if pr["trend"] else None
    return {"label": "PR CI", "rerun_tracking": "tracked", "trend_noun": "first-try green rate",
            "daily": [{"date": row["date"], "partial": row["date"] == last,
                       "outcome": outcome(row["stats"])} for row in pr.get("daily", [])],
            "trend": [{"date": row["date"], "partial": row["date"] == last,
                       "outcome": outcome(row["stats"])} for row in pr["trend"]]}


def _pr_metric(pr, report, key, failed_key, noun):
    periods = {name: _pr_rate_period(pr[name], key, failed_key) if pr[name] is not None else None
               for name in ("current", "prior")}
    return _metric_rows(periods["current"], periods["prior"], report, noun=noun)


def _pr_section(pr, report):
    values = ('<details><summary>Chart values</summary><div class="scroll"><table>'
              '<caption>Daily outcomes</caption><tr><th>UTC date</th><th>Green on first try</th>'
              '<th>Fixed by rerun</th><th>Green after reruns</th></tr>')
    for point in pr.get("daily", []):
        stats = point["stats"]
        cells = ('<td colspan="3">Unavailable</td>' if stats is None else
                 f'<td>{_cell(_pr_rate_period(stats, "initial_green", "initial_failed"))}</td>'
                 f'<td>{stats["rerun_recovered"]}</td>'
                 f'<td>{_cell(_pr_rate_period(stats, "final_green", "final_failed"), passed_noun="green after reruns")}</td>')
        values += f'<tr><th scope="row">{_date(point["date"])}</th>{cells}</tr>'
    values += ('</table><table><caption>7-day windows</caption>'
               '<tr><th>Window ending</th><th>Green on first try</th><th>Green after reruns</th>'
               '<th>Fixed by rerun</th><th>Median / p90 duration</th></tr>')
    for point in pr["trend"]:
        stats = point["stats"]
        cells = ('<td colspan="4">Unavailable</td>' if stats is None else
                 f'<td>{_cell(_pr_rate_period(stats, "initial_green", "initial_failed"))}</td>'
                 f'<td>{_cell(_pr_rate_period(stats, "final_green", "final_failed"), passed_noun="green after reruns")}</td>'
                 f'<td>{stats["rerun_recovered"]}</td>'
                 f'<td>{_duration(stats["attempt_one_minutes"])}</td>')
        values += f'<tr><th scope="row">{_date(point["date"])}</th>{cells}</tr>'
    values += "</table></div></details>"
    details = ('<details><summary>Durations, exclusions and definitions</summary>'
               '<p>Runs are counted on their first attempt (success or failure only). "After reruns" keeps '
               'the same denominator; cancellations remain in the aggregate snapshot and are not failures. '
               'Non-evaluated outcomes stay outside rates. Durations use reliable first-attempt timings only. '
               'Reruns are observed; automatic versus manual is not established. '
               'Duration changes describe the median, without a significance claim.</p>'
               '<p>Selected exclusion categories (not a complete breakdown). '
               'Full exclusion breakdown remains in the private audit; '
               'awaiting-approval and incomplete counts are not displayed.</p>')
    for name, title in (("current", "Last 7 days"), ("prior", "7 days before")):
        stats = pr[name]
        if stats:
            details += f'<h4>{title}</h4><ul>'
            for label, key in (("Green on first try", "green_minutes"), ("Red on first try", "red_minutes"),
                               ("All first attempts", "attempt_one_minutes")):
                sample = stats[key]
                details += f'<li>{label}: median / p90 {_duration(sample)} (n={sample["n"]})</li>'
            details += (f'<li>Unreliable durations excluded: {stats["duration_unreliable"]}</li><li>'
                        + "; ".join(f'{escape(key)}: {value}'
                                    for key, value in stats["selected_exclusions"].items()) + "</li></ul>")
    details += "</details>"
    current = pr["current"]

    def fixed(stats):
        return "N/A" if stats is None else f'{stats["rerun_recovered"]}/{stats["initial_failed"]}'

    duration = ("Unavailable" if current is None else
                f'median {_minutes(current["attempt_one_minutes"]["p50"])} &middot; '
                f'p90 {_minutes(current["attempt_one_minutes"]["p90"])}')
    card = ('<div class="lane-cards pr-cards"><article class="lane-card pr-card" id="lane-pr"><div class="pr-summary"><div class="card-head">'
            '<h3>PR CI — all pull requests</h3>'
            f'<a href="{escape(pr.get("url", "#"))}" aria-label="PR CI workflow">Workflow ↗</a></div>'
            f'<p class="metric-label">First try · target {report["health_targets"]["pr_first_try"]}% · '
            f'{_pr_health(pr, report)["label"]}</p>'
            + _pr_metric(pr, report, "initial_green", "initial_failed", "passed on first try")
            + '<p class="metric-label">After reruns · not rated</p>'
            + _pr_metric(pr, report, "final_green", "final_failed", "green after reruns") +
            '<p class="metrics sub">'
            f'<span><span class="k">Fixed by rerun</span> 7d {fixed(current)}</span>'
            f'<span><span class="k">Duration</span> 7d {duration}</span></p>'
            + _daily_chart(_pr_lane(pr), with_trend=True)
            + values
            + '<details><summary>Comparison table</summary>' + _pr_summary_table(pr, report) + '</details>'
            + details + '</div></article></div>')
    return ('<section id="pr" data-ci-view="pr"><h2>PR CI</h2>'
            '<p class="sub legend">Pull-request runs, a separate population from rolling CI &middot; '
            '<span class="key passed"></span>green first try '
            '<span class="key recovered"></span>fixed by rerun '
            '<span class="key failed"></span>not recovered (daily share) &middot; '
            '<span class="key first-key"></span>7-day first-try rate</p>'
            + card + '</section>')


def _pr_summary_table(pr, report):
    windows = (("prior", "Prior 7 days"), ("current", "Last 7 days"))

    def row(label, cells, change):
        return (f'<tr><th scope="row">{label}</th>'
                + f'<td data-label="Prior 7 days">{cells[0]}</td>'
                + f'<td data-label="Change">{change}</td>'
                + f'<td data-label="Last 7 days" class="period-current">{cells[1]}</td>'
                + f'<td data-label="Latest completed">{_latest_cell(pr.get("latest"))}</td></tr>')

    rows = []
    for label, key, failed_key, noun in (
            ("Green on first try", "initial_green", "initial_failed", "passed on first try"),
            ("Green after reruns", "final_green", "final_failed", "green after reruns")):
        periods = [_pr_rate_period(pr[name], key, failed_key) if pr[name] is not None else None
                   for name, _ in windows]
        rows.append(row(label, [_cell(period, passed_noun=noun) for period in periods],
                        _change_cell(periods[1], periods[0])))
    recovery = [{"passed": pr[name]["rerun_recovered"], "evaluated": pr[name]["initial_failed"]}
                if pr[name] is not None else None for name, _ in windows]
    recovery_cells = []
    for period in recovery:
        if period is None:
            recovery_cells.append("Unavailable")
        else:
            rate = (f'{100 * period["passed"] / period["evaluated"]:.1f}%'
                    if period["evaluated"] else "N/A")
            recovery_cells.append(f'{period["passed"]}/{period["evaluated"]} &middot; '
                                  f'<strong>{rate}</strong><br><span class="sub">first-try failures</span>')
    rows.append(row("Recovered by rerun", recovery_cells, _change_cell(recovery[1], recovery[0])))
    durations = [pr[name]["attempt_one_minutes"] if pr[name] is not None else None
                 for name, _ in windows]
    current = durations[1]["p50"] if durations[1] is not None else None
    prior = durations[0]["p50"] if durations[0] is not None else None
    delta = current - prior if current is not None and prior is not None else None
    duration_change = ("—" if delta is None else "≈ flat" if abs(delta) < 2
                       else f"{delta:+.0f} min median")
    rows.append(row("Median / p90 duration",
                    [_duration(sample) if sample is not None else "Unavailable" for sample in durations],
                    f'<span class="sub">{duration_change}</span>'))
    return ('<div class="scroll"><table class="summary">'
            f'<caption>First try: target {report["health_targets"]["pr_first_try"]}% · '
            f'current status {_pr_health(pr, report)["label"]}. After reruns: not rated.</caption>'
            '<thead><tr><th scope="col">Metric</th>'
            f'<th scope="col">Prior 7 days<br><span class="sub">{_span(report["prior_dates"])}</span></th>'
            '<th scope="col">→ Change</th>'
            f'<th scope="col">Last 7 days<br><span class="sub">{_span(report["current_dates"])}, today partial</span></th>'
            '<th scope="col">Latest completed<br><span class="sub">separate observed outcome</span></th></tr></thead><tbody>'
            + "".join(rows) + '</tbody></table></div>')


def _how_to_read(report):
    coverage = report["release_coverage"]
    release = (f'Active releases ({health.ROLLING_DISPLAY_DAYS}-date activity discovery): GitHub '
               f'{", ".join(coverage["github-actions"]) or "none observed"}; Azure '
               f'{", ".join(coverage["azure-devops"]) or "none observed"}.'
               if coverage["status"] == "complete" else "Release coverage unavailable.")
    freshness = report["freshness"]
    reconciliation = freshness["last_full_reconciliation"]
    # Source state stores a full-refresh date ("2026-11-24"); older report
    # inputs can supply a timezone-qualified timestamp instead.
    if reconciliation is None:
        reconciliation_label = "Unavailable"
    elif not isinstance(reconciliation, str) or not reconciliation:
        raise ValueError("last full reconciliation must be an ISO date or timezone-qualified timestamp")
    else:
        reconciliation_label = (_date(reconciliation) if len(reconciliation) == 10
                                else _when(reconciliation))
    observations = ('<details><summary>Coverage and cached collection cutoffs</summary><div class="scroll"><table>'
                    '<tr><th>UTC date</th><th>Collection cutoff</th><th>Source freshness</th></tr>')
    for day in report["covered_dates"]:
        observed = freshness["collection_cutoffs"].get(day)
        cached = "Cached, not reverified" if day in freshness["cached_dates"] else "Refreshed"
        observations += f'<tr><th>{_date(day)}</th><td>{_when(observed)}</td><td>{cached}</td></tr>'
    observations += '</table></div></details>'
    return ('<details class="how section"><summary>How to read this page</summary><ul>'
            f'<li>Last 7 days: {_date(report["current_dates"][0])} through {_date(report["current_dates"][-1])} (UTC, today partial). '
            f'7 days before: {_date(report["prior_dates"][0])} through {_date(report["prior_dates"][-1])} (full UTC dates). '
            'Comparisons with the 7 days before are provisional until today ends.</li>'
            '<li>“11/43 &middot; 25.6%” means 11 of 43 evaluated builds passed on their first try. '
            'GitHub uses the first completed success/failure attempt; Azure counts succeeded and '
            'partially succeeded as green. Separately queued Azure retries are distinct builds.</li>'
            '<li>Change is shown in color only when it meets the report’s meaningful-change threshold: '
            'non-overlapping 95% Wilson intervals, or a change of at least 10 percentage points '
            'and at least 3 builds difference from the prior rate applied to the current population '
            '(rounded to a whole build); '
            'otherwise it is “≈ flat” with the raw point difference.</li>'
            '<li>Statuses are observed during collection, not reconstructed at T. Collection cutoffs are not '
            'precise observation times. Latest completed runs are ordered by creation/queue time; '
            'update timestamps are not precise completion times.</li>'
            '<li>Empty covered windows are 0/0 N/A; no evaluated builds or missing coverage '
            'produce trend gaps, never 0%.</li>'
            f'<li>Targets: every watched workflow/pipeline {report["health_targets"]["rolling_ci"]}%; '
            f'PR CI first try {report["health_targets"]["pr_first_try"]}%. '
            f'Red is below {report["health_thresholds"]["orange"]}% of target; orange is from '
            f'{report["health_thresholds"]["orange"]}% to below {report["health_thresholds"]["green"]}% '
            f'of target; green is {report["health_thresholds"]["green"]}% of target or above. '
            'PR after-rerun rate is not rated. Health uses unrounded rates, not trend direction.</li>'
            '<li>The overview compares the same health thresholds in each seven-day window. '
            'Turned red means a previously green or watch lane is now red; Still red means both are red. '
            'Unknown or empty prior windows cannot establish a transition. Idle means no evaluated builds '
            'in the current covered window; its color reflects the last evaluated outcome, if known.</li>'
            '<li>Azure rerun/recovery relationships are not tracked; separately queued builds remain distinct.</li>'
            '<li>GitHub workflow/run and approved Azure pipeline/build landing-page links are included. '
            'Links are constructed from validated identities, never copied from raw evidence. '
            'Detailed failure evidence stays in the private audit.</li>'
            f'<li>{escape(release)}</li>'
            f'<li>Refresh: {escape(freshness["mode"])}. Cached dates: {len(freshness["cached_dates"])}; '
            f'last full reconciliation: {reconciliation_label}.</li>'
            '<li>CI Insights is supplemental only. Provider listings and validated attempt/evidence records '
            'are authoritative. This page exposes aggregates only; private records, logs and URLs remain private.</li>'
            '</ul>' + observations + '</details>')


def _coverage_notice(report):
    warnings = _coverage_warnings(report)
    return ('<aside aria-label="Coverage and freshness warnings"><ul>'
            + "".join(f'<li>{escape(warning)}</li>' for warning in warnings) + '</ul></aside>'
            if warnings else "")


def _coverage_warnings(report):
    warnings = []
    needed = set(_dates(dt.date.fromisoformat(report["current_dates"][-1]), 27))
    for label, covered in (("Delivery", report["covered_dates"]), ("PR", report["pr_covered_dates"])):
        missing = needed - set(covered)
        if missing:
            warnings.append(f'{label}: {len(missing)} missing dates in the chart/comparison coverage; '
                            'unavailable values are not zero.')
    if report["release_coverage"]["status"] != "complete":
        warnings.append("Release coverage unavailable.")
    freshness = report["freshness"]
    cutoffs = [value for value in freshness["collection_cutoffs"].values() if value]
    if cutoffs:
        latest_collection_cutoff = max(health._parse(value) for value in cutoffs)
        report_cutoff = health._parse(report["cutoff"])
        if latest_collection_cutoff < report_cutoff:
            warnings.append(
                "Data freshness lag: the latest collection cutoff is "
                f"{_plain_when(latest_collection_cutoff.isoformat())}, "
                "before the report cutoff "
                f"{_plain_when(report_cutoff.isoformat())}; "
                "later activity may be absent.")
    return warnings


_PAGE_HEAD = '''<!doctype html>
<html lang="en"><head><meta charset="utf-8"><meta name="viewport" content="width=device-width, initial-scale=1">
<title>Aspire CI health</title>
<style>
:root {color-scheme:light; --bg:#fff; --ink:#1f2328; --muted:#59636e; --border:#d1d9e0; --subtle:#f6f8fa; --subtle-border:#8c959f; --pass:#1a7f37; --fail:#cf222e; --trend:#164b92; --final:#0550ae; --recovered:#1b7c83; --link:#0969da; --mono:ui-monospace,SFMono-Regular,Menlo,Consolas,monospace}
/* Type scale matches the Aspire Team App canvas, which embeds lane pages: 13px text, 11-11.5px notes and
   captions, 10px chart labels. Numbers use the monospace font, as the canvas does for its values. */
body {background:var(--bg); color:var(--ink); font:13px/1.5 var(--font-sans,system-ui,sans-serif); max-width:1020px; margin:auto; padding:1rem 1.5rem}
h1 {margin:.2rem 0; font-size:17px} h2 {margin:.6rem 0 .2rem; font-size:15px} h3 {margin:0 0 .5rem; font-size:13px}
.meta, .sub, figcaption, summary {color:var(--muted); font-size:11px}
figcaption, .legend {color:var(--ink); font-size:11.5px} figcaption strong {font-weight:600}
header {display:flex; flex-wrap:wrap; align-items:baseline; column-gap:1rem} header .meta {margin:0}
.ci-tabs {display:flex; border-bottom:1px solid var(--border); margin:1rem 0 .2rem}
.ci-tabs a {padding:.4rem .9rem; font-size:12.5px; color:var(--muted); text-decoration:none; font-weight:600; border-bottom:2px solid transparent}
.ci-tabs a[aria-current="page"] {color:var(--ink); border-bottom-color:#fd8c73}
[hidden] {display:none !important}
.overview-table th,.overview-table td {vertical-align:middle}
#overview {margin:.6rem 0} #overview > p {margin:.6rem 0 .4rem}
#overview h2 {font-size:15px; margin:.4rem 0 .3rem}
.overview-table td[data-label="Status"], .overview-table td[data-label="Change"] {font-size:12px}
.overview-group td {background:var(--bg); border:0; font-size:11px; font-weight:600; color:var(--muted); padding-top:.7rem}
.period-prior {color:var(--muted)} .period-current {background:var(--subtle)}
.pr-overview-heading {margin:1rem 0 .3rem} .pr-overview-heading .sub {font-weight:400}
.red-badge {color:var(--fail); border:1px solid var(--fail); border-radius:1rem; padding:0 .4rem; font-size:11px}
table {border-collapse:collapse; width:100%; font-size:12.5px} caption {text-align:left; font-weight:600; padding:.5rem 0}
th,td {padding:.35rem .6rem; border:1px solid var(--border); text-align:left; vertical-align:top}
.summary strong {font-size:14px}
.pass-text {color:var(--pass)} .fail-text {color:var(--fail)}
.trend-text {color:var(--trend)}
.failed-count {color:var(--ink); font-size:12px}
.sr {position:absolute; width:1px; height:1px; overflow:hidden; clip:rect(0 0 0 0); white-space:nowrap}
section,details {margin:1rem 0} article {border:1px solid var(--border); padding:.8rem 1rem; border-radius:.5rem}
figure {margin:.4rem 0 .8rem} figcaption {margin-bottom:.2rem}
.lane-panels {display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:1rem; margin:1rem 0}
.lane-panels > article {min-width:0; margin:0; overflow-wrap:anywhere}
.lane-cards {display:grid; grid-template-columns:repeat(2,minmax(0,1fr)); gap:1rem; margin:1rem 0}
.lane-card {min-width:0; overflow-wrap:anywhere}
.pr-cards {grid-template-columns:1fr}

.pr-summary {min-width:0}
.lane-card .chart svg {min-width:0}
.card-head, .runs-head {display:flex; justify-content:space-between; gap:.75rem; flex-wrap:wrap}
.card-head a {font-size:12px; font-weight:600}
.metrics {display:flex; flex-wrap:wrap; column-gap:1.2rem; row-gap:.2rem; margin:.3rem 0}
.metrics .k {color:var(--muted); font-size:11px; font-weight:600}
.metrics strong {font-size:15px}
.runs-row {display:flex; align-items:center; gap:.6rem; flex-wrap:wrap}
.runs {display:flex; flex-wrap:wrap; gap:.3rem; list-style:none; padding:0; margin:.2rem 0}
.notes {margin:.2rem 0} .notes p {margin:.2rem 0} .warn {margin:.2rem 0}
.legend {margin:.2rem 0}
.run {display:inline-flex; align-items:center; justify-content:center; width:18px; height:18px; font-size:11px;
 border:1px solid currentColor; border-radius:.3rem; text-decoration:none; font-weight:700}
aside {border-left:4px solid var(--muted); padding:.1rem .7rem; margin:1rem 0; font-size:12px}
@media (max-width:900px) {.lane-panels, .lane-cards {grid-template-columns:1fr}}
.scroll {overflow:auto} summary {cursor:pointer; padding:.3rem 0}
details.section > summary {color:var(--ink); font-size:13px; font-weight:600} :focus-visible {outline:3px solid var(--ink); outline-offset:3px}
.chart {overflow-x:auto}
.chart svg {display:block; width:100%; max-width:700px; min-width:480px; height:auto}
svg text {fill:var(--ink); font-family:var(--mono); font-size:10px}
svg .axis-title {fill:var(--muted); font-family:inherit}
@media (max-width:600px) {svg text {font-size:15px} body {padding:.75rem}
 /* Summary tables become one card per row on phones instead of a sideways-scrolling grid. */
 .summary thead {position:absolute; width:1px; height:1px; overflow:hidden; clip:rect(0 0 0 0)}
 .summary, .summary tbody {display:block}
 .summary tr {display:grid; grid-template-columns:repeat(3,minmax(0,1fr)); border:1px solid var(--border); border-radius:.4rem; margin:.6rem 0}
 .summary th, .summary td {display:block; border:0; padding:.35rem .5rem} .summary th {grid-column:1 / -1}
 .summary td:nth-of-type(5) {grid-column:span 2}
 .summary td[data-label]::before {content:attr(data-label); display:block; color:var(--muted); font-size:11px}}
@media (max-width:600px) {
 .ci-tabs a {padding:.45rem .9rem}
 .overview-table td[data-label="Status"] {grid-column:1 / -1; padding-bottom:0}
 .overview-table td[data-label="Status"]::before {display:none}
 .overview-group td {grid-column:1 / -1}
 .summary td[data-label="Latest completed"] {grid-column:1 / -1}
 .summary td {overflow-wrap:anywhere}}
.passed {fill:var(--pass); background:var(--pass)} .failed {fill:var(--fail); background:var(--fail)}
.recovered {fill:var(--recovered); background:var(--recovered)}
svg rect.recovered {stroke:var(--recovered); stroke-width:1}
.metric-label {font-weight:600; min-width:6.5rem; font-size:12px}
.metrics.sub .k {text-transform:none}
p.metric-label {margin:.5rem 0 0}
.card-metrics {display:flex; flex-wrap:nowrap; gap:.4rem; align-items:stretch}
.metric-box {display:flex; flex-direction:column; flex:1 1 0; min-width:0; border:1px solid var(--border); border-radius:8px; padding:.35rem .7rem}
.metric-box .k {font-size:10px; font-weight:600; color:var(--muted)} .metric-box strong {font-family:var(--mono); font-weight:600; font-size:14px}
.metric-current {background:var(--subtle); border-color:var(--subtle-border)} .metric-current strong {font-size:16px}
.metric-arrow {display:flex; flex-direction:column; justify-content:center; text-align:center; font-size:11px; max-width:6.5rem}
.metric-arrow strong {font-size:11px}
@media (max-width:600px) {.metric-box {padding:.25rem .4rem} .metric-current strong {font-size:15px} .metric-arrow {max-width:4.8rem; font-size:10.5px}}
/* Keep segment boundaries legible even when low-count fills fade. */
svg rect.passed {stroke:var(--pass); stroke-width:1}
svg rect.failed {stroke:var(--fail); stroke-width:1}
.hatch-background {fill:var(--fail)} .hatch-line {stroke:var(--bg); stroke-opacity:.7; stroke-width:2}
.key.failed {background:repeating-linear-gradient(135deg,var(--fail) 0 3px,var(--bg) 3px 4px)}
.trend {stroke:var(--trend); stroke-width:2} .dot.trend {fill:var(--trend)}
.trend-halo {fill:none; stroke:var(--bg); stroke-width:6; stroke-linejoin:round}
.trend-halo.point-halo {stroke-width:3}
/* Charts draw at one unit per CSS pixel on wide screens: a 3px line with 4px-radius points. */
.overlay-trend {stroke-width:3}
.dot.overlay-trend {stroke-width:1}
.dot.overlay-trend.hollow {stroke-width:1.5}
.final-trend {stroke:var(--final); stroke-width:2; stroke-dasharray:6 3} .dot.final-trend {fill:var(--final); stroke-dasharray:none}
.dot.pr-initial {stroke:var(--bg); stroke-width:1.5}
.dot.pr-initial.hollow {stroke:var(--trend)}
.dot.hollow {fill:var(--bg); stroke-width:2}
.axis {stroke:var(--muted)} .grid {stroke:var(--border)}
.partial-date {fill:currentColor; opacity:.07}
.empty-date {fill:var(--muted)}
.bar-outline {fill:none; stroke:var(--ink); stroke-width:.8}
.volume {fill:var(--muted)}
.key {display:inline-block; width:.8rem; height:.8rem; margin:0 .25rem 0 .4rem; vertical-align:-1px}
.final-key {background:var(--final); transform:rotate(45deg)}
.first-key {background:var(--trend); border-radius:50%; width:8px; height:8px; vertical-align:0}
a {color:var(--link); text-decoration:none} a:hover {text-decoration:underline}
p.trend-text {color:var(--muted)}
</style></head>'''

_LOCAL_TIME_SCRIPT = '''<script>
// Localize timestamp labels only; datetime attributes and UTC day/window labels stay unchanged.
if (typeof Intl !== "undefined" && typeof Intl.DateTimeFormat === "function") {
    const formatter = new Intl.DateTimeFormat("en-US", {
        year: "numeric", month: "short", day: "numeric",
        hour: "numeric", minute: "2-digit", hour12: true, timeZoneName: "short"
    });
    for (const element of document.querySelectorAll("time[data-local-time]")) {
        const timestamp = new Date(element.getAttribute("datetime"));
        element.title = element.textContent;
        element.textContent = formatter.format(timestamp) + " (local)";
    }
    const zone = document.getElementById("time-zone");
    if (zone) zone.textContent =
        "Timestamps shown in your local time (" + formatter.resolvedOptions().timeZone +
        "); day buckets, windows and chart axes remain UTC.";
}
</script>'''


def render_html(report):
    delivery_groups = _delivery_groups(report["delivery"])
    main_groups = [group for group in delivery_groups
                   if not _is_release(group[0])]
    release_groups = [group for group in delivery_groups if group not in main_groups]
    tabs = ('<nav class="ci-tabs" aria-label="Show CI">'
            + "".join(f'<a href="#{key}" data-ci-tab="{key}">{label}</a>'
                      for key, label in (("overview", "Overview"), ("main", "Main"),
                                         ("release", "Release"), ("pr", "PR"))) + '</nav>')
    sections = ('<section id="rolling" data-ci-view="main release"><h2>Rolling CI</h2>'
                '<p class="sub legend"><span class="key passed"></span>passed '
                '<span class="key failed"></span>failed (daily share) &middot; '
                '<span class="key first-key"></span>7-day first-try rate &middot; '
                'fainter = fewer builds &middot; blank rate/0 volume = no builds, ? = missing &middot; * today, partial</p>'
                + '<div id="main" data-ci-view="main">'
                + "".join(_cards(group, report) for group in main_groups) + '</div>'
                + '<div id="release" data-ci-view="release">'
                + "".join(_cards(group, report) for group in release_groups)
                + '<p class="sub">Discovered release lanes only; idle lanes retain their last outcomes.</p></div></section>')
    red_count = sum(_lane_health(lane, report)["level"] == "red"
                    or (_idle(lane) and bool(lane["recent"]) and lane["recent"][-1]["initial"] == "failure")
                    for lane in report["lower_cadence"])
    lower_badge = (f' <span class="red-badge">{red_count} red</span>' if red_count else "")
    return (_PAGE_HEAD + '''<body><main><header><h1>Aspire CI health</h1>'''
            + f'<p class="meta">Data as of {_when(report["cutoff"])} &middot; rendered {_when(report["rendered_at"])}</p>'
            + '<p class="meta" id="time-zone">Timestamps shown in UTC; day buckets, windows and chart axes remain UTC.</p>'
            + '</header>' + tabs + _overview(report) + _coverage_notice(report) + sections
            + '<details class="section" data-ci-view="main"><summary>Lower-cadence checks (scheduled and outerloop)'
            + lower_badge + '</summary>'
            + _table(report["lower_cadence"], report)
            + _cards([dict(lane, id=lane["id"] + "-chart") for lane in report["lower_cadence"]], report) + '</details>'
            + _pr_section(report["pr_ci"], report)
            + _how_to_read(report)
            + '<footer>' + (f'<p class="sub"><a href="{escape(report["data_path"])}">Download data (JSON)</a></p>'
                            if "data_path" in report else "")
            + '</footer></main>' + _LOCAL_TIME_SCRIPT + '''<script>
// All sections remain available without JavaScript; hash links select and reveal details.
const tabs = [...document.querySelectorAll("[data-ci-tab]")];
function selectView() {
    const id = location.hash.slice(1);
    const target = document.getElementById(id);
    const panel = target?.closest("[data-ci-view]");
    const view = ["overview", "main", "release", "pr"].includes(id) ? id :
        panel?.dataset.ciView.split(" ")[0] || "overview";
    for (const element of document.querySelectorAll("[data-ci-view]")) {
        element.hidden = !element.dataset.ciView.split(" ").includes(view);
    }
    for (const tab of tabs) {
        if (tab.dataset.ciTab === view) tab.setAttribute("aria-current", "page");
        else tab.removeAttribute("aria-current");
    }
    if (target && !tabs.some(tab => tab.dataset.ciTab === id)) {
        let parent = target.parentElement;
        while (parent) {
            if (parent.tagName === "DETAILS") parent.open = true;
            parent = parent.parentElement;
        }
        target.scrollIntoView({block: "start"});
    }
}
addEventListener("hashchange", selectView);
selectView();
</script></body></html>''')


def render_lane_html(report, lane_id):
    """Render one lane's card as its own page, for hosts that show it under their own
    lane table. Uses the report's styles, so the card looks the same as on the full page.
    """
    if lane_id == "github-pr-ci":
        body = _pr_section(report["pr_ci"], report)
    else:
        lanes = [lane for provider in ("github-actions", "azure-devops")
                 for lane in report["delivery"].get(provider, [])] + list(report["lower_cadence"])
        lane = next((lane for lane in lanes if lane["id"] == lane_id), None)
        if lane is None:
            raise KeyError(f"unknown lane {lane_id!r}")
        body = _cards([lane], report)
    return (_PAGE_HEAD.replace("<title>Aspire CI health</title>", f"<title>{escape(lane_id)}</title>")
            # One card per page, so it takes the full width instead of half of the report's two-column grid.
            # Charts scale their text with their width, so keep them at the full report's size.
            + '<body class="lane-page"><style>body.lane-page {max-width:none; margin:0; padding:.25rem .75rem}'
            + ' .lane-page .lane-cards, .lane-page .lane-panels {grid-template-columns:1fr}'
            + ' .lane-page .chart svg {max-width:760px}'
            # The host shows this page under the lane's own row, which already names the
            # lane and shows its color, so the card and section titles would repeat it.
            + ' .lane-page .card-head h3, .lane-page section > h2 {display:none}'
            # The lane row also shows the latest first tries, each linked to its run.
            + ' .lane-page .runs-row {display:none}'
            + ' .lane-page .card-head {justify-content:flex-end}</style>'
            + '<main>' + body + '</main>' + _LOCAL_TIME_SCRIPT + '</body></html>')


_TONES = {"red": "danger", "orange": "warning", "green": "success"}


def _tone(signal):
    return _TONES.get(signal["level"], "none")


def _status_word(label):
    # Signal labels lead with a colored emoji ("🔴 Unhealthy"); the canvas shows its own dot.
    return label.split(" ", 1)[1] if " " in label else label


def _daily(lane):
    # No coverage is different from a covered day with zero runs.
    rows = []
    for day in lane.get("daily", [])[-14:]:
        outcome = day["outcome"]
        rows.append({"date": day["date"], "passed": outcome["passed"] if outcome is not None else None,
                     "failed": outcome["failed"] if outcome is not None else None,
                     "partial": day.get("partial", False)})
    return rows


def _runs(lane, count=10):
    # Latest first-try outcomes, oldest first: {"initial": "failure", "at": "...", "url": "..."}.
    return [{"initial": run.get("initial"), "at": run.get("triggered_at"), "url": run.get("url")}
            for run in lane.get("recent", [])[-count:]]


def lane_statuses(report):
    """One status per lane for consumers that draw their own views of the report.

    The tone and label use the same rules as the HTML overview, including idle lanes,
    whose tone follows their last first-try outcome, so every view agrees.
    """
    groups = _delivery_groups(report["delivery"])
    main = [lane for group in groups for lane in group
            if not _is_release(lane)]
    releases = [lane for group in groups for lane in group if lane not in main]
    statuses = []
    for group, lanes in (("Main", main), ("Release", releases),
                         ("Scheduled and outerloop", report["lower_cadence"])):
        for lane in lanes:
            idle = _idle(lane)
            current = _lane_health(lane, report)
            prior = _lane_health(lane, report, window="prior")
            if idle:
                last = lane["recent"][-1]["initial"] if lane["recent"] else None
                tone = {"failure": "danger", "success": "success"}.get(last, "none")
            else:
                tone = _tone(current)
            statuses.append({
                "id": lane["id"], "label": lane["label"], "group": group,
                **({"critical": lane["critical"]} if "critical" in lane else {}),
                "url": lane.get("url"), "anchor": _lane_anchor(lane),
                "tone": tone, "priorTone": _tone(prior),
                "status": _status_word(_overview_status(lane, report)),
                "idle": _idle_since(lane, report) if idle else None,
                "current": lane["current"], "prior": lane["prior"], "last48h": lane.get("last_48h"),
                "daily": _daily(lane), "runs": _runs(lane),
            })
    pr = report["pr_ci"]
    pr_current = _pr_health(pr, report)
    statuses.append({
        "id": "github-pr-ci", "label": "PR CI — first try", "group": "PR CI", "critical": False,
        "url": pr.get("url"), "anchor": "lane-pr",
        "tone": _tone(pr_current), "priorTone": _tone(_pr_health(pr, report, window="prior")),
        "status": _status_word(pr_current["label"]), "idle": None,
        "current": _pr_rate_period(pr["current"], "initial_green", "initial_failed") if pr["current"] else None,
        "prior": _pr_rate_period(pr["prior"], "initial_green", "initial_failed") if pr["prior"] else None,
        "last48h": (_pr_rate_period(pr["last_48h"], "initial_green", "initial_failed")
                    if pr.get("last_48h") else None),
        "target": report["health_targets"]["pr_first_try"],
        # The same rule as _health_signal: green from this share of the target, orange from the next.
        "greenFrom": report["health_targets"]["pr_first_try"] * report["health_thresholds"]["green"] / 100,
        "orangeFrom": report["health_targets"]["pr_first_try"] * report["health_thresholds"]["orange"] / 100,
        "afterReruns": pr["current"]["final_green"] if pr["current"] else None,
        # Consecutive PR runs belong to different pull requests, so a run strip would mislead.
        "daily": [], "runs": [],
    })
    return statuses
