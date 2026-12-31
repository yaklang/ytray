#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "$0")" && pwd)"
PROJECT_ROOT="$(cd "$SCRIPT_DIR/.." && pwd)"
OUTPUT_DIR="${1:?usage: render-macos-console.sh OUTPUT_DIR [YTRAY_BINARY]}"
if [[ $# -ge 2 ]]; then
    YTRAY_BINARY="$2"
else
    YTRAY_BINARY="$(swift build --package-path "$PROJECT_ROOT/darwin" --configuration release --show-bin-path)/YTray"
fi
mkdir -p "$OUTPUT_DIR"

render_preview() {
    local screenshot="$2"
    echo "Rendering $screenshot"
    "$YTRAY_BINARY" "$@"
    test -s "$screenshot"
    sips -g pixelWidth -g pixelHeight "$screenshot" >/dev/null
}

for page in instances runtimes network plugins templates mcp system activity settings; do
    render_preview --render-manager "$OUTPUT_DIR/ytray-console-light-$page.png" "$page" --sample-data --light
    render_preview --render-manager "$OUTPUT_DIR/ytray-console-compact-$page.png" "$page" --sample-data --light --compact
done
render_preview --render-manager "$OUTPUT_DIR/ytray-console-compact-detail.png" instances --sample-data --light --compact --show-detail
for page in settings runtimes instances network plugins mcp; do
    render_preview --render-manager "$OUTPUT_DIR/ytray-console-dark-$page.png" "$page" --sample-data
done
for step in 0 1 2 3; do
    render_preview --render-wizard "$OUTPUT_DIR/ytray-console-wizard-$step.png" --sample-data --light --wizard-step "$step"
done
render_preview --render-wizard "$OUTPUT_DIR/ytray-console-wizard-dark-1.png" --sample-data --wizard-step 1

echo "Rendered nine workspace views, minimum window layouts, dark controls and all four wizard steps."
