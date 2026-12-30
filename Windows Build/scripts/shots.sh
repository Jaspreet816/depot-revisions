#!/bin/zsh -f
# Runs the whole app on a pretend Drive and saves pictures. shots.sh <empty folder> <picture> <picture>
cd ${0:A:h}/..; source scripts/env.sh; mkdir -p $1; T=${1:A}; python3 tests/fake_drive.py > $T/port & F=$!; trap "kill $F" EXIT; sleep 1
D=http://127.0.0.1:$(cat $T/port); curl -s $D/_fault -d '{"many":true}' >/dev/null
dotnet run --project tests/Depot.Shots -v q -- $T $D "${@:2}"
