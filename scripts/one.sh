#!/bin/zsh -f
# one.sh <bundle> <class/test>: runs one test, with a 30 second limit. Prints only problems.
log=.build/logs/${1:h:t}-${2:t}.log; mkdir -p .build/logs
xcrun xctest -XCTest "DepotCoreTests.$2" "$1" > $log 2>&1 & p=$!
for k in {1..150}; do kill -0 $p 2>/dev/null || break; sleep 0.2; done
if kill -0 $p 2>/dev/null; then kill -9 $p; print "HUNG ${1:h:t} $2"; else wait $p; r=$?; [[ $r == 0 ]] && print ok || { print "FAILED($r) ${1:h:t} $2"; grep error: $log | cut -c1-300; }; fi
