CXX = g++

CFLAGS = -Wall -Wextra -Wno-unknown-pragmas -Wno-unused-parameter -Wno-unused-value -Wno-type-limits -O3 -flto -fPIC -fvisibility=internal
LFLAGS = -shared -s

SRCS = $(wildcard MSXHawk/*.cpp)

ifeq ($(shell uname -m),aarch64)
	TARGET = ../../Dist/arm64/libMSXHawk.so
else
	TARGET = ../../Assets/dll/libMSXHawk.so
endif

all:	libmsxhawk

libmsxhawk: $(SRCS)
	$(CXX) $(CFLAGS) $(SRCS) -o $(TARGET) $(LFLAGS)
