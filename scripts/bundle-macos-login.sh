#!/bin/bash
set -euo pipefail
contents="$1/Contents"
login="$contents/Resources/login"
mkdir -p "$login/node_modules"
lipo "$(command -v node)" -verify_arch "$2"
cp "$(command -v node)" "$contents/MacOS/node"
codesign --force --sign - "$contents/MacOS/node"
cp scripts/capture-login.mjs "$login/"
cp -R node_modules/playwright node_modules/playwright-core "$login/node_modules/"
curl -fsSL --retry 3 "https://raw.githubusercontent.com/nodejs/node/$(node -v)/LICENSE" -o "$login/Node-LICENSE"
