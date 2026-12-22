#!/bin/bash
set -euo pipefail

if [[ $# -ne 1 ]] || [[ -z "$1" ]]; then
  echo "usage: $0 <output-directory>" >&2
  exit 2
fi
OutDir=$(realpath -m -- "$1")
install -d -- "$OutDir"
if [[ ! -d "$OutDir" ]] || [[ -L "$OutDir" ]]; then
  echo "output directory must be a real directory" >&2
  exit 1
fi
BUILD_TMP=$(mktemp -d "${TMPDIR:-/tmp}/miningcore-native.XXXXXXXX")
trap 'rm -rf -- "$BUILD_TMP"' EXIT
shopt -s nullglob
old_libraries=("$OutDir"/*.so)
rm -f -- "${old_libraries[@]}"

export UNAME_S=$(uname -s)
export UNAME_P=$(uname -m || uname -p)

AES=$(../Native/check_cpu.sh aes && echo -maes || echo)
SSE2=$(../Native/check_cpu.sh sse2 && echo -msse2 || echo)
SSE3=$(../Native/check_cpu.sh sse3 && echo -msse3 || echo)
SSSE3=$(../Native/check_cpu.sh ssse3 && echo -mssse3 || echo)
PCLMUL=$(../Native/check_cpu.sh pclmul && echo -mpclmul || echo)
AVX=$(../Native/check_cpu.sh avx && echo -mavx || echo)
AVX2=$(../Native/check_cpu.sh avx2 && echo -mavx2 || echo)
AVX512F=$(../Native/check_cpu.sh avx512f && echo -mavx512f || echo)

export CPU_FLAGS="$AES $SSE2 $SSE3 $SSSE3 $PCLMUL $AVX $AVX2 $AVX512F"

HAVE_AES=$(../Native/check_cpu.sh aes && echo -D__AES__ || echo)
HAVE_SSE2=$(../Native/check_cpu.sh sse2 && echo -DHAVE_SSE2 || echo)
HAVE_SSE3=$(../Native/check_cpu.sh sse3 && echo -DHAVE_SSE3 || echo)
HAVE_SSSE3=$(../Native/check_cpu.sh ssse3 && echo -DHAVE_SSSE3 || echo)
HAVE_PCLMUL=$(../Native/check_cpu.sh pclmul && echo -DHAVE_PCLMUL || echo)
HAVE_AVX=$(../Native/check_cpu.sh avx && echo -DHAVE_AVX || echo)
HAVE_AVX2=$(../Native/check_cpu.sh avx2 && echo -DHAVE_AVX2 || echo)
HAVE_AVX512F=$(../Native/check_cpu.sh avx512f && echo -DHAVE_AVX512F || echo)

export HAVE_FEATURE="$HAVE_AES $HAVE_SSE2 $HAVE_SSE3 $HAVE_SSSE3 $HAVE_PCLMUL $HAVE_AVX $HAVE_AVX2 $HAVE_AVX512F"

BUILD_JOBS=${BUILD_JOBS:-$(nproc)}
RANDOMX_COMMIT=102f8acf90a7649ada410de5499a7ec62e49e1da
PANTHERA_COMMIT=12ce56720e11667e80267edbc7a035a666afa7c2

(cd ../Native/libmultihash && make clean && make -j"$BUILD_JOBS") && mv ../Native/libmultihash/libmultihash.so "$OutDir"
(cd ../Native/libbeamhash && make clean && make -j"$BUILD_JOBS") && mv ../Native/libbeamhash/libbeamhash.so "$OutDir"
(cd ../Native/libetchash && make clean && make -j"$BUILD_JOBS") && mv ../Native/libetchash/libetchash.so "$OutDir"
(cd ../Native/libethhash && make clean && make -j"$BUILD_JOBS") && mv ../Native/libethhash/libethhash.so "$OutDir"
(cd ../Native/libethhashb3 && make clean && make -j"$BUILD_JOBS") && mv ../Native/libethhashb3/libethhashb3.so "$OutDir"
(cd ../Native/libubqhash && make clean && make -j"$BUILD_JOBS") && mv ../Native/libubqhash/libubqhash.so "$OutDir"
(cd ../Native/libcryptonote && make clean && make -j"$BUILD_JOBS") && mv ../Native/libcryptonote/libcryptonote.so "$OutDir"
(cd ../Native/libcryptonight && make clean && make -j"$BUILD_JOBS") && mv ../Native/libcryptonight/libcryptonight.so "$OutDir"
(cd ../Native/libverushash && make clean && make -j"$BUILD_JOBS") && mv ../Native/libverushash/libverushash.so "$OutDir"
(cd ../Native/libfiropow && make clean && make -j"$BUILD_JOBS") && mv ../Native/libfiropow/libfiropow.so "$OutDir"
(cd ../Native/libkawpow && make clean && make -j"$BUILD_JOBS") && mv ../Native/libkawpow/libkawpow.so "$OutDir"
(cd ../Native/libmeowpow && make clean && make -j"$BUILD_JOBS") && mv ../Native/libmeowpow/libmeowpow.so "$OutDir"
(cd ../Native/libdero && make clean && make -j"$BUILD_JOBS") && mv ../Native/libdero/libdero.so "$OutDir"
(cd ../Native/libcortexcuckoocycle && make clean && make -j"$BUILD_JOBS") && mv ../Native/libcortexcuckoocycle/libcortexcuckoocycle.so "$OutDir"
(cd ../Native/libprogpowz && make clean && make -j"$BUILD_JOBS") && mv ../Native/libprogpowz/libprogpowz.so "$OutDir"
(cd ../Native/libzanonote && make clean && make -j"$BUILD_JOBS") && mv ../Native/libzanonote/libzanonote.so "$OutDir"
(cd ../Native/libmeraki && make clean && make -j"$BUILD_JOBS") && mv ../Native/libmeraki/libmeraki.so "$OutDir"
(cd ../Native/libphihash && make clean && make -j"$BUILD_JOBS") && mv ../Native/libphihash/libphihash.so "$OutDir"
(cd ../Native/libsccpow && make clean && make -j"$BUILD_JOBS") && mv ../Native/libsccpow/libsccpow.so "$OutDir"

((cd "$BUILD_TMP" && git clone --no-checkout https://github.com/bitcoin-ABC/secp256k1 && cd secp256k1 && git checkout 04fabb44590c10a19e35f044d11eb5058aac65b2 && test "$(git rev-parse HEAD)" = 04fabb44590c10a19e35f044d11eb5058aac65b2 && mkdir build && cd build && cmake -GNinja .. -DCMAKE_C_FLAGS=-fPIC -DSECP256K1_ENABLE_MODULE_RECOVERY=OFF -DSECP256K1_ENABLE_COVERAGE=OFF -DSECP256K1_ENABLE_MODULE_SCHNORR=ON && ninja) && (cd ../Native/libnexapow && cp "$BUILD_TMP/secp256k1/build/libsecp256k1.a" . && make clean && make -j"$BUILD_JOBS") && mv ../Native/libnexapow/libnexapow.so "$OutDir")
((cd "$BUILD_TMP" && git clone --no-checkout https://github.com/tevador/RandomX && cd RandomX && git checkout "$RANDOMX_COMMIT" && test "$(git rev-parse HEAD)" = "$RANDOMX_COMMIT" && mkdir build && cd build && cmake -DARCH=native -DCMAKE_C_FLAGS=-Wa,--noexecstack -DCMAKE_CXX_FLAGS=-Wa,--noexecstack .. && make -j"$BUILD_JOBS") && (cd ../Native/librandomx && cp "$BUILD_TMP/RandomX/build/librandomx.a" . && make clean && make -j"$BUILD_JOBS") && mv ../Native/librandomx/librandomx.so "$OutDir")
((cd "$BUILD_TMP" && git clone --no-checkout https://github.com/arqma/RandomARQ && cd RandomARQ && git checkout 3bcb6bafe63d70f8e6f78a0d431e71be2b638083 && test "$(git rev-parse HEAD)" = 3bcb6bafe63d70f8e6f78a0d431e71be2b638083 && mkdir build && cd build && cmake -DARCH=native -DCMAKE_C_FLAGS=-Wa,--noexecstack -DCMAKE_CXX_FLAGS=-Wa,--noexecstack .. && make -j"$BUILD_JOBS" randomx) && (cd ../Native/librandomarq && cp "$BUILD_TMP/RandomARQ/build/librandomx.a" . && make clean && make -j"$BUILD_JOBS") && mv ../Native/librandomarq/librandomarq.so "$OutDir")
((cd "$BUILD_TMP" && git clone --no-checkout https://github.com/scala-network/Panthera && cd Panthera && git checkout "$PANTHERA_COMMIT" && test "$(git rev-parse HEAD)" = "$PANTHERA_COMMIT" && mkdir build && cd build && cmake -DARCH=native .. && make -j"$BUILD_JOBS" randomx) && (cd ../Native/libpanthera && cp "$BUILD_TMP/Panthera/build/librandomx.a" . && make clean && make -j"$BUILD_JOBS") && mv ../Native/libpanthera/libpanthera.so "$OutDir")

expected_libraries=(
  libmultihash.so libbeamhash.so libetchash.so libethhash.so libethhashb3.so
  libubqhash.so libcryptonote.so libcryptonight.so libverushash.so libfiropow.so
  libkawpow.so libmeowpow.so libdero.so libcortexcuckoocycle.so libprogpowz.so
  libzanonote.so libmeraki.so libphihash.so libsccpow.so libnexapow.so
  librandomx.so librandomarq.so libpanthera.so
)
for library in "${expected_libraries[@]}"; do
  if [[ ! -f "$OutDir/$library" ]] || [[ -L "$OutDir/$library" ]] || [[ ! -s "$OutDir/$library" ]]; then
    echo "native build did not produce regular non-empty $library" >&2
    exit 1
  fi
done
