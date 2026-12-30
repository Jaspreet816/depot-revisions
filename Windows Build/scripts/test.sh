#!/bin/zsh -f
# test.sh [part of a test name]
cd "${0:A:h}/.."; source scripts/env.sh
dotnet build tests/Depot.Tests -c Release -v q 2>&1 | grep -E "error|warning" | sort -u
exec tests/Depot.Tests/bin/Release/net10.0/Depot.Tests $@
