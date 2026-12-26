#!/usr/bin/env bash
# A merged pull request's new LookTests pictures (.github/ci/look-pictures.sh: the legs pr-N/latest names) committed as
# the default branch's reference (KspTests/WakeSplashEffects.KspTests/look-reference/LEG): only if its last pictures are
# of the commit that merged (its head), else the reference left as it was, and said so on the pull request's comment.
# Run in the default branch's checkout after the merge, its token able to push there.
#
# Env: GH_TOKEN (contents and pull-requests write), REPO (owner/name), PR, SHA (its head), BASE (the branch it merged into)
set -euo pipefail
BRANCH=look-pictures
MARK='<!-- look-pictures -->'
REF=KspTests/WakeSplashEffects.KspTests/look-reference
P="$RUNNER_TEMP/look-pictures"
# (where the branch is: a local test gives a bare repository)
REMOTE="${REMOTE:-https://github.com/$REPO}"
auth="AUTHORIZATION: basic $(printf 'x-access-token:%s' "$GH_TOKEN" | base64 -w0)"

# a line added to the pull request's comment
note() {
  echo "$1"
  local id
  id=$(gh api --paginate "repos/$REPO/issues/$PR/comments" \
         --jq ".[] | select(.user.login == \"github-actions[bot]\" and (.body | startswith(\"$MARK\"))) | .id" | head -1)
  [ -n "$id" ] || return 0
  gh api "repos/$REPO/issues/comments/$id" --jq .body > "$RUNNER_TEMP/look-comment.md"
  printf '\n---\n%s\n' "$1" >> "$RUNNER_TEMP/look-comment.md"
  gh api -X PATCH "repos/$REPO/issues/comments/$id" -F "body=@$RUNNER_TEMP/look-comment.md" --silent
}

git init -q "$P"
if ! git -C "$P" -c http.extraheader="$auth" fetch -q --depth 1 "$REMOTE" "refs/heads/$BRANCH"; then
  echo "no $BRANCH branch: no pictures of this pull request"; exit 0
fi
git -C "$P" checkout -q FETCH_HEAD -- .
latest="$P/pr-$PR/latest"
[ -f "$latest" ] || { echo "no pictures of this pull request"; exit 0; }
run=$(sed -n 's/^run=\([0-9]*\)$/\1/p' "$latest")
sha=$(sed -n 's/^sha=\([0-9a-f]*\)$/\1/p' "$latest")
new=$(sed -n 's/^new=\([a-z ]*\)$/\1/p' "$latest")
if [ "$sha" != "$SHA" ]; then
  note "Merged at ${SHA::8}, but the last pictures are of ${sha::8}: the reference pictures are left as they were."
  exit 0
fi
[ -n "$new" ] || { echo "as the reference: left as it was"; exit 0; }

done=""
for leg in $new; do
  case "$leg" in windows|linux) ;; *) continue ;; esac
  src="$P/pr-$PR/$run/$leg/after"
  [ -f "$src/look.csv" ] || continue
  rm -rf "${REF:?}/$leg"
  mkdir -p "$REF/$leg"
  cp "$src"/* "$REF/$leg/"
  done="$done $leg"
done
git add -A "$REF"
if git diff --cached --quiet; then echo "the reference unchanged"; exit 0; fi
git -c user.name="github-actions[bot]" -c user.email="41898282+github-actions[bot]@users.noreply.github.com" \
  commit -q -m "Update the look reference pictures (#$PR)"
for attempt in 1 2 3; do
  if git push -q origin "HEAD:$BASE"; then
    note "The reference pictures replaced by this pull request's (${done# }): $(git rev-parse HEAD)."
    exit 0
  fi
  git pull -q --rebase origin "$BASE"
done
echo "::error::the reference pictures not pushed to $BASE"
exit 1
