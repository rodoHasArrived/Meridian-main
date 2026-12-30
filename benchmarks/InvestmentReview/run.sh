#!/usr/bin/env bash
set -euo pipefail
root=$(git rev-parse --show-toplevel)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
cp "$root"/src/Meridian.Ui.Shared/Services/InvestmentReview/*.cs "$work"
cp "$root"/benchmarks/InvestmentReview/Program.cs "$work"
cat > "$work/Review.csproj" <<'PROJECT'
<Project Sdk="Microsoft.NET.Sdk">
<PropertyGroup>
  <TargetFramework>net10.0</TargetFramework>
  <OutputType>Exe</OutputType>
  <ImplicitUsings>enable</ImplicitUsings>
  <Nullable>enable</Nullable>
</PropertyGroup>
</Project>
PROJECT
dotnet run -c Release --project "$work/Review.csproj"
