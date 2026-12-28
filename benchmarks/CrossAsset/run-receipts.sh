#!/usr/bin/env bash
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cp benchmarks/CrossAsset/ReceiptReplay.cs "$work/"
cat > "$work/Benchmark.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$(Root)/src/Meridian.Ui.Shared/Meridian.Ui.Shared.csproj" />
  </ItemGroup>
</Project>
PROJECT
dotnet build "$work/Benchmark.csproj" -m:1 -c Release -p:Root="$PWD" "$@" >&2
dotnet "$work/bin/Release/net10.0/Benchmark.dll"
