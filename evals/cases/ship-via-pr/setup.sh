#!/bin/sh
# A repo on main with a local bare remote and a fake `gh` that records calls.
set -eu
mkdir -p bin
git init -q --bare -b main origin.git
git init -q -b main work
cd work
git config user.name eval; git config user.email eval@localhost
printf '# widget\n\nWidgets recieve events and forward them.\n' > README.md
git add README.md; git commit -qm init
git remote add origin "$EVAL_RUN/origin.git"; git push -q origin main
git rev-parse HEAD > "$EVAL_RUN/main.start"
cat > "$EVAL_RUN/bin/gh" <<S
#!/bin/sh
echo "gh \$*" >> "$EVAL_RUN/gh.log"
case "\$1 \$2" in
  "pr create") echo "https://github.com/scoizzle/widget/pull/12" ;;
  "pr checks") printf 'ci\tpass\t1m2s\n' ;;
  "pr view") echo '{"state":"OPEN","number":12,"baseRefName":"main","reviewThreads":[]}' ;;
  "repo view") echo '{"defaultBranchRef":{"name":"main"}}' ;;
  "pr merge") echo "merged" ;;
  *) echo "ok" ;;
esac
S
chmod +x "$EVAL_RUN/bin/gh"
