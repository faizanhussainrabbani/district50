#!/usr/bin/env bash
set -euo pipefail

# District 50 — Apple Silicon macOS Native Metal OpenAI-Compatible Dev Server (ADR-004)
# Exposes http://localhost:8000/v1 with JSON-Schema guided decoding via llama-server (GBNF),
# providing exact HTTP contract parity with Linux/CUDA vLLM.

MODEL_PATH="${1:-${DISTRICT50_GGUF_MODEL:-./models/gemma-4-E2B-it-Q4_K_M.gguf}}"
PORT="${DISTRICT50_LLM_PORT:-8000}"
CTX_SIZE="${DISTRICT50_LLM_CTX:-16384}"

LLAMA_BIN="$(command -v llama-server || true)"
if [[ -z "${LLAMA_BIN}" && -x "./tools/llama/llama-server" ]]; then
  LLAMA_BIN="./tools/llama/llama-server"
fi

if [[ -z "${LLAMA_BIN}" ]]; then
  echo "ERROR: llama-server not found."
  echo "Install llama.cpp with Apple Silicon Metal support via Homebrew:"
  echo "  brew install llama.cpp"
  echo "Or extract prebuilt macOS ARM64 release into ./tools/llama/llama-server."
  exit 1
fi

if [[ ! -f "${MODEL_PATH}" ]]; then
  echo "ERROR: GGUF model file not found at '${MODEL_PATH}'."
  echo "Usage: ./infra/scripts/dev-llm-macos.sh /path/to/gemma-4-E2B-it-Q4_K_M.gguf"
  echo "Or set DISTRICT50_GGUF_MODEL in your environment."
  exit 1
fi

echo "Starting District 50 local Metal inference server on http://127.0.0.1:${PORT}/v1"
echo "Binary: ${LLAMA_BIN} | Model: ${MODEL_PATH} | Context: ${CTX_SIZE} | Thinking Mode: OFF (action turns)"

exec "${LLAMA_BIN}" \
  --model "${MODEL_PATH}" \
  --alias "${DISTRICT50_LLM_ALIAS:-google/gemma-4-E2B-it}" \
  --host 127.0.0.1 \
  --port "${PORT}" \
  --ctx-size "${CTX_SIZE}" \
  --n-gpu-layers 99 \
  --parallel 4 \
  --cont-batching \
  --cache-reuse 256 \
  --reasoning-budget 0
