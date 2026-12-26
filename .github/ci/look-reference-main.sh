#!/usr/bin/env bash
# The default branch's own LookTests pictures committed as its reference (KspTests/WakeSplashEffects.KspTests/look-reference/LEG)
# where it has none yet (FORCE=1: every leg with pictures, over the reference): a push to it, or the workflow run by hand.
# Pull requests' new pictures replace it as they merge (.github/ci/look-reference.sh). Run in the default branch's checkout
# at the run's commit, its token able to push there.
#
# Env: RESULTS (LEG/ folders of the run's results), BRANCH (the default branch), SHA (the run's commit), FORCE (optional)
set -euo pipefail
REF=KspTests/WakeSplashEffects.KspTests/look-reference
done=""
for leg in windows linux; do
  if [ -f "$REF/$leg/look.csv" ] && [ "${FORCE:-}" != 1 ]; then
    echo "$leg: has a reference"; continue
  fi
  out="$RUNNER_TEMP/look-reference-$leg"
  rm -rf "$out"
  if ! python tools/look-compare.py "$RESULTS/$leg" "$out" --collect || [ ! -f "$out/look.csv" ]; then
    echo "$leg: no look results in this run"; continue
  fi
  rm -rf "${REF:?}/$leg"
  mkdir -p "$REF/$leg"
  cp "$out"/* "$REF/$leg/"
  done="$done $leg"
done
git add -A "$REF"
if git diff --cached --quiet; then echo "the reference unchanged"; exit 0; fi
git -c user.name="github-actions[bot]" -c user.email="41898282+github-actions[bot]@users.noreply.github.com" \
  commit -q -m "Look reference pictures of ${SHA::8} (${done# })"
for attempt in 1 2 3; do
  if git push -q origin "HEAD:$BRANCH"; then
    echo "the reference pictures (${done# }) committed: $(git rev-parse HEAD)"
    exit 0
  fi
  git pull -q --rebase origin "$BRANCH"
done
echo "::error::the reference pictures not pushed to $BRANCH"
exit 1
