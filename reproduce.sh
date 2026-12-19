#!/usr/bin/env bash
set -euo pipefail

echo "1/3 Starting PostgreSQL..."
docker compose up -d

echo "2/3 Running Testcontainers integration test suite..."
dotnet test -c Release

echo "3/3 Running k6 concurrency & latency benchmarks..."
chmod +x k6/run-benchmarks.sh
./k6/run-benchmarks.sh

