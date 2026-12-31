CC = gcc

CFLAGS = -Wall -Wextra -O3 -flto -fvisibility=internal -fPIC -Icommon
LFLAGS = -s -shared
ARCHFLAGS =

UNAME_M := $(shell uname -m)
ifeq ($(filter x86_64 amd64,$(UNAME_M)),)
SRCS = crc32/crc32_braid.c bizinterface.c
else
SRCS = $(wildcard common/*.c) $(wildcard crc32/*.c) $(wildcard sha1/*.c) bizinterface.c
endif

ifeq ($(OS),Windows_NT)
EXT = dll
else ifeq ($(shell uname -s),Darwin)
EXT = dylib
ARCHFLAGS = -arch $(if $(filter arm64 aarch64,$(UNAME_M)),arm64,x86_64) -mmacosx-version-min=11.0
LFLAGS = -dynamiclib -Wl,-install_name,@rpath/libbizhash.dylib
else
EXT = so
endif

all: libbizhash

libbizhash: $(SRCS)
	$(CC) $(CFLAGS) $(ARCHFLAGS) $(SRCS) -o ../../Assets/dll/libbizhash.$(EXT) $(LFLAGS) $(ARCHFLAGS)
