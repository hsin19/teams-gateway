#!/bin/bash
# commit 訊息的格式：Conventional Commits、英文。PR 由 pr.yml 對每個 commit 跑一次。
# 內容（body 說明為什麼改、影響到什麼）機器判斷不了，這裡只管格式。
#
# 用法：
#   tools/check-commit-msg.sh <訊息檔>                 單一則（也能當 commit-msg hook）
#   tools/check-commit-msg.sh --range <base>..<head>   範圍內每個 commit，跳過 merge 與 Dependabot 的
set -euo pipefail

TYPES='feat|fix|refactor|perf|test|docs|build|ci|chore|style|revert'
SUBJECT_RE="^($TYPES)(\([a-z0-9-]+\))?!?: [^[:space:]]"

# $1 = 出處（印在錯誤訊息裡），stdin = 訊息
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
    # U+3000–U+9FFF（中日文字與全形標點）的 UTF-8 首位元組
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
