#!/bin/sh
cd "$(dirname "$(realpath "$0")")"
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
if [ -d "$PWD/gac" ]; then
	export MONO_GAC_PREFIX="$PWD/gac${MONO_GAC_PREFIX:+:$MONO_GAC_PREFIX}"
fi
export MONO_CRASH_NOFILE=1
export MONO_WINFORMS_XIM_STYLE=disabled # see https://bugzilla.xamarin.com/show_bug.cgi?id=28047#c9
if (ps -C "mono" -o "cmd" --no-headers | grep -Fq "EmuHawk.exe"); then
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
