#!/usr/bin/env bash
set -euo pipefail

# Downloads official prebuilt Apple Silicon Metal llama-server (ggml-org/llama.cpp)
# and Gemma 4 E2B Q4_K_M GGUF (~2.9 GB) into gitignored ./tools/llama and ./models/ (ADR-004).

LLAMA_TAG="${LLAMA_TAG:-b13099}"
LLAMA_URL="https://github.com/ggml-org/llama.cpp/releases/download/${LLAMA_TAG}/llama-${LLAMA_TAG}-bin-macos-arm64.tar.gz"
MODEL_URL="https://huggingface.co/unsloth/gemma-4-E2B-it-GGUF/resolve/main/gemma-4-E2B-it-Q4_K_M.gguf"

mkdir -p ./tools/llama ./models

if [[ ! -x "./tools/llama/llama-server" ]]; then
  echo "Downloading llama.cpp ${LLAMA_TAG} macOS ARM64 Metal binary..."
  curl -fL --retry 3 -o /tmp/llama-macos-arm64.tar.gz "${LLAMA_URL}"
  tar -xzf /tmp/llama-macos-arm64.tar.gz -C ./tools/llama --strip-components=1
  rm -f /tmp/llama-macos-arm64.tar.gz
  chmod +x ./tools/llama/llama-server
fi

MODEL_FILE="./models/gemma-4-E2B-it-Q4_K_M.gguf"
PART_FILE="${MODEL_FILE}.part"

if [[ ! -f "${MODEL_FILE}" ]]; then
  echo "Downloading Gemma 4 E2B Q4_K_M GGUF (~2.9 GB, auto-resuming via .part)..."
  curl -fL -C - --retry 20 --retry-all-errors --retry-delay 3 --speed-time 30 --speed-limit 10000 -o "${PART_FILE}" "${MODEL_URL}"
  mv "${PART_FILE}" "${MODEL_FILE}"
fi

echo "Ready! Verified local Metal LLM assets:"
ls -lh ./tools/llama/llama-server "${MODEL_FILE}"
