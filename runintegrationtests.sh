#!/bin/bash

# This script:
# - Builds the Generator solution in Release mode
# - Starts GAPIC Showcase
# - Runs integration tests for the Generator projects in Release mode
# - Tears down GAPIC Showcase on exit

set -e

cd "$(dirname "$0")"

export DOTNET_NOLOGO=true

CONFIG=Release
DOTNET_BUILD_ARGS="-c $CONFIG"
DOTNET_TEST_ARGS="--no-build $DOTNET_BUILD_ARGS"

echo "Building the solution in $CONFIG mode"
dotnet build $DOTNET_BUILD_ARGS Generator.sln

cleanup() {
  echo "Tearing down GAPIC Showcase"
  if [ -f showcase.pid ]; then
    kill "$(cat showcase.pid)" 2>/dev/null || true
    rm -f showcase.pid
  fi
  if command -v certutil.exe >/dev/null 2>&1; then
    echo "Cleaning up Cert Store" # will only run on windows
    certutil -delstore Root "Showcase Auto TLS CA" >/dev/null 2>&1 || true
    certutil -user -delstore Root "Showcase Auto TLS CA" >/dev/null 2>&1 || true
  fi
  rm -f showcase-ca.pem showcase-mlkem1024-ca.pem openssl-mlkem1024.cnf gapic-showcase gapic-showcase.exe
}
trap cleanup EXIT

trust_showcase_ca() {
  local ca_file="$1"
  # We need to wait for the showcase cert to be created before running tests
  # that rely on tls
  for i in {1..50}; do
    [ -s "$ca_file" ] && break
    sleep 0.1
  done
  if [ ! -s "$ca_file" ]; then
    echo "Timed out waiting for Showcase CA cert: $ca_file" >&2
    exit 1
  fi

  # Trust Showcase's self-signed CA for TLS:
  # - Linux/macOS: .NET OpenSSL honors SSL_CERT_FILE without modifying OS stores.
  # - Windows: SChannel requires importing the CA (LocalMachine for elevated CI, CurrentUser for local dev).
  if [[ "$OSTYPE" == "linux-gnu"* || "$OSTYPE" == "darwin"* ]]; then
    export SSL_CERT_FILE="$PWD/$ca_file"
  else
    certutil -delstore Root "Showcase Auto TLS CA" >/dev/null 2>&1 || true
    certutil -user -delstore Root "Showcase Auto TLS CA" >/dev/null 2>&1 || true
    certutil -f -addstore Root "$ca_file" >/dev/null 2>&1 || certutil -user -f -addstore Root "$ca_file" >/dev/null 2>&1 || true
  fi
}

echo "Setup GAPIC Showcase with TLS for integration tests"
rm -f showcase-ca.pem
./startshowcase.sh --port :7469 --tls --ca-cert-output-file showcase-ca.pem
trust_showcase_ca showcase-ca.pem

export SHOWCASE_ENDPOINT=https://localhost:7469
dotnet test $DOTNET_TEST_ARGS Google.Api.Generator.IntegrationTests

echo "Setup GAPIC Showcase pinned to ML-KEM-1024 (0x0202) for pure PQC tests"
rm -f showcase-mlkem1024-ca.pem
./startshowcase.sh --port :7469 --tls --tls-groups 0x0202 --ca-cert-output-file showcase-mlkem1024-ca.pem
trust_showcase_ca showcase-mlkem1024-ca.pem

unset SHOWCASE_ENDPOINT

echo "Running ML-KEM-1024 negative tests (unconfigured default client)"
env -u OPENSSL_CONF SHOWCASE_MLKEM1024_ENDPOINT=https://localhost:7469 \
  dotnet test $DOTNET_TEST_ARGS --filter "FullyQualifiedName~TestMlKem1024DefaultRejected" Google.Api.Generator.IntegrationTests

if [[ "$OSTYPE" == "linux-gnu"* ]]; then
  echo "Running ML-KEM-1024 opt-in tests on Linux via OPENSSL_CONF (Groups = MLKEM1024)"
  cat > openssl-mlkem1024.cnf <<'EOF'
openssl_conf = openssl_init

[openssl_init]
ssl_conf = ssl_module

[ssl_module]
system_default = tls_system_default

[tls_system_default]
Groups = MLKEM1024
EOF

  # Run in a fresh dotnet process so libcrypto reads OPENSSL_CONF at initialization.
  OPENSSL_CONF="$PWD/openssl-mlkem1024.cnf" \
  SHOWCASE_MLKEM1024_ENDPOINT=https://localhost:7469 \
    dotnet test $DOTNET_TEST_ARGS --filter "FullyQualifiedName~TestMlKem1024OptInNegotiation" Google.Api.Generator.IntegrationTests
fi

echo "Integration testing completed"
