#!/bin/bash
# The text of an existing ADR is not rewritten: later corrections, exceptions and changes go in parentheses after the
# sentence they amend (what is in parentheses may change). A decision that is overturned gets a new ADR, and the old one
# gains a sentence pointing to it. So without the parentheses, the original text can only grow, never shrink or change.
# Layout is not rewriting: both sides lose their parentheses and go through oxfmt before they are compared, so table
# alignment, emphasis marks, spaces and blank lines make no difference.
# pr.yml runs it on PRs through task history.
#
# Usage: tools/check-adr-append-only.sh <base>..<head>
set -euo pipefail

[[ ${1:-} == *..* ]] || {
    echo "usage: $0 <base>..<head>" >&2
    exit 2
}
command -v npx >/dev/null || {
    echo "Node.js is required to compare ADRs without layout noise (npx oxfmt)" >&2
    exit 2
}
cd "$(git rev-parse --show-toplevel)"
head=${1##*..}
# Compare from the merge base: what main changed later is not this PR's. ADRs this PR adds are free to change (still being written)
base=$(git merge-base "${1%%..*}" "$head")
status=0
while read -r file; do
    [[ -n $file ]] || continue
    if ! python3 - "$file" <(git show "$base:$file") <(git show "$head:$file" 2>/dev/null || true) <<'PY'
import difflib, pathlib, re, subprocess, sys, tempfile
name, *versions = sys.argv[1:]

def body(path):
    text = open(path, encoding="utf-8").read()
    while True:  # remove parentheses from the inside out (full width and half width), nested ones included
        stripped = re.sub(r"\uff08[^\uff08\uff09]*\uff09|\([^()]*\)", "", text)
        if stripped == text:
            return text
        text = stripped

# Format only after removing the parentheses: when shorter text in them narrows a table's columns, it doesn't look like "deleted spaces"
with tempfile.TemporaryDirectory() as folder:
    files = [pathlib.Path(folder, f"{side}.md") for side in ("old", "new")]
    for file, version in zip(files, versions):
        file.write_text(body(version), encoding="utf-8")
    done = subprocess.run(["npx", "--yes", "oxfmt@0.83.0", *files], capture_output=True, encoding="utf-8")
    if done.returncode != 0:
        sys.exit(f"{name}: oxfmt could not format it: {done.stderr.strip()}")
    old, new = (file.read_text(encoding="utf-8") for file in files)
lost = [old[i1:i2] for op, i1, i2, _, _ in difflib.SequenceMatcher(None, old, new, autojunk=False).get_opcodes() if op in ("delete", "replace")]
if lost:
    print(f"{name}: existing ADR text was changed or removed. Keep the original wording; add corrections in parentheses "
          "after the sentence they amend, or write a new ADR that supersedes this one:", file=sys.stderr)
    for piece in lost[:5]:
        print(f"  - {piece.strip()[:120]!r}", file=sys.stderr)
    sys.exit(1)
PY
    then
        status=1
    fi
    # --no-renames: a rename counts as a deletion and an addition, so the old file still counts as deleted
done < <(git diff --name-only --no-renames --diff-filter=MD "$base" "$head" -- 'docs/adr/*.md')
exit $status
