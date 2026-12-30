AARCH64_CC ?= $(if $(shell command -v aarch64-linux-gnu-gcc 2>/dev/null),aarch64-linux-gnu-gcc,cc)
AARCH64_LD ?= $(if $(shell command -v aarch64-linux-gnu-ld 2>/dev/null),aarch64-linux-gnu-ld,ld)
AARCH64_OBJCOPY ?= $(if $(shell command -v aarch64-linux-gnu-objcopy 2>/dev/null),aarch64-linux-gnu-objcopy,objcopy)

all: interop.bin interop_aarch64.bin interop_aarch64_win.bin

interop.bin: interop.s
	nasm -f bin -Wall -o $@ $<

interop_aarch64.bin: interop_aarch64.S interop_aarch64_link.ld
	$(AARCH64_CC) -c -o temp_a64.o $< && $(AARCH64_LD) -T interop_aarch64_link.ld -o temp_a64.elf temp_a64.o && $(AARCH64_OBJCOPY) -O binary temp_a64.elf $@ && rm -f temp_a64.o temp_a64.elf

interop_aarch64_win.bin: interop_aarch64.S interop_aarch64_link.ld
	$(AARCH64_CC) -D_WIN32 -c -o temp_a64_win.o $< && $(AARCH64_LD) -T interop_aarch64_link.ld -o temp_a64_win.elf temp_a64_win.o && $(AARCH64_OBJCOPY) -O binary temp_a64_win.elf $@ && rm -f temp_a64_win.o temp_a64_win.elf
