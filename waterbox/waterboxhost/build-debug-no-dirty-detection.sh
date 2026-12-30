#!/bin/sh
if [ -z "$BIZHAWKBUILD_HOME" ]; then export BIZHAWKBUILD_HOME="$(realpath "$(dirname "$0")/../..")"; fi

cargo b --features "no-dirty-detection"

DEST="$BIZHAWKBUILD_HOME/Assets/dll"
if [ "$(uname -m)" = "aarch64" ] || [ "$(uname -m)" = "arm64" ]; then
	DEST="$BIZHAWKBUILD_HOME/Dist/arm64"
fi
cp target/debug/libwaterboxhost.so "$DEST"
if [ -e "$BIZHAWKBUILD_HOME/output" ]; then
	cp target/debug/libwaterboxhost.so "$BIZHAWKBUILD_HOME/output/dll"
fi
