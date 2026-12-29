#!/usr/bin/env bash
# A release's notes, to stdout: the tag's message, then "For players": one line for each pull request merged since the
# last release (PREV) whose description says what it changes for players (a paragraph starting "Summary for players:", as
# FAR's do; .github/pull_request_template.md asks for it), with its number. Pull requests without one (tests, CI) are
# left out. The release adds GitHub's list of every pull request after it (gh release create --generate-notes).
#
# Env: GH_TOKEN, REPO (owner/name), REF (the tag; or a commit, for a preview: no tag message then), PREV (the tag to
# start after). Needs the history and the tags (actions/checkout fetch-depth: 0).
set -euo pipefail

# the paragraph after "Summary for players:" (bold or not), joined into one line
summary() {
  tr -d '\r' | awk '
    !on && tolower($0) ~ /^[ \t]*(\*\*)?summary for players/ {
      l = $0; sub(/^[^:]*:(\*\*)?[ \t]*/, "", l); s = l; on = 1; next
    }
    on && /^[ \t]*$/ { if (s != "") exit; next }
    on { s = (s == "" ? "" : s " ") $0 }
    END { gsub(/[ \t]+/, " ", s); sub(/^ /, "", s); print s }'
}

if [ -n "$(git tag -l "$REF")" ]; then
  git tag -l --format='%(contents)' "$REF" | sed -e :a -e '/^\n*$/{$d;N;ba' -e '}'
  echo
fi
# (since PREV: the latest release's tag, where GitHub's list starts too. A tag whose release run failed made no
# release, so its pull requests are still to tell. Not given: the previous v* tag)
prev=${PREV-$(git describe --tags --abbrev=0 --match 'v*' "$REF^" 2>/dev/null || true)}

# the pull requests the commits came from (a squash merge's commit is its pull request's), merged ones, each once
prs=$(git log --format=%H "${prev:+$prev..}$REF" | while read -r c; do
        gh api "repos/$REPO/commits/$c/pulls" --jq '.[] | select(.merged_at != null) | .number'
      done | sort -un)

lines=""
for pr in $prs; do
  s=$(gh pr view "$pr" -R "$REPO" --json body --jq '.body // ""' | summary)
  # (none, or the template's placeholder left in)
  [ -z "$s" ] || [[ $s == "<"* ]] || lines+="- $s (#$pr)"$'\n'
done
if [ -n "$lines" ]; then
  echo "## For players"
  echo
  printf '%s' "$lines"
  echo
fi
