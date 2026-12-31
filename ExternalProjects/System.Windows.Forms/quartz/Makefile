CC ?= clang
CFLAGS := -O2 -fPIC -fobjc-arc -Wall -Wextra -mmacosx-version-min=11.0 -I.
LDFLAGS := -dynamiclib -Wl,-install_name,@rpath/libmwf_quartz.dylib -mmacosx-version-min=11.0
LIBS := -framework Cocoa -framework QuartzCore -framework CoreGraphics -framework OpenGL -framework UniformTypeIdentifiers -lpthread

TARGET := libmwf_quartz.dylib

all: $(TARGET)

$(TARGET): mwf_quartz.m mwf_quartz.h
	$(CC) $(CFLAGS) $(LDFLAGS) -o $@ mwf_quartz.m $(LIBS)
	codesign --force --sign - $@

clean:
	rm -f $(TARGET)

.PHONY: all clean
