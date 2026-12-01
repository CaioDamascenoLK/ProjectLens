#!/usr/bin/env bash
# Testes de interoperabilidade Kotlin (Lens Mobile) <-> C# (Lens Studio) em qualquer Linux/macOS/WSL.
# Requer: kotlinc, java, dotnet 8, junit4 (opcional, para os testes JUnit).
set -euo pipefail
ROOT="$(cd "$(dirname "$0")/../.." && pwd)"
S="$ROOT/LensMobile/app/src/main/java/com/projectlens/mobile/streaming"
OUT="${TMPDIR:-/tmp}/lens-interop"
mkdir -p "$OUT"
echo "== Compilando nucleo Kotlin do Lens Mobile =="
kotlinc "$S/LensProtocol.kt" "$S/LensCrypto.kt" "$S/SecureChannel.kt" "$S/MediaPackets.kt" "$ROOT/Tools/interop/InteropHarness.kt" -include-runtime -d "$OUT/interop.jar" 2>&1 | grep -v -E "^(Picked up|OpenJDK|warning)" || true
java -jar "$OUT/interop.jar" selftest 2>&1 | grep -v "Picked up"
if [ -f /usr/share/java/junit4.jar ]; then
  echo "== JUnit (SecureChannelTest) =="
  kotlinc "$S/LensProtocol.kt" "$S/LensCrypto.kt" "$S/SecureChannel.kt" "$S/MediaPackets.kt" -d "$OUT/core.jar" 2>/dev/null || true
  kotlinc "$ROOT/LensMobile/app/src/test/java/com/projectlens/mobile/streaming/SecureChannelTest.kt" -cp "$OUT/core.jar:/usr/share/java/junit4.jar" -d "$OUT/junit" 2>/dev/null || true
  java -cp "$OUT/junit:$OUT/core.jar:/usr/share/java/junit4.jar:/usr/share/java/hamcrest-core.jar:$(dirname "$(readlink -f "$(command -v kotlinc)")")/../lib/kotlin-stdlib.jar" org.junit.runner.JUnitCore com.projectlens.mobile.streaming.SecureChannelTest 2>&1 | grep -v "Picked up" | tail -3
fi
echo "== Testes C# + interoperabilidade =="
dotnet build "$ROOT/LensStudio/LensStudio.Tests" -c Release "$@" | grep -E "error|Build succeeded" | sort -u
INTEROP_JAR="$OUT/interop.jar" dotnet run --no-build --project "$ROOT/LensStudio/LensStudio.Tests" -c Release
