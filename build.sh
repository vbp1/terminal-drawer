#!/usr/bin/env bash
# Build in a private Windows temp folder; WSL paths cannot be used as csc's cwd.
set -euo pipefail
if [[ ${1-} == -h || ${1-} == --help ]]; then
    echo 'Usage: ./build.sh [--check] — build dist/TerminalDrawer.exe in WSL; --check also tests it against the open Windows Terminal. Exit 0 on success, 2 on bad arguments, nonzero on failure.'
    exit 0
fi
if (( $# > 1 )) || [[ $# == 1 && $1 != --check ]]; then echo 'Expected --check or --help' >&2; exit 2; fi
cd "$(dirname "$(realpath "$0")")"
root=$PWD
net=/mnt/c/Windows/Microsoft.NET/Framework64/v4.0.30319
win_temp=$(powershell.exe -NoProfile -NonInteractive -Command '[System.IO.Path]::GetTempPath()' | tr -d '\r')
[[ -n $win_temp && -x $net/csc.exe && -n ${WSL_DISTRO_NAME-} ]] || { echo 'WSL, Windows TEMP and .NET Framework 4.8 required' >&2; exit 1; }
tmp=$(wslpath -u "$win_temp")
build=$(mktemp -d "$tmp/TerminalDrawer.XXXXXXXX")
trap 'rm -rf -- "$build"' EXIT
cp src/{Drawer.cs,Bindings.cs,Bridge.cs,Drawer.xaml,Status.cs,Tray.cs,tray0.ico,tray1.ico,tray2.ico,tray3.ico,FreeHand.png,Claude.png,Codex.png,sessions.py} "$build/"
cd "$build"
CGO_ENABLED=1 go build -C "$root" -trimpath -ldflags='-s -w' -o "$build/reader" ./reader
for dep in github.com/gorilla/websocket github.com/mattn/go-sqlite3; do
    module=$(go list -C "$root" -m -f '{{.Dir}}' "$dep")
    cat "$module/LICENSE" >> "$build/NOTICE"
done
refs=()
for lib in PresentationCore PresentationFramework WindowsBase UIAutomationClient UIAutomationTypes; do
    refs+=("/r:WPF/$lib.dll")
done
"$net/csc.exe" /nologo /target:winexe /platform:x64 /codepage:65001 /warnaserror+ /optimize+ \
    /lib:'C:\Windows\Microsoft.NET\Framework64\v4.0.30319' /r:System.Xaml.dll "${refs[@]}" \
    /r:System.Web.Extensions.dll /resource:Drawer.xaml /resource:FreeHand.png /resource:Codex.png /resource:Claude.png \
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /resource:tray0.ico /resource:tray1.ico /resource:tray2.ico \
    /resource:tray3.ico \
    /resource:NOTICE /resource:reader /resource:sessions.py /win32icon:tray0.ico /out:TerminalDrawer.exe Drawer.cs Bindings.cs Status.cs Tray.cs Bridge.cs
if [[ ${1-} == --check ]]; then ./TerminalDrawer.exe --check --distro "$WSL_DISTRO_NAME"; fi
mkdir -p "$root/dist"
install -m 755 TerminalDrawer.exe "$root/dist/TerminalDrawer.exe"
