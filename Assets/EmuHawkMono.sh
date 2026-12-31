#!/bin/sh
cd "$(dirname "$(realpath "$0")")"
case "$(uname -s)" in
Darwin)
	# macOS aarch64 (Apple Silicon) running natively on Mono + Quartz (no XQuartz/X11).
	dll="$PWD/dll"
	brew_prefix="/opt/homebrew"
	[ -d "$brew_prefix" ] || brew_prefix="/usr/local"
	ln_dep() { [ -e "$1" ] && ln -sf "$1" "$dll/$2"; }
	ln_dep "$brew_prefix/opt/lua@5.4/lib/liblua5.4.dylib"        liblua54.dylib
	ln_dep "$brew_prefix/opt/openal-soft/lib/libopenal.dylib"    libopenal.dylib
	ln_dep "$brew_prefix/opt/openal-soft/lib/libopenal.1.dylib"  libopenal.1.dylib
	ln_dep "$brew_prefix/opt/zstd/lib/libzstd.1.dylib"           libzstd.so.1
	ln_dep "$brew_prefix/opt/sqlite/lib/libsqlite3.dylib"        libe_sqlite3.dylib
	ln_dep "$brew_prefix/opt/mono-libgdiplus/lib/libgdiplus.0.dylib" libgdiplus.0.dylib
	ln_dep "$brew_prefix/opt/mono-libgdiplus/lib/libgdiplus.dylib"   libgdiplus.dylib
	[ -e "$dll/libbizhash.dylib" ] && ln -sf libbizhash.dylib "$dll/libbizhash.so"
	[ -e "$dll/libgdiplus.0.dylib" ] && [ ! -e "$dll/libgdiplus.dylib" ] && ln -sf libgdiplus.0.dylib "$dll/libgdiplus.dylib"
	export DYLD_LIBRARY_PATH="$dll:$PWD:$brew_prefix/lib${DYLD_LIBRARY_PATH:+:$DYLD_LIBRARY_PATH}"
	export DYLD_FALLBACK_LIBRARY_PATH="$dll:$PWD:$brew_prefix/lib:/usr/lib${DYLD_FALLBACK_LIBRARY_PATH:+:$DYLD_FALLBACK_LIBRARY_PATH}"
	export PATH="$brew_prefix/bin:$PATH"
	export MONO_GC_PARAMS="nursery-size=256m${MONO_GC_PARAMS:+,}$MONO_GC_PARAMS"
	;;
*)
	libpath=""
	distro=""
	if [ "$(command -v lsb_release)" ]; then
		distro="$(lsb_release -i | head -n1 | cut -c17- | tr A-Z a-z)"
	elif [ -r /etc/os-release ]; then
		distro="$(. /etc/os-release && printf '%s' "$ID" | tr A-Z a-z)"
	else
		printf "Distro does not provide LSB release info API! (You've met with a terrible fate, haven't you?)\n" >&2
	fi
	if [ -n "$distro" ]; then
		case "$distro" in
			"arch"|"archarm"|"artix"|"manjarolinux") libpath="/usr/lib";;
			"fedora"|"gentoo"|"nobaralinux"|"opensuse"|"opensuse-tumbleweed"|"opensuse-leap") libpath="/usr/lib64";;
			"nixos") libpath="/usr/lib"; printf "Running on NixOS? Why aren't you using the Nix expr?\n" >&2;;
			"debian"|"linuxmint"|"pop"|"ubuntu") libpath="/usr/lib/$(uname -m)-linux-gnu";;
		esac
	fi
	if [ -z "$libpath" ]; then
		printf "%s\n" "Unknown distro, assuming system-wide libraries are in /usr/lib..." >&2
		libpath="/usr/lib"
	fi
	export LD_LIBRARY_PATH="$PWD/dll:$PWD:$libpath"
	;;
esac
if [ -d "$PWD/gac" ]; then
	export MONO_GAC_PREFIX="$PWD/gac${MONO_GAC_PREFIX:+:$MONO_GAC_PREFIX}"
fi
export MONO_CRASH_NOFILE=1
export MONO_WINFORMS_XIM_STYLE=disabled # see https://bugzilla.xamarin.com/show_bug.cgi?id=28047#c9
if (ps -A -o command= 2>/dev/null | grep -F "EmuHawk.exe" | grep -Fvq "grep"); then
	printf "(it seems EmuHawk is already running, NOT capturing output)\n" >&2
	exec mono EmuHawk.exe "$@"
fi
o="$(mktemp -u)"
e="$(mktemp -u)"
mkfifo "$o" "$e"
printf "(capturing output in %s/EmuHawkMono_last*.txt)\n" "$PWD" >&2
tee EmuHawkMono_laststdout.txt <"$o" &
tee EmuHawkMono_laststderr.txt <"$e" | sed "s/.*/$(tput setaf 1)&$(tput sgr0)/" >&2 &
exec mono EmuHawk.exe "$@" >"$o" 2>"$e"
