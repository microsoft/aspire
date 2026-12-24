"""Read the GitHub Actions API with the active canvas account credentials."""

import json
import re
import subprocess
import urllib.error
import urllib.parse
import urllib.request


_API = "https://api.github.com"
_MAX_RESPONSE_BYTES = 64 * 1024 * 1024
_MAX_ARTIFACT_BYTES = 250 * 1024 * 1024


class _SafeRedirect(urllib.request.HTTPRedirectHandler):
    def redirect_request(self, request, fp, code, message, headers, new_url):
        target = urllib.parse.urlsplit(new_url)
        if target.scheme != "https" or not target.hostname or target.username or target.password:
            raise ValueError("GitHub redirected to an unsafe URL")
        redirected = super().redirect_request(request, fp, code, message, headers, new_url)
        if redirected:
            redirected.remove_header("Authorization")
        return redirected


def _arguments(command, repository):
    if command[:2] != ["gh", "api"]:
        raise ValueError("unsupported GitHub collection command")
    endpoint = None
    fields = []
    paginate = slurp = False
    args = iter(command[2:])
    for arg in args:
        if arg == "--paginate":
            paginate = True
        elif arg == "--slurp":
            slurp = True
        elif arg == "--allow-escape-sequences":
            continue
        elif arg == "-X":
            if next(args, None) != "GET":
                raise ValueError("GitHub collection requires GET")
        elif arg == "-f":
            name, separator, value = (next(args, "")).partition("=")
            if not separator:
                raise ValueError("invalid GitHub query field")
            fields.append((name, value))
        elif arg.startswith("/") and endpoint is None:
            endpoint = arg
        else:
            raise ValueError("unsupported GitHub collection option")
    if endpoint is None or slurp != paginate:
        raise ValueError("invalid GitHub collection request")
    parts = urllib.parse.urlsplit(endpoint)
    if (parts.scheme or parts.netloc or parts.fragment
            or not parts.path.startswith(f"/repos/{repository}/")
            or any(part in (".", "..") for part in parts.path.split("/"))):
        raise ValueError("GitHub collection request is outside the configured repository")
    query = urllib.parse.parse_qsl(parts.query, keep_blank_values=True) + fields
    return _API + parts.path + ("?" + urllib.parse.urlencode(query) if query else ""), paginate


def _next_page(header, expected_path):
    endpoint = expected_path.split("/", 4)[4]
    for entry in (header or "").split(","):
        match = re.match(r'\s*<([^>]+)>\s*;\s*rel="([^"]+)"', entry)
        if match and "next" in match.group(2).split():
            url = urllib.parse.urlsplit(match.group(1))
            if (url.scheme != "https" or url.hostname != "api.github.com"
                    or url.port not in (None, 443) or url.username or url.password
                    or url.fragment
                    or (url.path != expected_path
                        and not re.fullmatch(r"/repositories/[0-9]+/" + re.escape(endpoint), url.path))):
                raise ValueError("GitHub pagination returned an unsafe URL")
            # GitHub can return /repositories/696529789/actions/runs?page=2.
            # Use its query, not its repository ID, to keep the request scoped.
            return urllib.parse.urlunsplit(("https", "api.github.com", expected_path, url.query, ""))
    return None


def _read(response, limit):
    data = response.read(limit + 1)
    if len(data) > limit:
        raise ValueError("GitHub response exceeds the collection size limit")
    return data


class GitHubClient:
    def __init__(self, repository, tokens, *, opener=None):
        if not tokens or any(not isinstance(token, str) or not token for token in tokens):
            raise ValueError("An active GitHub account is required for CI collection.")
        self.repository = repository
        self.tokens = tuple(tokens)
        self.opener = opener or urllib.request.build_opener(_SafeRedirect())

    def run(self, command, *, timeout, text=True, stdout=None, **kwargs):
        url, paginate = _arguments(command, self.repository)
        expected_path = urllib.parse.urlsplit(url).path
        pages = []
        seen = set()
        total_bytes = 0
        while url:
            if url in seen:
                raise ValueError("GitHub pagination repeated a page")
            seen.add(url)
            response = None
            last_error = None
            for token in self.tokens:
                request = urllib.request.Request(url, headers={
                    "Authorization": f"Bearer {token}",
                    "Accept": "application/vnd.github+json",
                    "User-Agent": "aspire-team-app-canvas",
                })
                try:
                    response = self.opener.open(request, timeout=timeout)
                    break
                except urllib.error.HTTPError as error:
                    last_error = (error.code, dict(error.headers or {}))
                    error.close()
                    if error.code not in (401, 403, 404):
                        break
                except urllib.error.URLError:
                    return subprocess.CompletedProcess(command, 1, "" if text else b"",
                                                       "connection aborted while connecting to GitHub")
                except TimeoutError:
                    raise subprocess.TimeoutExpired(command, timeout) from None
            if response is None:
                status, headers = last_error
                headers = {name.lower(): value for name, value in headers.items()}
                detail = f"GitHub API HTTP {status}"
                retry_after = headers.get("retry-after")
                if headers.get("x-ratelimit-remaining") == "0":
                    detail += ": API rate limit exceeded"
                elif status == 403 and retry_after:
                    detail += ": secondary rate limit"
                if retry_after and re.fullmatch(r"\d+", retry_after):
                    detail += f"; Retry-After: {retry_after}"
                return subprocess.CompletedProcess(command, 1, "" if text else b"", detail)
            with response:
                body = _read(response, _MAX_ARTIFACT_BYTES if stdout is not None else _MAX_RESPONSE_BYTES)
                next_url = _next_page(response.headers.get("Link"), expected_path) if paginate else None
            if paginate:
                total_bytes += len(body)
                if total_bytes > _MAX_RESPONSE_BYTES:
                    raise ValueError("GitHub paginated response exceeds the collection size limit")
                pages.append(json.loads(body))
                url = next_url
            else:
                if stdout is not None:
                    stdout.write(body)
                    return subprocess.CompletedProcess(command, 0)
                return subprocess.CompletedProcess(command, 0, body.decode("utf-8") if text else body, "")
        output = json.dumps(pages)
        return subprocess.CompletedProcess(command, 0, output if text else output.encode("utf-8"), "")
