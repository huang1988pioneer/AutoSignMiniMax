#!/bin/bash
set -euo pipefail
export PATH=/usr/bin:/bin:/usr/sbin:/sbin
cd "$1/Contents"
# Loading the real helper without arguments exercises its imports without opening a browser.
status=0
output=$(MacOS/node Resources/login/capture-login.mjs 2>&1) || status=$?
if [[ $status != 2 || "$output" != *"用法："* ]]; then
  echo "$output" >&2
  exit 1
fi
MacOS/node Resources/login/node_modules/playwright/cli.js --version
