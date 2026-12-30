CC ?= gcc
WAYLAND_SCANNER ?= wayland-scanner
WL_PROTO_DIR ?= /usr/share/wayland-protocols

CFLAGS := -O2 -fPIC -Wall -Wextra -I.
LDFLAGS := -shared -s
LIBS := -lwayland-client -lwayland-egl -lwayland-cursor -lxkbcommon -lpthread

PROTO_SRCS := \
	xdg-shell-protocol.c \
	xdg-decoration-unstable-v1-protocol.c \
	relative-pointer-unstable-v1-protocol.c \
	cursor-shape-v1-protocol.c \
	tablet-unstable-v2-protocol.c \
	viewporter-protocol.c \
	fractional-scale-v1-protocol.c

PROTO_HDRS := \
	xdg-shell-client-protocol.h \
	xdg-decoration-unstable-v1-client-protocol.h \
	relative-pointer-unstable-v1-client-protocol.h \
	cursor-shape-v1-client-protocol.h \
	tablet-unstable-v2-client-protocol.h \
	viewporter-client-protocol.h \
	fractional-scale-v1-client-protocol.h

TARGET := libmwf_wayland.so

all: $(TARGET)

xdg-shell-client-protocol.h: $(WL_PROTO_DIR)/stable/xdg-shell/xdg-shell.xml
	$(WAYLAND_SCANNER) client-header $< $@
xdg-shell-protocol.c: $(WL_PROTO_DIR)/stable/xdg-shell/xdg-shell.xml
	$(WAYLAND_SCANNER) private-code $< $@

xdg-decoration-unstable-v1-client-protocol.h: $(WL_PROTO_DIR)/unstable/xdg-decoration/xdg-decoration-unstable-v1.xml
	$(WAYLAND_SCANNER) client-header $< $@
xdg-decoration-unstable-v1-protocol.c: $(WL_PROTO_DIR)/unstable/xdg-decoration/xdg-decoration-unstable-v1.xml
	$(WAYLAND_SCANNER) private-code $< $@

relative-pointer-unstable-v1-client-protocol.h: $(WL_PROTO_DIR)/unstable/relative-pointer/relative-pointer-unstable-v1.xml
	$(WAYLAND_SCANNER) client-header $< $@
relative-pointer-unstable-v1-protocol.c: $(WL_PROTO_DIR)/unstable/relative-pointer/relative-pointer-unstable-v1.xml
	$(WAYLAND_SCANNER) private-code $< $@

cursor-shape-v1-client-protocol.h: $(WL_PROTO_DIR)/staging/cursor-shape/cursor-shape-v1.xml
	$(WAYLAND_SCANNER) client-header $< $@
cursor-shape-v1-protocol.c: $(WL_PROTO_DIR)/staging/cursor-shape/cursor-shape-v1.xml
	$(WAYLAND_SCANNER) private-code $< $@

tablet-unstable-v2-client-protocol.h: $(WL_PROTO_DIR)/unstable/tablet/tablet-unstable-v2.xml
	$(WAYLAND_SCANNER) client-header $< $@
tablet-unstable-v2-protocol.c: $(WL_PROTO_DIR)/unstable/tablet/tablet-unstable-v2.xml
	$(WAYLAND_SCANNER) private-code $< $@

viewporter-client-protocol.h: $(WL_PROTO_DIR)/stable/viewporter/viewporter.xml
	$(WAYLAND_SCANNER) client-header $< $@
viewporter-protocol.c: $(WL_PROTO_DIR)/stable/viewporter/viewporter.xml
	$(WAYLAND_SCANNER) private-code $< $@

fractional-scale-v1-client-protocol.h: $(WL_PROTO_DIR)/staging/fractional-scale/fractional-scale-v1.xml
	$(WAYLAND_SCANNER) client-header $< $@
fractional-scale-v1-protocol.c: $(WL_PROTO_DIR)/staging/fractional-scale/fractional-scale-v1.xml
	$(WAYLAND_SCANNER) private-code $< $@

$(TARGET): mwf_wayland.c mwf_wayland.h $(PROTO_HDRS) $(PROTO_SRCS)
	$(CC) $(CFLAGS) $(LDFLAGS) -o $@ mwf_wayland.c $(PROTO_SRCS) $(LIBS)

clean:
	rm -f $(TARGET) $(PROTO_HDRS) $(PROTO_SRCS)

.PHONY: all clean
