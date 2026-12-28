#!/bin/zsh -f
# test.sh [debug|release]: runs every test on the normal build, the optimised one (the one people use), or both at once.
cd "${0:A:h}/.."
if [[ -z $1 ]]; then scripts/test.sh debug & a=$!; scripts/test.sh release & b=$!; wait $a; x=$?; wait $b; exit $((x + $?)); fi
[[ $1 == debug ]] && { d=.build/test; b=$d/out/Products/Debug; o=() } || { d=.build/testrel; b=$d/out/Products/Release; o=(-c release -Xswiftc -enable-testing) }
out=$(swift build --build-tests $o --scratch-path $d 2>&1) || { print -r -- $out | grep "error:" | sort -u; print "$1: BUILD FAILED, nothing was tested"; exit 1 }
for f in Tests/DepotCoreTests/*Tests.swift; do grep -oE "func test\w+" $f | sed "s|func |$b/DepotCoreTests.xctest ${f:t:r}/|"; done | xargs -P 4 -L 1 scripts/one.sh > .build/result-$1
grep -v '^ok$' .build/result-$1; print "$1: $(grep -c '^ok$' .build/result-$1) passed"
! grep -qv '^ok$' .build/result-$1
