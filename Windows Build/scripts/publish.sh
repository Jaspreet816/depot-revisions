#!/bin/zsh -f
# Makes release/Depot, ready to copy to a PC.
set -e; cd ${0:A:h}/..; source scripts/env.sh
dotnet publish src/Depot -c Release -r win-x64 --self-contained -p:PublishReadyToRun=true -p:DebugType=none -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o release/Depot -v q --nologo
