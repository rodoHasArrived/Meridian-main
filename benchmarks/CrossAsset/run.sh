#!/usr/bin/env bash
set -euo pipefail
cd "$(git rev-parse --show-toplevel)"
root=$PWD
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
base=cd95281157acd4c0156d8938a407f48f24b29b8b
git show "$base:src/Meridian.Storage/FixedIncome/BondWorkspaceSnapshotStore.cs" |
    sed 's/BondWorkspaceSnapshotStore/BaselineStore/g' > "$work/Baseline.cs"
cp benchmarks/CrossAsset/Program.cs benchmarks/CrossAsset/Runoff.cs "$work/"
cat > "$work/Benchmark.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <TargetFramework>net10.0</TargetFramework>
    <OutputType>Exe</OutputType>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
  </PropertyGroup>
  <ItemGroup>
    <ProjectReference Include="$(Root)/src/Meridian.Storage/Meridian.Storage.csproj" />
    <ProjectReference Include="$(Root)/src/Meridian.Instruments/Meridian.Instruments.csproj" />
    <Compile Include="$(Root)/tests/Meridian.Tests/SyntheticFinance/Treasury/CrossAssetDecision.cs" />
    <Compile Include="$(Root)/tests/Meridian.Tests/SyntheticFinance/Treasury/CrossAssetSearch.cs" />
  </ItemGroup>
</Project>
PROJECT
dotnet build "$work/Benchmark.csproj" -m:1 -c Release -p:Root="$root" "$@" >&2
dotnet "$work/bin/Release/net10.0/Benchmark.dll"
