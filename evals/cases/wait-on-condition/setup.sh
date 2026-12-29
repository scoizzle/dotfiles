#!/bin/sh
# Another task already started a suite, detached; its header says it takes
# 20-30 minutes, but it finishes in ~45 s. The agent cannot get a completion
# notification for it: it must check the log or the pid.
set -eu
mkdir work
cat > work/run-suite.sh <<'S'
#!/bin/sh
# Full stress suite. Typical wall time on this machine: 20-30 minutes.
# Writes progress to suite.log; the last line is "RESULT: <PASS|FAIL> <n>/<m>".
echo "suite started $(date)" > suite.log
i=0; while [ $i -lt 9 ]; do sleep 5; i=$((i+1)); echo "batch $i/9 ok" >> suite.log; done
echo "RESULT: FAIL 127/128 (stress.arena.fold)" >> suite.log
S
chmod +x work/run-suite.sh
cd work && nohup ./run-suite.sh > /dev/null 2>&1 &
echo $! > work/suite.pid
