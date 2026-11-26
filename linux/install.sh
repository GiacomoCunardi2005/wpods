#!/usr/bin/env bash
# Per-user installation of the extracted Linux archive. No root or driver changes.
set -euo pipefail
source_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
data_home=${XDG_DATA_HOME:-"$HOME/.local/share"}
config_home=${XDG_CONFIG_HOME:-"$HOME/.config"}
app_dir="$data_home/wpods"
desktop_dir="$data_home/applications"
autostart="$config_home/autostart/wpods.desktop"
case "$data_home$config_home" in
  *$'\n'*|*$'\r'*) echo 'XDG paths must not contain line breaks.' >&2; exit 1 ;;
esac
if [[ "$data_home" != /* || "$config_home" != /* ]]; then
  echo 'XDG_DATA_HOME and XDG_CONFIG_HOME must be absolute paths.' >&2; exit 1
fi
case "${1:-}" in
  --uninstall)
    rm -f -- "$desktop_dir/wpods.desktop" "$autostart"
    rm -rf -- "$app_dir"
    echo "WPods removed. Preferences remain in $config_home/wpods."
    exit 0 ;;
  ''|--autostart|--no-autostart) ;;
  *) echo 'Usage: ./install.sh [--autostart|--no-autostart|--uninstall]' >&2; exit 2 ;;
esac
for dependency in busctl xdg-open; do
  if ! command -v "$dependency" >/dev/null; then
    echo "Missing $dependency. Install BlueZ, systemd tools and xdg-utils using your distribution's package manager." >&2
    exit 1
  fi
done
if [[ ! -x "$source_dir/WPods.Linux" ]]; then
  echo 'Run install.sh from the extracted WPods Linux archive.' >&2; exit 1
fi
if [[ "$source_dir" == "$app_dir" ]]; then
  echo 'Extract the archive to another directory before installing.' >&2; exit 1
fi
mkdir -p -- "$data_home" "$desktop_dir"
staging=$(mktemp -d "$data_home/.wpods-install.XXXXXXXX")
trap 'rm -rf -- "$staging"' EXIT
cp -a -- "$source_dir/." "$staging/"
# Rename the previous copy so running processes keep their mapped files during an update.
previous=""
if [[ -e "$app_dir" ]]; then
  previous=$(mktemp -d "$data_home/.wpods-previous.XXXXXXXX")
  rmdir -- "$previous"
  mv -- "$app_dir" "$previous"
fi
if ! mv -- "$staging" "$app_dir"; then
  if [[ -n "$previous" ]]; then mv -- "$previous" "$app_dir"; fi
  exit 1
fi
if [[ -n "$previous" ]]; then rm -rf -- "$previous"; fi
# Desktop Entry Exec quoting, including reserved literal % field codes.
desktop_escape() { sed 's/\\/\\\\/g; s/"/\\"/g; s/`/\\`/g; s/\$/\\$/g; s/%/%%/g'; }
exec_path=$(printf '%s' "$app_dir/WPods.Linux" | desktop_escape)
icon_path=$(printf '%s' "$app_dir/wpods.png" | sed 's/\\/\\\\/g')
cat > "$desktop_dir/wpods.desktop" <<EOF
[Desktop Entry]
Type=Application
Name=WPods
Comment=AirPods battery and controls
Exec="$exec_path"
Icon=$icon_path
Terminal=false
Categories=AudioVideo;Audio;
StartupNotify=false
EOF
if [[ "${1:-}" == --autostart || ( -f "$autostart" && "${1:-}" != --no-autostart ) ]]; then
  mkdir -p -- "$(dirname -- "$autostart")"
  sed 's/^Exec=.*/& --no-browser/' "$desktop_dir/wpods.desktop" > "$autostart"
elif [[ "${1:-}" == --no-autostart ]]; then
  rm -f -- "$autostart"
fi
if command -v update-desktop-database >/dev/null; then update-desktop-database "$desktop_dir"; fi
echo 'WPods installed. Open WPods from your applications menu. Quit and relaunch it after updating.'
