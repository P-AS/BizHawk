NO_WBX_TARGETS := 1
WBX_ARCH ?= $(shell uname -m)
CCFLAGS := -std=c99 -Wall
ifeq ($(WBX_ARCH),aarch64)
SRCS := aarch64.c
else
SRCS := amd64.c #coswap.s
endif
#AS := nasm
#ASFLAGS := -f elf64 -Wall

include ../common.mak

$(OBJ_DIR)/%.s.o: %.s
	@echo as $<
	@mkdir -p $(@D)
	@$(AS) $(ASFLAGS) -o $@ $<
# $(DOBJ_DIR)/%.s.o: %.s
# 	@echo as $<
# 	@mkdir -p $(@D)
# 	@$(AS) $(ASFLAGS) -o $@ $<
