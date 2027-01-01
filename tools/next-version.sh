#!/bin/bash
# Works out the next version to release and prints it to stdout (such as 1.3.1); prints nothing when there is nothing to release. auto-release.yml uses it every day to decide whether to release.
#
# It looks at the commits since the last stable tag:
#   a fix                            release now
#   others (feat, chore, refactor…)  release once 7 days have passed since the last one; --all doesn't wait
#   only docs, test, ci, style       no release: the image doesn't change
# A squash merge's subject is the PR's title and its original commits are listed in the body ("* fix: …"); both count.
# A release takes everything at once: minor if there is a feat, otherwise patch.
# A breaking change fails: a person decides on a major and tags it (with git tag -a, see below).
#
# The time of the last release is the tag's; a lightweight tag has none of its own, so its commit's is used.
#
# Usage: tools/next-version.sh [--all]
# NEXT_VERSION_NOW (Unix seconds) fixes the current time for tests.
set -euo pipefail

WAIT_DAYS=7

all=0
(($# <= 1)) || {
    echo "usage: $0 [--all]" >&2; exit 2
}
case "${1:-}" in
    '') ;;
    --all) all=1 ;;
    *)
        echo "usage: $0 [--all]" >&2; exit 2
        ;;
esac

# Pre-releases (v1.2.3-rc.1) don't count
last=$(git describe --tags --abbrev=0 --match 'v[0-9]*' --exclude '*-*' 2>/dev/null) || {
    echo "no v<major>.<minor>.<patch> tag is reachable from HEAD; push the first one by hand" >&2
    exit 1
}
if ! [[ $last =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; then
    echo "latest tag $last is not v<major>.<minor>.<patch>" >&2
    exit 1
fi
major=${BASH_REMATCH[1]} minor=${BASH_REMATCH[2]} patch=${BASH_REMATCH[3]}

# Compares dates (UTC), not full hours: the schedule is off by a few minutes each day, and counting hours would often wait a day too long
released=$(git for-each-ref --format='%(creatordate:unix)' "refs/tags/$last")
now=${NEXT_VERSION_NOW:-$(date +%s)}
days=$((now / 86400 - released / 86400))

TYPE_RE='^([a-z]+)(\([^)]*\))?(!?): '
fix=0 feat=0 other=0 breaking=0
# Into a variable first, so set -e catches a failing git log; < <(git log) would look like no commits.
# Split on 0x1f: a tab counts as whitespace, and an empty email would shift the fields
commits=$(git log --no-merges --format='%H%x1f%ae%x1f%s' "refs/tags/$last..HEAD")
while IFS=$'\x1f' read -r sha author subject; do
    [[ -n $sha ]] || continue
    body=$(git log -1 --format=%b "$sha")
    if grep -qE '^BREAKING[ -]CHANGE: ' <<<"$body"; then
        echo "breaking change since $last: ${sha:0:7} $subject" >&2
        breaking=1
    fi
    # Dependabot commits without a prefix are security updates that matched nothing configured in dependabot.yml; ordinary updates all have chore
    if [[ $author == *dependabot* && ! $subject =~ $TYPE_RE ]]; then
        subject="fix: $subject"
    fi
    subjects=$(
        printf '%s\n' "$subject"
        sed -nE 's/^\* ([a-z]+(\([^)]*\))?!?: )/\1/p' <<<"$body"
    )
    while IFS= read -r line; do
        type='' bang=''
        if [[ $line =~ $TYPE_RE ]]; then
            type=${BASH_REMATCH[1]} bang=${BASH_REMATCH[3]}
        fi
        if [[ -n $bang ]]; then
            echo "breaking change since $last: ${sha:0:7} $line" >&2
            breaking=1
        fi
        case "$type" in
            fix) fix=1 ;;
            feat) feat=1 ;;
            docs | test | ci | style) ;;
            *) other=1 ;;
        esac
    done <<<"$subjects"
done <<<"$commits"

if ((breaking)); then
    echo "pick the version yourself: git tag -a v<major>.<minor>.<patch> -m <tag> && git push origin <tag>" >&2
    exit 1
fi

if ((fix || ((all || days >= WAIT_DAYS) && (feat || other)))); then
    if ((feat)); then
        next="$major.$((minor + 1)).0"
    else
        next="$major.$minor.$((patch + 1))"
    fi
    if git rev-parse -q --verify "refs/tags/v$next" >/dev/null; then
        echo "v$next already exists but is not reachable from HEAD; pick the version yourself" >&2
        exit 1
    fi
    echo "$next"
elif ((feat || other)); then
    echo "changes since $last wait until it is $WAIT_DAYS days old (now $days)" >&2
else
    echo "nothing to release since $last" >&2
fi
