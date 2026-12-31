#!/bin/sh
set -e
if [ -z "$BIZHAWKBUILD_HOME" ]; then export BIZHAWKBUILD_HOME="$(realpath "$(dirname "$0")/../..")"; fi
cd "$(dirname "$0")"

cargo b --release

if [ "$(uname -s)" = "Darwin" ]; then
	OUT="target/release/libwaterboxhost.dylib"
	install_name_tool -id @rpath/libwaterboxhost.dylib "$OUT"
	codesign --force --sign - "$OUT"
	cp "$OUT" "$BIZHAWKBUILD_HOME/Assets/dll/libwaterboxhost.dylib"
	if [ -e "$BIZHAWKBUILD_HOME/output/dll" ]; then
		cp "$OUT" "$BIZHAWKBUILD_HOME/output/dll/libwaterboxhost.dylib"
	fi
elif [ "$(uname -m)" = "aarch64" ]; then
	mkdir -p "$BIZHAWKBUILD_HOME/Dist/arm64"
	cp target/release/libwaterboxhost.so "$BIZHAWKBUILD_HOME/Dist/arm64"
else
	cp target/release/libwaterboxhost.so "$BIZHAWKBUILD_HOME/Assets/dll"
fi
if [ "$(uname -s)" != "Darwin" ] && [ -e "$BIZHAWKBUILD_HOME/output" ]; then
	cp target/release/libwaterboxhost.so "$BIZHAWKBUILD_HOME/output/dll"
fi
