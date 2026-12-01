"""Follows the lifecycle skills KoboldLair mirrors (TASK-224, FEATURE-078 D28).

`.github/lifecycle-skills.json` lists each mirrored skill folder in birko/project-lifecycle-skills, its KoboldLair
counterpart(s) and the skills commit it was last reviewed at.

  python lifecycle_skills.py check BODY_FILE      writes the issue body for the unreviewed changes to BODY_FILE and
                                                   prints changed=true|false (for $GITHUB_OUTPUT)
  python lifecycle_skills.py reviewed SKILL|all [SHA]
                                                   marks a skill folder (or all) reviewed at SHA, default the skills'
                                                   latest commit

Stdlib only. Reads GitHub's REST API with $GITHUB_TOKEN when set (the repository is public, so it also works without).
"""
import json
import os
import sys
import urllib.parse
import urllib.request

MAPPING = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "lifecycle-skills.json")


def api(path):
    request = urllib.request.Request("https://api.github.com" + path, headers={
        "Accept": "application/vnd.github+json", "User-Agent": "lifecycle-skills-check"})
    token = os.environ.get("GITHUB_TOKEN")
    if token:
        request.add_header("Authorization", "Bearer " + token)
    with urllib.request.urlopen(request, timeout=30) as response:
        return json.load(response)


def load_mapping(path=MAPPING):
    with open(path, encoding="utf-8") as f:
        return json.load(f)


def save_mapping(mapping, path=MAPPING):
    with open(path, "w", encoding="utf-8", newline="\n") as f:
        json.dump(mapping, f, indent=2)
        f.write("\n")


def changes_since(repo, branch, item):
    """The commits on `branch` that touched the item's skill folder after the commit it was reviewed at, newest first."""
    reviewed = api(f"/repos/{repo}/commits/{item['reviewed']}")
    since = reviewed["commit"]["committer"]["date"]
    query = urllib.parse.urlencode({"sha": branch, "path": item["skill"], "since": since, "per_page": 100})
    commits = api(f"/repos/{repo}/commits?{query}")
    return [{"sha": c["sha"], "subject": c["commit"]["message"].splitlines()[0], "date": c["commit"]["committer"]["date"]}
            for c in commits if c["sha"] != item["reviewed"]]


def render(repo, branch, head, report):
    """The issue body for `report` ([(item, commits)] of the items with unreviewed commits); None when there are none."""
    changed = [(item, commits) for item, commits in report if commits]
    if not changed:
        return None
    lines = [
        "The lifecycle skills KoboldLair mirrors have changed since they were last reviewed (FEATURE-078 D28).",
        "",
        f"Skills: [{repo}](https://github.com/{repo}) `{branch}` at `{head[:8]}`. Mapping: `.github/lifecycle-skills.json`.",
        "",
        "Review each change against its KoboldLair counterpart, then mark it reviewed:",
        "`python .github/scripts/lifecycle_skills.py reviewed <skill>` (or `all`), and commit the mapping.",
        "",
    ]
    for item, commits in changed:
        counterparts = ", ".join(f"`{c}`" for c in item["counterparts"])
        compare = f"https://github.com/{repo}/compare/{item['reviewed']}...{head}"
        lines.append(f"### `{item['skill']}` → {counterparts}")
        lines.append("")
        lines.append(f"{len(commits)} commit(s) since `{item['reviewed'][:8]}` ([compare]({compare})):")
        lines.append("")
        for c in commits:
            lines.append(f"- [`{c['sha'][:8]}`](https://github.com/{repo}/commit/{c['sha']}) {c['date'][:10]} {c['subject']}")
        lines.append("")
    return "\n".join(lines)


def check(body_file):
    mapping = load_mapping()
    repo, branch = mapping["repository"], mapping["branch"]
    head = api(f"/repos/{repo}/commits/{branch}")["sha"]
    # A run by hand may pretend every item was reviewed at an older commit, to see the issue without editing the mapping
    pretend = os.environ.get("LIFECYCLE_REVIEWED_OVERRIDE", "").strip()
    if pretend:
        for item in mapping["items"]:
            item["reviewed"] = api(f"/repos/{repo}/commits/{pretend}")["sha"]
    report = [(item, changes_since(repo, branch, item)) for item in mapping["items"]]
    body = render(repo, branch, head, report)
    with open(body_file, "w", encoding="utf-8", newline="\n") as f:
        f.write(body or "")
    print("changed=" + ("true" if body else "false"))


def mark_reviewed(mapping, skill, sha):
    """Moves the reviewed commit of `skill` (or of every item, for `all`) to `sha`; returns how many items moved."""
    moved = 0
    for item in mapping["items"]:
        if skill in ("all", item["skill"], item["skill"].rstrip("/").split("/")[-1]):
            item["reviewed"] = sha
            moved += 1
    return moved


def reviewed(skill, sha=None):
    mapping = load_mapping()
    sha = sha or api(f"/repos/{mapping['repository']}/commits/{mapping['branch']}")["sha"]
    moved = mark_reviewed(mapping, skill, sha)
    if moved == 0:
        sys.exit(f"No mapped skill '{skill}'.")
    save_mapping(mapping)
    print(f"{moved} item(s) marked reviewed at {sha[:8]}.")


if __name__ == "__main__":
    if len(sys.argv) >= 3 and sys.argv[1] == "check":
        check(sys.argv[2])
    elif len(sys.argv) >= 3 and sys.argv[1] == "reviewed":
        reviewed(sys.argv[2], sys.argv[3] if len(sys.argv) > 3 else None)
    else:
        sys.exit(__doc__)
