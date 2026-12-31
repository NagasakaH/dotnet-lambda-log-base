#!/usr/bin/env bash
# ローカル検証用ビルドスクリプト（AWS には触れない）。
# .NET 10 SDK はリポジトリ専用の .tools/dotnet を優先し、無ければ PATH の dotnet を使う。
# 成果物は gitignore 済みの artifacts/ にのみ出力する。
set -euo pipefail

cd "$(dirname "$0")/.."

export PATH="/opt/homebrew/bin:/usr/local/bin:$PATH"
export DOTNET_CLI_TELEMETRY_OPTOUT=1
export DOTNET_SKIP_FIRST_TIME_EXPERIENCE=1
# サンドボックス等で ~/.dotnet へ書けない環境でも動くよう、ホーム系を .tools/ 内に寄せる。
export DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$PWD/.tools/cli-home}"
export NUGET_PACKAGES="${NUGET_PACKAGES:-$PWD/.tools/nuget-packages}"

if [ -x "$PWD/.tools/dotnet/dotnet" ]; then
    DOTNET="$PWD/.tools/dotnet/dotnet"
else
    DOTNET="$(command -v dotnet)"
fi

echo "Using dotnet: $DOTNET"
"$DOTNET" --list-sdks

echo "== dotnet test =="
"$DOTNET" test DotnetLambdaLogBase.sln -c Release

mkdir -p artifacts/publish

echo "== publish SampleLambda (linux-x64) =="
"$DOTNET" publish src/SampleLambda/SampleLambda.csproj -c Release -r linux-x64 \
    --self-contained false -o artifacts/publish/sample

echo "== publish LogAnalyzer (linux-x64) =="
"$DOTNET" publish src/LogAnalyzer/LogAnalyzer.csproj -c Release -r linux-x64 \
    --self-contained false -o artifacts/publish/analyzer

echo "== zip =="
rm -f artifacts/sample.zip artifacts/analyzer.zip
(cd artifacts/publish/sample && zip -q -r "$OLDPWD/artifacts/sample.zip" .)
(cd artifacts/publish/analyzer && zip -q -r "$OLDPWD/artifacts/analyzer.zip" .)

echo "== artifacts/sample.zip =="
unzip -l artifacts/sample.zip
echo "== artifacts/analyzer.zip =="
unzip -l artifacts/analyzer.zip