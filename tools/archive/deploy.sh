#!/usr/bin/env bash
# Sync the archiver code to the lab server and (re)install its cron entries.
# Usage (from the repo root, Git Bash): bash tools/archive/deploy.sh [ssh-host]
set -euo pipefail
HOST="${1:-lab-195}"

# only the archiver files go to the server; data never comes back through this script
tar -cf - tools/archive/collect.py tools/archive/sites.csv tools/archive/sites-extra.csv tools/archive/README.md \
  | ssh -o BatchMode=yes "$HOST" 'mkdir -p ~/glass-weather/{app,data,logs,secrets} && chmod 700 ~/glass-weather ~/glass-weather/secrets && tar -C ~/glass-weather/app -xf -'

# cron entries are marked so they can be replaced without touching anyone else's lines
ssh -o BatchMode=yes "$HOST" 'bash -s' <<'EOF'
set -e
MARK="# glass-weather-archive"
RUN="cd \$HOME/glass-weather/app && GW_ROOT=\$HOME/glass-weather nice -n 10 ionice -c3 timeout 50m /usr/bin/python3 tools/archive/collect.py"
{ crontab -l 2>/dev/null | grep -v "$MARK" || true
  echo "7 * * * * $RUN >> \$HOME/glass-weather/logs/cron.out 2>&1 $MARK"
  echo "40 8 * * * $RUN --health >> \$HOME/glass-weather/logs/cron.out 2>&1 $MARK"
} | crontab -
echo "installed:"; crontab -l | grep "$MARK"
EOF