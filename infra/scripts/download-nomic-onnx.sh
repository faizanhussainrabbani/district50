#!/usr/bin/env bash
set -euo pipefail

# Downloads official quantized INT8 ONNX weights & WordPiece vocab.txt for nomic-embed-text-v1.5 (ADR-004).
TARGET_DIR="${1:-./models/nomic-embed-text-v1.5}"
mkdir -p "${TARGET_DIR}"

MODEL_URL="https://huggingface.co/nomic-ai/nomic-embed-text-v1.5/resolve/main/onnx/model_quantized.onnx"
VOCAB_URL="https://huggingface.co/nomic-ai/nomic-embed-text-v1.5/resolve/main/vocab.txt"

echo "Downloading nomic-embed-text-v1.5 INT8 ONNX model -> ${TARGET_DIR}/model_quantized.onnx"
curl -fL --retry 3 -o "${TARGET_DIR}/model_quantized.onnx" "${MODEL_URL}"

echo "Downloading WordPiece vocab.txt -> ${TARGET_DIR}/vocab.txt"
curl -fL --retry 3 -o "${TARGET_DIR}/vocab.txt" "${VOCAB_URL}"

echo "Done! Verified files:"
ls -lh "${TARGET_DIR}/model_quantized.onnx" "${TARGET_DIR}/vocab.txt"
