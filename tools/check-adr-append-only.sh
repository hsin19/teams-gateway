#!/bin/bash
# 已經存在的 ADR 正文不改寫：後來的修正、例外、變化用括號補在相關句子後面（括號裡的內容可以改）；
# 整個推翻就另開一份新的 ADR，在舊的那份加一句指向它。所以拿掉括號之後，原本的字只能多、不能少或改。
# 排版不算改寫：兩邊都拿掉括號、再用 oxfmt 排過才比，表格對齊、強調符號、空白與空行的差異比不出來。
# PR 由 pr.yml 經 task history 跑。
#
# 用法：tools/check-adr-append-only.sh <base>..<head>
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
# 從分岔點比：main 後來的變動不算這個 PR 的；這個 PR 新增的 ADR 不受限制（還在寫）
base=$(git merge-base "${1%%..*}" "$head")
status=0
while read -r file; do
    [[ -n $file ]] || continue
    if ! python3 - "$file" <(git show "$base:$file") <(git show "$head:$file" 2>/dev/null || true) <<'PY'
import difflib, pathlib, re, subprocess, sys, tempfile
name, *versions = sys.argv[1:]

def body(path):
    text = open(path, encoding="utf-8").read()
    while True:  # 由內而外拿掉括號（全形、半形），巢狀的也一起
        stripped = re.sub(r"\uff08[^\uff08\uff09]*\uff09|\([^()]*\)", "", text)
        if stripped == text:
            return text
        text = stripped

# 拿掉括號之後才排版：括號裡改短、表格欄寬跟著縮回去，也不會變成「刪掉了空白」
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
    # --no-renames：改名當成刪掉再新增，舊的那份照樣算刪除
done < <(git diff --name-only --no-renames --diff-filter=MD "$base" "$head" -- 'docs/adr/*.md')
exit $status
