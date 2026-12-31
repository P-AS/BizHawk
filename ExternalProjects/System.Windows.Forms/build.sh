#!/bin/sh
set -e
cd "$(dirname "$(realpath "$0")")"

OS="$(uname -s)"
if [ "$OS" = "Darwin" ]; then
	make -C quartz
	NATIVE_LIB="quartz/libmwf_quartz.dylib"
	NATIVE_NAME="libmwf_quartz.dylib"
else
	make -C wayland
	NATIVE_LIB="wayland/libmwf_wayland.so"
	NATIVE_NAME="libmwf_wayland.so"
fi

if [ ! -f common/Consts.cs ]; then
	sed -e 's/@MONO_VERSION@/6.12.0.206/g' -e 's/@MONO_CORLIB_VERSION@/1051100001/g' common/Consts.cs.in > common/Consts.cs
fi
if [ ! -f resources/keyboards.resources ]; then
	cp resources/keyboards.resources.prebuilt resources/keyboards.resources
fi
if [ ! -f resources/System.Windows.Forms.resources ]; then
	cp resources/System.Windows.Forms.resources.prebuilt resources/System.Windows.Forms.resources
fi

mkdir -p build
mcs /target:library /out:build/System.Windows.Forms.dll \
	/unsafe /delaysign+ /keyfile:ecma.pub /optimize+ \
	/define:NET_4_6,NET_4_5,NET_4_0,NET_3_5,NET_3_0,NET_2_0,MONO \
	/nowarn:618,612,809,169,649,414,219,168,67,162,108,114,105,109,282,429,436,1591 \
	/r:System.dll /r:System.Xml.dll /r:System.Drawing.dll /r:Accessibility.dll /r:System.Data.dll \
	/r:Mono.Posix.dll /r:Mono.WebBrowser.dll /r:System.Configuration.dll /r:System.Runtime.Serialization.Formatters.Soap.dll \
	@System.Windows.Forms.dll.resources \
	@System.Windows.Forms.dll.sources

BIZROOT="$(realpath ../..)"
ARCH="$(uname -m)"
if [ "$OS" = "Darwin" ]; then
	NATIVE_DEST="$BIZROOT/Assets/dll"
elif [ "$ARCH" = "aarch64" ] || [ "$ARCH" = "arm64" ]; then
	NATIVE_DEST="$BIZROOT/Dist/arm64"
else
	NATIVE_DEST="$BIZROOT/Assets/dll"
fi
mkdir -p "$NATIVE_DEST"
rm -f "$NATIVE_DEST/$NATIVE_NAME"
install -m 755 "$NATIVE_LIB" "$NATIVE_DEST/$NATIVE_NAME"

GAC_DEST="$BIZROOT/Dist/gac/lib/mono/gac/System.Windows.Forms/4.0.0.0__b77a5c561934e089"
mkdir -p "$GAC_DEST"
install -m 644 build/System.Windows.Forms.dll "$GAC_DEST/System.Windows.Forms.dll"

if [ -d "$BIZROOT/output/dll" ]; then
	rm -f "$BIZROOT/output/dll/$NATIVE_NAME"
	install -m 755 "$NATIVE_LIB" "$BIZROOT/output/dll/$NATIVE_NAME"
	OUT_GAC="$BIZROOT/output/gac/lib/mono/gac/System.Windows.Forms/4.0.0.0__b77a5c561934e089"
	mkdir -p "$OUT_GAC"
	install -m 644 build/System.Windows.Forms.dll "$OUT_GAC/System.Windows.Forms.dll"
fi
echo "Installed System.Windows.Forms.dll and $NATIVE_NAME"
