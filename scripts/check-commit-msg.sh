#!/usr/bin/env bash
# Conventional Commits 형식 검사. 첫 줄만 본다. Merge/Revert 자동 메시지는 통과.
set -euo pipefail
export LC_ALL=C.UTF-8  # 한글 요약 길이를 글자 수로 센다
first="$(head -n1 "$1")"
[[ "$first" =~ ^(Merge|Revert\ \") ]] && exit 0
re='^(feat|fix|refactor|perf|test|docs|build|ci|chore|security|revert)(\((api|web|bot|plugin|docs|db|infra)\))?!?: .{1,50}$'
if [[ ! "$first" =~ $re ]]; then
  echo "커밋 메시지 첫 줄이 규칙에 맞지 않습니다: <type>(<scope>): <요약 50자 이내>" >&2
  echo "  받은 값: $first" >&2
  exit 1
fi
