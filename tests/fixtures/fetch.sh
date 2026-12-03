#!/usr/bin/env bash
# Downloads the real mods that suites of their own test against, each into a folder of its own
# beside fixtures/Mods, so the other suites run on a vanilla game:
#   Toolsmith  for ToolsmithTests
#   Clayworks  for ClayworksTests
# They are other authors' work, so they are fetched rather than kept in this repository. Each hash
# is of the release as downloaded on the date given; ModDB publishes none.
set -euo pipefail

here="$(cd "$(dirname "$0")" && pwd)"

fetch() {
    local dir="$here/$1"
    mkdir -p "$dir"
    [ -f "$dir/$2" ] && { echo "have  $2"; return; }
    echo "fetch $2"
    curl -fsSL -o "$dir/$2.part" "$3"
    echo "$4  $dir/$2.part" | sha256sum -c --quiet
    mv "$dir/$2.part" "$dir/$2"
}

# 2026-10-22
fetch Toolsmith toolsmith_1.2.19.zip \
    "https://moddbcdn.vintagestory.at/toolsmith_1.2.19_1de2759331b979e6dd37568bab636cc5.zip?dl=toolsmith_1.2.19.zip" \
    325ead64a9192ea7426d017e1c5141286f860f95c3af5dd34b79ad14f060974b

# 2026-12-02
fetch Clayworks clayworks_0.6.1.zip \
    "https://moddbcdn.vintagestory.at/clayworks_0.6.1_3a45ebb4a6cffb9f37862a5c8b281bf2.zip?dl=clayworks_0.6.1.zip" \
    b98f182c8a9aae9fc2f4c34e9061c685699e454eb9e0383b52f9b63d6a55b9cd
