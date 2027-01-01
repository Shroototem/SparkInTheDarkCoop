#!/usr/bin/env bash
# Builds the mod into Output/SparkInTheDarkCoop.dll. Further arguments go to dotnet, like -p:GameDir="/path/to/Spark in the Dark".
set -e
cd "$(dirname "$0")"
GAME="${SPARK_DIR:-$HOME/.local/share/Steam/steamapps/common/Spark in the Dark}"
for a in "$@"; do case "$a" in -p:GameDir=*) GAME="${a#-p:GameDir=}";; esac; done
# A copy of the game's code with everything public, to compile against.
dotnet run --project tools/Publicizer -- obj/publicized "$GAME/Spark in the Dark_Data/Managed/Assembly-CSharp.dll"
dotnet build SparkInTheDarkCoop.csproj -c Release -nologo -v q "$@"
