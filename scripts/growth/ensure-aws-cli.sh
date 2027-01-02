#!/usr/bin/env bash
# Install AWS CLI v2 under ~/.local/bin when missing (Cloud Agent pods often ship without `aws`).
set -euo pipefail
LOCAL_BIN="${HOME}/.local/bin"
AWS_BIN="${LOCAL_BIN}/aws"
if [[ -x "${AWS_BIN}" ]]; then
  exit 0
fi
if command -v aws >/dev/null 2>&1; then
  exit 0
fi
mkdir -p "${LOCAL_BIN}"
TMP="${TMPDIR:-/tmp}/awscliv2-install-$$"
rm -rf "${TMP}"
mkdir -p "${TMP}"
curl -fsSL "https://awscli.amazonaws.com/awscli-exe-linux-x86_64.zip" -o "${TMP}/awscliv2.zip"
unzip -q "${TMP}/awscliv2.zip" -d "${TMP}"
"${TMP}/aws/install" -i "${HOME}/.local/aws-cli" -b "${LOCAL_BIN}"
rm -rf "${TMP}"