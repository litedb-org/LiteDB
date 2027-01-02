"""Report a failed run on dev in one open issue (docs/rules/safety-evidence.md#ci-tiers).

The first failure opens the issue and later failures add a comment, until someone
closes it. Each report names the failed jobs and the commits since the last run of
the same workflow that passed, so a failure leads back to its pull requests. Names and
titles are printed as code: a commit title must not mention or notify anyone.
"""
import argparse
import json
import os
import re
import subprocess
import sys

FAILED = ("failure", "timed_out", "cancelled")
SHOWN = 40


def gh(path, **fields):
    """GET a REST path, or POST the fields."""
    command = ["gh", "api", path] + (["-X", "POST", "--input", "-"] if fields else [])
    result = subprocess.run(command, input=json.dumps(fields) if fields else None,
                            capture_output=True, text=True, encoding="utf-8", check=False)
    if result.returncode:
        raise RuntimeError(f"gh api {path} failed: {result.stderr.strip()}")
    return json.loads(result.stdout)


def pages(path, key=None):
    """Every item of a list endpoint."""
    joiner = "&" if "?" in path else "?"
    page = 1
    while True:
        data = gh(f"{path}{joiner}per_page=100&page={page}")
        items = data[key] if key else data
        yield from items
        if len(items) < 100:
            return
        page += 1


def code(text):
    return "`" + " ".join(str(text).replace("`", "'").split()) + "`"


def capped(lines, what):
    more = len(lines) - SHOWN
    return lines[:SHOWN] + ([f"- and {more} more {what}"] if more > 0 else [])


def failed_jobs(repo, run_id, attempt):
    jobs = pages(f"repos/{repo}/actions/runs/{run_id}/attempts/{attempt}/jobs", "jobs")
    return [f"- [{code(job['name'])}]({job['html_url']})" + (" (timed out or cancelled)" if job["conclusion"] != "failure" else "")
            for job in jobs if job["conclusion"] in FAILED]


def commits_since_success(repo, workflow, branch, sha, event=None):
    """Markdown lines naming the commits that this run tested and the last passing run did not."""
    query = f"branch={branch}&status=success&per_page=20" + (f"&event={event}" if event else "")
    runs = gh(f"repos/{repo}/actions/workflows/{workflow}/runs?{query}")["workflow_runs"]
    if not runs:
        return ["No earlier run of this workflow has passed."]
    # A newer commit can pass before this run fails, so take the latest success that this commit contains.
    for good in runs:
        compared = gh(f"repos/{repo}/compare/{good['head_sha']}...{sha}")
        if compared["status"] in ("ahead", "identical"):
            break
    else:
        return ["None of the latest passing runs tested an ancestor of this commit."]
    heading = f"the last run that passed ([{good['head_sha'][:9]}]({good['html_url']}))"
    if compared["status"] == "identical":
        return [f"No commits since {heading}: the same commit passed before, so look for a test that fails only sometimes."]
    lines = []
    for commit in reversed(compared["commits"]):
        title = commit["commit"]["message"].split("\n", 1)[0]
        pull = re.search(r"\(#(\d+)\)\s*$", title) or re.match(r"Merge pull request #(\d+) ", title)
        lines.append(f"- {commit['sha'][:9]} {code(title)}" + (f" #{pull.group(1)}" if pull else ""))
    return [f"{compared['total_commits']} commits since {heading}:", ""] + capped(lines, "commits")


def report(repo, workflow, env, event=None):
    sha, run_id = env["GITHUB_SHA"], env["GITHUB_RUN_ID"]
    attempt = env.get("GITHUB_RUN_ATTEMPT", "1")
    url = f"{env.get('GITHUB_SERVER_URL', 'https://github.com')}/{repo}/actions/runs/{run_id}"
    lines = [f"[This run]({url}) of {code(env.get('GITHUB_WORKFLOW', workflow))} failed for {sha}.", ""]
    # The run link alone is worth an issue, so a failed lookup is reported instead of stopping here.
    for title, lookup in (("Failed jobs", lambda: capped(failed_jobs(repo, run_id, attempt), "jobs")),
                          ("Possible causes", lambda: commits_since_success(
                              repo, workflow, env["GITHUB_REF_NAME"], sha, event))):
        try:
            found = lookup()
        except (RuntimeError, KeyError, ValueError) as error:
            found = [f"The lookup failed: {code(error)}"]
        lines += [f"**{title}**", "", *(found or ["None found; see the run."]), ""]
    return "\n".join(lines).rstrip() + "\n"


def publish(repo, title, body):
    """Comment on the open issue with this title, or open it. Return its URL."""
    for issue in pages(f"repos/{repo}/issues?state=open"):
        if issue["title"] == title and "pull_request" not in issue:
            return gh(f"repos/{repo}/issues/{issue['number']}/comments", body=body)["html_url"]
    body += "\nLater failures are added here as comments. Close the issue when the cause is fixed; the next failure opens a new one.\n"
    return gh(f"repos/{repo}/issues", title=title, body=body)["html_url"]


def main(argv=None):
    parser = argparse.ArgumentParser(description=__doc__.splitlines()[0])
    parser.add_argument("--title", required=True)
    parser.add_argument("--workflow", required=True, help="File name of the workflow, to find its last passing run")
    parser.add_argument("--event", help="Compare only with runs of this event")
    parser.add_argument("--dry-run", action="store_true", help="Print the report instead of filing it")
    args = parser.parse_args(argv)
    repo = os.environ["GITHUB_REPOSITORY"]
    body = report(repo, args.workflow, os.environ, args.event)
    print(body)
    if not args.dry_run:
        print(publish(repo, args.title, body))
    return 0


if __name__ == "__main__":
    sys.exit(main())
