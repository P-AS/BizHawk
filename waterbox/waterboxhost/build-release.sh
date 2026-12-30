#!/bin/sh
set -e
if [ -z "$BIZHAWKBUILD_HOME" ]; then export BIZHAWKBUILD_HOME="$(realpath "$(dirname "$0")/../..")"; fi

cargo b --release

if [ "$(uname -m)" = "aarch64" ]; then
	mkdir -p "$BIZHAWKBUILD_HOME/Dist/arm64"
	cp target/release/libwaterboxhost.so "$BIZHAWKBUILD_HOME/Dist/arm64"
else
	cp target/release/libwaterboxhost.so "$BIZHAWKBUILD_HOME/Assets/dll"
fi
if [ -e "$BIZHAWKBUILD_HOME/output" ]; then
	cp target/release/libwaterboxhost.so "$BIZHAWKBUILD_HOME/output/dll"
fi
