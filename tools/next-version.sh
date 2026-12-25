#!/bin/bash
# 算出下一個要發的版本號，印在 stdout（例如 1.3.1）；不用發就什麼都不印。auto-release.yml 每天用它決定要不要發版。
#
# 看上一個正式 tag 之後的 commit：
#   有 fix                         馬上發
#   其他（feat、chore、refactor…） 離上次發版滿 7 天才發，加 --all 就不等
#   只有 docs、test、ci、style     不發：image 不會變
# squash merge 的標題是 PR 的標題，原本的 commit 列在內文（「* fix: …」），兩邊都看。
# 要發就是全部一起發：裡面有 feat 升 minor，否則升 patch。
# 有 breaking change 就失敗：major 由人決定，自己打 tag（要用 git tag -a，見下面）。
#
# 上次發版的時間是 tag 的時間；輕量 tag 沒有自己的時間，用的是它指向的 commit 的。
#
# 用法：tools/next-version.sh [--all]
# NEXT_VERSION_NOW（Unix 秒）給測試固定現在時間用。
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

# pre-release（v1.2.3-rc.1）不算
last=$(git describe --tags --abbrev=0 --match 'v[0-9]*' --exclude '*-*' 2>/dev/null) || {
    echo "no v<major>.<minor>.<patch> tag is reachable from HEAD; push the first one by hand" >&2
    exit 1
}
if ! [[ $last =~ ^v(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$ ]]; then
    echo "latest tag $last is not v<major>.<minor>.<patch>" >&2
    exit 1
fi
major=${BASH_REMATCH[1]} minor=${BASH_REMATCH[2]} patch=${BASH_REMATCH[3]}

# 比日期（UTC）、不比滿幾小時：排程每天的時間會差幾分鐘，照小時算會常常多等一天
released=$(git for-each-ref --format='%(creatordate:unix)' "refs/tags/$last")
now=${NEXT_VERSION_NOW:-$(date +%s)}
days=$((now / 86400 - released / 86400))

TYPE_RE='^([a-z]+)(\([^)]*\))?(!?): '
fix=0 feat=0 other=0 breaking=0
# 先存進變數：git log 失敗時 set -e 才接得住，寫成 < <(git log) 會當成沒有 commit。
# 用 0x1f 分隔：tab 算空白，email 空著的話欄位會往前擠
commits=$(git log --no-merges --format='%H%x1f%ae%x1f%s' "refs/tags/$last..HEAD")
while IFS=$'\x1f' read -r sha author subject; do
    [[ -n $sha ]] || continue
    body=$(git log -1 --format=%b "$sha")
    if grep -qE '^BREAKING[ -]CHANGE: ' <<<"$body"; then
        echo "breaking change since $last: ${sha:0:7} $subject" >&2
        breaking=1
    fi
    # Dependabot 沒有前綴的是沒對到 dependabot.yml 設定的安全性更新；一般更新都有 chore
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
