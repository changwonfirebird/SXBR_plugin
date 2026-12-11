#!/usr/bin/env bash
# 저장소에 실명·개인 정보가 들어가지 않았는지 검사한다.
# 금지어 목록은 저장소 밖에 둔다: 로컬은 .identity-denylist(한 줄에 하나), CI는 IDENTITY_DENYLIST 환경 변수(줄바꿈 구분).
#
# 사용법:
#   scripts/check-identity.sh                 # 작업 트리 + 스테이징된 파일
#   scripts/check-identity.sh --message FILE  # 커밋 메시지 파일
#   scripts/check-identity.sh --range A..B    # 커밋 범위의 diff, 메시지, author/committer
#   scripts/check-identity.sh --history       # 전체 히스토리 (공개 전)
set -euo pipefail

ALIAS="changwonfirebird"
ROOT="$(git rev-parse --show-toplevel)"
DENY_FILE="$ROOT/.identity-denylist"

patterns=()
if [[ -n "${IDENTITY_DENYLIST:-}" ]]; then
  while IFS= read -r line; do [[ -n "$line" ]] && patterns+=("$line"); done <<< "$IDENTITY_DENYLIST"
fi
if [[ -f "$DENY_FILE" ]]; then
  while IFS= read -r line; do [[ -n "$line" && "$line" != \#* ]] && patterns+=("$line"); done < "$DENY_FILE"
fi
if [[ ${#patterns[@]} -eq 0 ]]; then
  echo "check-identity: 금지어 목록이 없습니다 (.identity-denylist 또는 IDENTITY_DENYLIST)." >&2
  exit 2
fi

fail=0
report() { echo "check-identity: $1" >&2; fail=1; }

# 금지어를 grep -F 패턴 파일로 만든다 (목록을 명령줄·로그에 노출하지 않기 위해)
pat_file="$(mktemp)"; trap 'rm -f "$pat_file"' EXIT
printf '%s\n' "${patterns[@]}" > "$pat_file"

scan_text() { # $1 = 설명, stdin = 텍스트
  if grep -n -i -F -f "$pat_file" >/dev/null; then report "$1: 금지된 이름/정보가 있습니다."; fi
}

check_people() { # $1 = 커밋 범위
  while IFS=$'\t' read -r sha an cn; do
    [[ "${an,,}" == "$ALIAS" || "$an" == "Claude" ]] || report "커밋 ${sha:0:8} author 이름이 '$ALIAS'가 아닙니다."
    [[ "${cn,,}" == "$ALIAS" || "$cn" == "GitHub" ]] || report "커밋 ${sha:0:8} committer 이름이 '$ALIAS'가 아닙니다."
  done < <(git log --format='%H%x09%an%x09%cn' "$1")
}

case "${1:-}" in
  --message)
    scan_text "커밋 메시지" < "$2"
    name="$(git config user.name || true)"
    [[ "$name" == "$ALIAS" ]] || report "git user.name 이 '$ALIAS'가 아닙니다: git config user.name $ALIAS"
    ;;
  --range)
    git diff "$2" | grep '^+' | scan_text "변경 내용($2)"
    git log --format='%B' "$2" | scan_text "커밋 메시지($2)"
    check_people "$2"
    ;;
  --history)
    git log --all -p --format='%an%n%ae%n%cn%n%ce%n%B' | scan_text "전체 히스토리"
    check_people "--all"
    ;;
  "")
    git ls-files -z | xargs -0 -r cat 2>/dev/null | scan_text "작업 트리"
    git diff --cached | grep '^+' | scan_text "스테이징된 변경" || true
    ;;
  *) echo "알 수 없는 옵션: $1" >&2; exit 2 ;;
esac

[[ $fail -eq 0 ]] && echo "check-identity: 통과"
exit $fail
