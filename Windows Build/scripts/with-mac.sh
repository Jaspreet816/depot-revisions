#!/bin/zsh -f
# with-mac.sh: the real Mac engine and the Windows engine share one pretend Drive, taking turns.
cd "${0:A:h}/.."; W=$PWD; source scripts/env.sh
(cd .. && swift build --build-tests --scratch-path .build/test 2>&1 | grep "error:") & a=$!
dotnet build tests/Depot.Tests -c Release -v q 2>&1 | grep "error" & wait
T=$(mktemp -d $W/temp/mac-win.XXXX); python3 tests/fake_drive.py > $T/port 2>/dev/null & F=$!; trap "kill $F" EXIT; sleep 1
export DEPOT_FOLDER=$T DEPOT_URL=http://127.0.0.1:$(cat $T/port); curl -s $DEPOT_URL/_fault -d '{"many":true}' >/dev/null
mac() { DEPOT_STEP=$1 xcrun xctest -XCTest DepotCoreTests.FleetTests/testWithWindows ../.build/test/out/Products/Debug/DepotCoreTests.xctest > $T/log 2>&1; r=$?; grep -E "error" $T/log; print "Mac $1: $([[ $r == 0 ]] && print ok || print FAILED)"; return $r; }
win() { print -n "Windows $1: "; DEPOT_STEP=$1 tests/Depot.Tests/bin/Release/net10.0/Depot.Tests WithMac; }
mac 1 && win 1 && mac 2 && win 2 && mac 3 && curl -s $DEPOT_URL/_fault -d '{"revoked":false}' >/dev/null && win 3
