#!/bin/bash
# Commit message format: Conventional Commits, in English. pr.yml runs it on every commit of a PR.
# A machine can't judge the content (whether the body says why and what it affects), so this only checks the format.
#
# Usage:
#   tools/check-commit-msg.sh <message file>           one message (also works as a commit-msg hook)
#   tools/check-commit-msg.sh --range <base>..<head>   every commit in the range, except merges and Dependabot's
set -euo pipefail

TYPES='feat|fix|refactor|perf|test|docs|build|ci|chore|style|revert'
SUBJECT_RE="^($TYPES)(\([a-z0-9-]+\))?!?: [^[:space:]]"

# $1 = where it comes from (shown in the error), stdin = the message
check() {
    local where=$1 msg subject ok=0
    msg=$(grep -v '^#' || true)
    subject=$(head -n1 <<<"$msg")

    if ! [[ $subject =~ $SUBJECT_RE ]]; then
        echo "$where: subject must be 'type(scope): summary', type one of ${TYPES//|/ }, scope lowercase (gateway, slack-relay; omit it for cross-component changes)" >&2
        echo "  got: $subject" >&2
        ok=1
    fi
    if ((${#subject} > 100)); then
        echo "$where: subject is ${#subject} characters; keep it under 100 and put details in the body" >&2
        ok=1
    fi
    # First UTF-8 byte of U+3000–U+9FFF (Chinese and Japanese characters and full-width punctuation)
    if LC_ALL=C grep -q $'[\xe3-\xe9]' <<<"$msg"; then
        echo "$where: commit messages are English" >&2
        ok=1
    fi
    return $ok
}

if [[ ${1:-} == --range ]]; then
    [[ -n ${2:-} ]] || {
        echo "usage: $0 --range <base>..<head>" >&2; exit 2
    }
    status=0
    while read -r sha author; do
        [[ $author == *dependabot* ]] && continue
        git log -1 --format=%B "$sha" | check "commit ${sha:0:7}" || status=1
    done < <(git log --no-merges --format='%H %ae' "$2")
    exit $status
fi

[[ -f ${1:-} ]] || {
    echo "usage: $0 <message-file> | --range <base>..<head>" >&2; exit 2
}
check "commit message" <"$1"
