"""Decide which CI parts a pull request needs, from the changed file names.

Reads NUL-separated paths on stdin (git diff --name-only -z) and prints GitHub step outputs:

    backend=true|false   .NET test shards, HTTP contract suite, deployment self-test
    web=true|false       web and script checks

The rule fails closed: only a path that is explicitly listed as documentation is skipped, only a path
under web/ restricts the run to the web part, and anything else (including an empty list) runs everything.
Markdown that code or tests read (THIRD-PARTY-NOTICES.md, deploy/README.md, web/vendor/**/SOURCE.md) is
deliberately not documentation.
"""
import re
import sys

DOCUMENTATION = (
    re.compile(r"^docs/"),
    re.compile(r"^server_dotnet/docs/"),
    re.compile(r"^[^/]+\.md$"),
    re.compile(r"^web/(README|CLAUDE)\.md$"),
    re.compile(r"^server_dotnet/README\.md$"),
    re.compile(r"^server_dotnet/Yf\.Api/Modules/[^/]+/CLAUDE\.md$"),
)
WEB = re.compile(r"^web/")


def classify(paths):
    paths = [path for path in paths if path]
    if not paths:
        return {"backend": True, "web": True}
    code = [path for path in paths if not any(rule.match(path) for rule in DOCUMENTATION)]
    if not code:
        return {"backend": False, "web": False}
    if all(WEB.match(path) for path in code):
        return {"backend": False, "web": True}
    return {"backend": True, "web": True}


def main():
    raw = sys.stdin.buffer.read().decode("utf-8")
    result = classify(raw.split("\0"))
    for name, value in result.items():
        print(f"{name}={'true' if value else 'false'}")


if __name__ == "__main__":
    main()
