#!/bin/sh
# Build the native aarch64 macOS port (Mono + Quartz WinForms backend, zero X11/XQuartz).
set -eu
cd "$(dirname "$0")/.."
if [ "$(uname -s)" != Darwin ]; then
	printf '%s\n' 'This helper requires macOS.' >&2
	exit 1
fi

export PATH="/opt/homebrew/opt/dotnet@10/bin:/opt/homebrew/opt/rustup/bin:$HOME/.cargo/bin:/opt/homebrew/bin:$PATH"
[ -d /opt/homebrew/opt/dotnet@10/libexec ] && export DOTNET_ROOT="/opt/homebrew/opt/dotnet@10/libexec"

for tool in dotnet cargo mono mcs make clang cmake; do
	if ! command -v "$tool" >/dev/null 2>&1; then
		printf 'Missing %s. Install dependencies with Homebrew first.\n' "$tool" >&2
		exit 1
	fi
done

# 1. Native Quartz WinForms backend + System.Windows.Forms.dll
sh ExternalProjects/System.Windows.Forms/build.sh

# 2. LibBizHash
make -C ExternalProjects/LibBizHash
codesign --force --sign - Assets/dll/libbizhash.dylib

# 3. Waterbox host (arm64 Mach-O dylib)
sh waterbox/waterboxhost/build-release.sh

# 4. SDL2 (native Cocoa/arm64)
if [ ! -f ExternalProjects/SDL2/SDL/CMakeLists.txt ]; then
	printf '%s\n' 'Run git submodule update --init ExternalProjects/SDL2/SDL first.' >&2
	exit 1
fi
cmake -S ExternalProjects/SDL2 -B waterbox/waterboxhost/target/macos-sdl2 \
	-DCMAKE_BUILD_TYPE=Release -DCMAKE_OSX_ARCHITECTURES=arm64 \
	-DCMAKE_OSX_DEPLOYMENT_TARGET=11.0 -DCMAKE_PREFIX_PATH=/opt/homebrew \
	-DPKG_CONFIG_EXECUTABLE=/opt/homebrew/bin/pkg-config
cmake --build waterbox/waterboxhost/target/macos-sdl2 --parallel 8
cp waterbox/waterboxhost/target/macos-sdl2/SDL/libSDL2.dylib Assets/dll/libSDL2.dylib
install_name_tool -id @rpath/libSDL2.dylib Assets/dll/libSDL2.dylib
codesign --force --sign - Assets/dll/libSDL2.dylib

# 5. Managed solution
sh Dist/BuildRelease.sh "$@"

# 6. Refresh universal ImGui native library from NuGet
imgui_package=$(dotnet msbuild src/BizHawk.Bizware.Graphics/BizHawk.Bizware.Graphics.csproj -nologo -getProperty:PkgImGui_NET)
cp "$imgui_package/runtimes/osx/native/libcimgui.dylib" Assets/dll/libcimgui.dylib
chmod +x Assets/dll/libcimgui.dylib
mkdir -p output/dll
cp Assets/dll/libcimgui.dylib output/dll/libcimgui.dylib

chmod +x output/EmuHawkMono.sh
printf '%s\n' 'Build complete. Launch with: sh output/EmuHawkMono.sh'
