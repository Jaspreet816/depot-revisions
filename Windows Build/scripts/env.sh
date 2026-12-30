# source this: uses only the tools inside this folder
W=${${(%):-%x}:A:h}/..; W=${W:A}
export DOTNET_ROOT=$W/tools/dotnet NUGET_PACKAGES=$W/tools/packages DOTNET_CLI_HOME=$W/tools/home DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1 AVALONIA_TELEMETRY_OPTOUT=1 PATH=$W/tools/dotnet:$PATH
