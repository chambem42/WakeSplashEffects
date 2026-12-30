#!/usr/bin/env bash
# A pull request's LookTests pictures and clips beside the reference ones the default branch keeps
# (KspTests/WakeSplashEffects.KspTests/look-reference/LEG), in the pull request's one comment (found by its first line),
# updated each run. A leg's are new when its metrics changed against the reference's (tools/look-compare.py: by over 25%
# and over their tolerance, or out of their band; not those without a band), the pull request changed look-baseline.txt, or there is no reference
# yet, and the run has every look test the reference has: those replace the reference when the pull request merges
# (.github/ci/look-reference.sh).
#
# The pictures are kept for the comment to show on the branch look-pictures, one commit pushed over each time (no
# history to grow; with a lease, so two runs at once both land): pr-N/RUN/LEG/before/ and after/ (each as
# look-compare.py --collect writes it), index.html, and pr-N/latest (the run, its commit, the legs whose pictures are
# new). A pull request closed over 30 days ago loses its folder. Runs nothing of the tested code: tools/look-compare.py
# and the reference are the default branch's (the workflow checks it out), the run's results only read.
#
# Env: GH_TOKEN (contents and pull-requests write), REPO (owner/name), PR, SHA (its head), RUN_URL, RESULTS (LEG/
# folders of the run's results), SCRIPT (look-compare.py), REFERENCE (the default branch's look-reference folder).
set -euo pipefail
BRANCH=look-pictures
MARK='<!-- look-pictures -->'
BASELINE=KspTests/WakeSplashEffects.KspTests/look-baseline.txt
LEGS="windows linux"
W="$RUNNER_TEMP/look-pictures"
RAW="https://raw.githubusercontent.com/$REPO/$BRANCH"
# (where the branch is pushed: a local test gives a bare repository)
REMOTE="${REMOTE:-https://github.com/$REPO}"

auth="AUTHORIZATION: basic $(printf 'x-access-token:%s' "$GH_TOKEN" | base64 -w0)"
mkdir -p "$W"
cd "$W"

baseline_changed=false
if gh api --paginate "repos/$REPO/pulls/$PR/files" --jq '.[].filename' | grep -qxF "$BASELINE"; then
  baseline_changed=true
fi

dest="pr-$PR/$GITHUB_RUN_ID"
mkdir -p "$dest"
body="$RUNNER_TEMP/look-comment.md"
new=""
{
  echo "$MARK"
  echo "### Look tests: the reference and this pull request"
  echo
  echo "The default branch's reference pictures (\`look-reference\`) beside this pull request's (${SHA::8}, [run]($RUN_URL))."
  echo
} > "$body"
for leg in $LEGS; do
  changed="$RUNNER_TEMP/look-changed-$leg.txt"
  if python "$SCRIPT" "$REFERENCE/$leg" "$RESULTS/$leg" "$dest/$leg" --labels "reference,this pull request" \
       --markdown "$RUNNER_TEMP/look-$leg.md" --url "$RAW/$dest/$leg" --heading "${leg^}" --changed "$changed"; then
    why=""
    # (the look tests the reference has that this run reported nothing of, by their metrics' first word: a shard that
    # timed out. New pictures then would replace the reference with a folder missing them)
    missing=""
    if [ -f "$REFERENCE/$leg/look.csv" ]; then
      missing=$(comm -23 <(tail -n +2 "$REFERENCE/$leg/look.csv" | cut -d' ' -f1 | sort -u) \
                         <(tail -n +2 "$dest/$leg/after/look.csv" | cut -d' ' -f1 | sort -u) | tr '\n' ' ')
    fi
    if [ -n "$missing" ]; then
      echo "**${leg^}**: no results of the reference's ${missing% } in this run: the reference stays." >> "$body"
      echo >> "$body"
      cat "$RUNNER_TEMP/look-$leg.md" >> "$body"
      echo >> "$body"
      continue
    fi
    if [ ! -f "$REFERENCE/$leg/look.csv" ]; then why="no reference yet"
    elif [ -s "$changed" ]; then why="$(wc -l < "$changed") metrics changed"
    elif [ "$baseline_changed" = true ]; then why="look-baseline.txt changed"
    fi
    if [ -n "$why" ]; then
      new="$new $leg"
      echo "**${leg^}**: new pictures ($why): they replace the reference when this pull request merges." >> "$body"
    else
      echo "**${leg^}**: as the reference (no metric changed past its noise): the reference stays." >> "$body"
    fi
    echo >> "$body"
    cat "$RUNNER_TEMP/look-$leg.md" >> "$body"
  else
    echo "**${leg^}**: no look results in this run." >> "$body"
  fi
  echo >> "$body"
done
printf 'run=%s\nsha=%s\nnew=%s\n' "$GITHUB_RUN_ID" "$SHA" "${new# }" > "pr-$PR/latest"

# The branch as it is now with this pull request's folder replaced (and those of pull requests closed over 30 days ago
# dropped), pushed over it if it has not moved meanwhile (another run's pictures pushed), else again from where it is then
G="$RUNNER_TEMP/look-pictures-branch"
cutoff=$(date -u -d '30 days ago' +%Y-%m-%dT%H:%M:%SZ)
for attempt in 1 2 3 4 5; do
  rm -rf "$G"
  set +e
  (
    set -e
    git init -q "$G"
    cd "$G"
    git config user.name "github-actions[bot]"
    git config user.email "41898282+github-actions[bot]@users.noreply.github.com"
    # (no branch yet: a new one. Any other failure stops, not pushing over what the branch holds)
    if git -c http.extraheader="$auth" ls-remote --exit-code "$REMOTE" "refs/heads/$BRANCH" > /dev/null; then
      git -c http.extraheader="$auth" fetch -q --depth 1 "$REMOTE" "refs/heads/$BRANCH"
      was=$(git rev-parse FETCH_HEAD)
      git checkout -q FETCH_HEAD -- .
    else
      rc=$?
      [ $rc = 2 ] || exit 100
      was=""
    fi
    for d in pr-*; do
      [ -d "$d" ] && [ "$d" != "pr-$PR" ] || continue
      closed=$(gh api "repos/$REPO/pulls/${d#pr-}" --jq '.closed_at // ""' 2>/dev/null || true)
      if [ -n "$closed" ] && [[ "$closed" < "$cutoff" ]]; then echo "$d: closed $closed"; rm -rf "$d"; fi
    done
    rm -rf "pr-$PR"
    cp -r "$W/pr-$PR" .
    git add -A
    git commit -q --allow-empty -m "LookTests pictures (pull request $PR, ${SHA::8})"
    git -c http.extraheader="$auth" push -q --force-with-lease="refs/heads/$BRANCH:$was" "$REMOTE" "HEAD:refs/heads/$BRANCH"
  )
  rc=$?
  set -e
  [ $rc != 0 ] || break
  [ $rc != 100 ] && [ $attempt -lt 5 ] || { echo "::error::the pictures not pushed to $BRANCH"; exit 1; }
  echo "$BRANCH moved meanwhile: again"
  sleep $((attempt * 3))
done

id=$(gh api --paginate "repos/$REPO/issues/$PR/comments" \
       --jq ".[] | select(.user.login == \"github-actions[bot]\" and (.body | startswith(\"$MARK\"))) | .id" | head -1)
if [ -n "$id" ]; then
  gh api -X PATCH "repos/$REPO/issues/comments/$id" -F "body=@$body" --silent
else
  gh api "repos/$REPO/issues/$PR/comments" -F "body=@$body" --silent
fi
