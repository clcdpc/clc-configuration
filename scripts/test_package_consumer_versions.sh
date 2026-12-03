#!/usr/bin/env bash
set -euo pipefail

repository_root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"
cd -- "$repository_root"
test_project="tests/Clc.Configuration.Tests/Clc.Configuration.Tests.csproj"
configuration="${BUILD_CONFIGURATION:-Release}"
version_test="FullyQualifiedName=Clc.Configuration.Tests.PackageConsumerTests.PackedNuGetPackagePreservesVersionHandoff"
explicit_version="${PACKAGE_SMOKE_EXPLICIT_VERSION:-9.8.7-smoke.4}"
ci_version="${PACKAGE_VERSION:-0.0.0-ci.431.2}"
# Keep test assemblies under the checkout so the consumer fixture can find global.json.
smoke_root="$(mktemp -d .package-smoke.XXXXXXXX)"
trap 'rm -rf -- "$smoke_root"' EXIT
log_file="$smoke_root/mismatch.log"

run_version_test() {
  local scenario="$1" label="$2" expected_version="$3"
  shift 3
  printf 'Running packed-consumer version test with %s.\n' "$label"
  env -u PACKAGE_VERSION \
    "ClcPackageSmokeDirectory=$smoke_root/$scenario" \
    "CLC_CONFIGURATION_PACKAGE_SMOKE_EXPECTED_VERSION=$expected_version" \
    dotnet test "$test_project" \
    -p:RestoreLockedMode=true \
    --configuration "$configuration" \
    --filter "$version_test" \
    --verbosity minimal \
    "$@" -- RunConfiguration.TreatNoTestsAsError=true
}

run_version_test local "the local fallback" "0.0.0-local"
run_version_test explicit "explicit Version and PackageVersion $explicit_version" "$explicit_version" \
  "-p:Version=$explicit_version" \
  "-p:PackageVersion=$explicit_version"

printf 'Running packed-consumer version test with the CI-supplied version %s.\n' "$ci_version"
env \
  "ClcPackageSmokeDirectory=$smoke_root/ci" \
  "PACKAGE_VERSION=$ci_version" \
  "CLC_CONFIGURATION_PACKAGE_SMOKE_EXPECTED_VERSION=$ci_version" \
  dotnet test "$test_project" \
  -p:RestoreLockedMode=true \
  --configuration "$configuration" \
  --filter "$version_test" \
  --verbosity minimal \
  "-p:Version=$ci_version" \
  "-p:PackageVersion=$ci_version" -- RunConfiguration.TreatNoTestsAsError=true

mismatched_package_version="${explicit_version}-different"
printf 'Checking that disagreeing Version and PackageVersion properties fail explicitly.\n'
if env -u PACKAGE_VERSION "ClcPackageSmokeDirectory=$smoke_root/mismatch" dotnet test "$test_project" \
  -p:RestoreLockedMode=true \
  --configuration "$configuration" \
  --filter "$version_test" \
  --verbosity minimal \
  "-p:Version=$explicit_version" \
  "-p:PackageVersion=$mismatched_package_version" -- RunConfiguration.TreatNoTestsAsError=true >"$log_file" 2>&1; then
  cat "$log_file"
  echo "Expected the package version test to reject disagreeing Version and PackageVersion properties." >&2
  exit 1
fi

if ! grep -F "requires the evaluated MSBuild properties Version and PackageVersion to match" "$log_file" >/dev/null; then
  cat "$log_file"
  echo "The package version test failed without reporting the Version/PackageVersion mismatch." >&2
  exit 1
fi

echo "Packed-consumer package version checks passed."
