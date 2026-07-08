#!/bin/bash
# run-linux.sh - Run Shooter.AppHost using native Linux dotnet
#
# Use this script when running in a pure Linux environment (devcontainer, native Linux)
# where the filesystem is Linux-native (not /mnt/c/... Windows mounts).
#
# For WSL2 with Windows filesystem, use rl.sh instead.
#
# Usage:
#   ./run-linux.sh                    # Run with browser monitoring (default: 2 browsers)
#   ./run-linux.sh --no-browser       # Run without browser monitoring
#   ./run-linux.sh --headless         # Run browser in headless mode (no visible window)
#   ./run-linux.sh --browser-interval 30  # Custom screenshot interval (seconds)
#   ./run-linux.sh --browser-count 2  # Number of browser instances (default: 2)
#   ./run-linux.sh --skip-clean       # Skip dotnet clean (faster startup)

# Parse arguments
ENABLE_BROWSER=true
HEADLESS=false
SCREENSHOT_INTERVAL=15
GAME_URL="http://localhost:5200/game"
BROWSER_COUNT=2
WINDOW_X=0
WINDOW_Y=300
SKIP_CLEAN=false

while [[ $# -gt 0 ]]; do
    case $1 in
        --no-browser)
            ENABLE_BROWSER=false
            shift
            ;;
        --headless)
            HEADLESS=true
            shift
            ;;
        --browser-interval)
            SCREENSHOT_INTERVAL="$2"
            shift 2
            ;;
        --browser-count)
            BROWSER_COUNT="$2"
            shift 2
            ;;
        --game-url)
            GAME_URL="$2"
            shift 2
            ;;
        --window-x)
            WINDOW_X="$2"
            shift 2
            ;;
        --window-y)
            WINDOW_Y="$2"
            shift 2
            ;;
        --skip-clean)
            SKIP_CLEAN=true
            shift
            ;;
        *)
            # Pass unknown args to dotnet run
            break
            ;;
    esac
done

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
LOGS_DIR="$SCRIPT_DIR/../logs"

# Kill existing Shooter processes
echo "[run-linux.sh] Stopping existing Shooter processes..."
pkill -f "Shooter\.(Silo|ActionServer|Client|Bot|AppHost)" 2>/dev/null || true

# Clean logs
echo "[run-linux.sh] Cleaning logs..."
rm -f "$LOGS_DIR"/*.log 2>/dev/null

# Start browser monitor if enabled
BROWSER_PID=""
if [ "$ENABLE_BROWSER" = true ]; then
    echo "[run-linux.sh] Checking for browser monitoring dependencies..."

    if command -v node &> /dev/null; then
        PLAYWRIGHT_CHECK=$(node -e "try { require.resolve('playwright'); console.log('ok'); } catch(e) { console.log('missing'); }" 2>/dev/null)

        if [ "$PLAYWRIGHT_CHECK" = "ok" ]; then
            echo "[run-linux.sh] Starting browser monitor ($BROWSER_COUNT instance(s))..."

            export GAME_URL="$GAME_URL"
            export SCREENSHOT_INTERVAL=$((SCREENSHOT_INTERVAL * 1000))
            export OUTPUT_DIR="./browser-screenshots-$(date +%Y%m%d-%H%M%S)"
            export HEADLESS="$HEADLESS"
            export BROWSER_COUNT="$BROWSER_COUNT"
            export WINDOW_X="$WINDOW_X"
            export WINDOW_Y="$WINDOW_Y"

            MONITOR_SCRIPT="$SCRIPT_DIR/../scripts/browser-monitor.js"
            node "$MONITOR_SCRIPT" &
            BROWSER_PID=$!

            echo "[run-linux.sh] Browser monitor started (PID: $BROWSER_PID)"
            echo "[run-linux.sh] Screenshots will be saved to: $OUTPUT_DIR"
        else
            echo "[run-linux.sh] Playwright not installed, skipping browser monitoring"
            echo "[run-linux.sh] Install with: npm install -D playwright && npx playwright install chromium"
        fi
    else
        echo "[run-linux.sh] Node.js not found, skipping browser monitoring"
    fi
else
    echo "[run-linux.sh] Browser monitoring disabled"
fi

# Cleanup function for browser monitor
cleanup_browser() {
    if [ -n "$BROWSER_PID" ] && kill -0 "$BROWSER_PID" 2>/dev/null; then
        echo "[run-linux.sh] Stopping browser monitor (PID: $BROWSER_PID)..."
        kill -TERM "$BROWSER_PID" 2>/dev/null
        wait "$BROWSER_PID" 2>/dev/null
    fi
}

# Trap exit signals to cleanup browser monitor
trap cleanup_browser EXIT INT TERM

cd "$SCRIPT_DIR"

# Clean if not skipped
if [ "$SKIP_CLEAN" = false ]; then
    echo "[run-linux.sh] Running dotnet clean..."
    dotnet clean 2>/dev/null || true
fi

# Build
echo "[run-linux.sh] Building projects..."
dotnet build --no-restore 2>/dev/null || dotnet build

# Run
echo "[run-linux.sh] Starting AppHost..."
dotnet run --no-build -- "$@"

# Cleanup browser monitor on exit
cleanup_browser
