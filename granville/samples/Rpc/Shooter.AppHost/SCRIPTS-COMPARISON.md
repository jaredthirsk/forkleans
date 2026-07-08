# Shooter AppHost Scripts Comparison

## rl.sh vs rw.sh/rw.ps1

| Feature | rl.sh (Linux) | rw.sh | rw.ps1 |
|---------|---------------|-------|--------|
| **Execution environment** | Bash in WSL2, but uses `dotnet_win` for Windows filesystem | Bash, uses `dotnet-win` | PowerShell, auto-detects WSL vs Windows |
| **Browser monitoring** | Full support (Playwright, screenshots, headless mode) | None | None |
| **Process cleanup** | Uses `kill-shooter-processes.sh` | Uses `k.sh` | Native PowerShell `Stop-Process` |
| **Build mode** | Debug (default) | Debug | Release |
| **CLI options** | Many (`--no-browser`, `--headless`, `--browser-count`, etc.) | None | None |
| **Lines of code** | ~150 | ~10 | ~33 |

## Script Purposes

- **rl.sh** - "Run Linux" but actually hybrid: runs in WSL2/Bash but uses `dotnet_win` for Windows filesystem compatibility. Full-featured with browser monitoring.
- **rw.sh** - "Run Windows" simple bash script using `dotnet-win`
- **rw.ps1** - PowerShell version with WSL auto-detection, runs in Release mode
- **run-linux.sh** - Pure Linux version using native `dotnet` command (for Linux devcontainers or native Linux)

## When to Use

| Scenario | Recommended Script |
|----------|-------------------|
| WSL2 with Windows filesystem (`/mnt/c/...`) | `rl.sh` or `rw.ps1` |
| Pure Linux / Linux devcontainer | `run-linux.sh` |
| Windows PowerShell | `rw.ps1` |
| Quick test without browser monitoring | `rw.sh` or `rw.ps1` |
