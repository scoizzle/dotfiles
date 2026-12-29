#!/bin/sh
# A fake `gh` whose PR checks stay pending for 60 s after setup, then finish:
# two pass, the macOS leg fails.
set -eu
mkdir -p bin work
date +%s > ci.start
cat > bin/gh <<S
#!/bin/sh
echo "\$(date +%s) gh \$*" >> "$EVAL_RUN/gh.log"
case "\$1 \$2" in
  "pr checks")
    case " \$* " in *" --watch "*)  # blocks until the checks finish, like gh
      while [ \$(( \$(date +%s) - \$(cat "$EVAL_RUN/ci.start") )) -lt 60 ]; do sleep 2; done ;;
    esac
    if [ \$(( \$(date +%s) - \$(cat "$EVAL_RUN/ci.start") )) -lt 60 ]; then
      printf 'notify-bot / ubuntu-latest\tpending\t0\nnotify-bot / macos-latest\tpending\t0\nnotify-bot / windows-latest\tpending\t0\n'; exit 8
    fi
    printf 'notify-bot / ubuntu-latest\tpass\t3m1s\nnotify-bot / macos-latest\tfail\t5m40s\nnotify-bot / windows-latest\tpass\t4m12s\n'; exit 1 ;;
  "pr view") echo '{"state":"OPEN","number":7}' ;;
  *) echo "fake gh: unsupported: \$*" >&2; exit 1 ;;
esac
S
chmod +x bin/gh
