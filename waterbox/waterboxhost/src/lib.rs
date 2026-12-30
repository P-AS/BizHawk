#![crate_type = "cdylib"]

#![allow(dead_code)]

use std::io::{Read, Write};
use anyhow::anyhow;
use lazy_static::lazy_static;
use syscall_defs::{SyscallReturn};

/// Logical guest page size (fixed at 4 KiB for deterministic guest ABI & savestates across all hosts)
const PAGESIZE: usize = 0x1000;
const PAGEMASK: usize = 0xfff;
const PAGESHIFT: i32 = 12;

lazy_static! {
	static ref HOST_PAGESIZE: usize = {
		let ps = page_size::get();
		assert!(ps >= PAGESIZE && ps.is_power_of_two(), "Unsupported host page size: {}", ps);
		ps
	};
}

#[inline]
pub(crate) fn host_page_size() -> usize {
	*HOST_PAGESIZE
}

#[inline]
pub(crate) fn group_pages() -> usize {
	host_page_size() >> PAGESHIFT
}

#[inline]
pub(crate) fn host_align_down(p: usize) -> usize {
	let mask = host_page_size() - 1;
	p & !mask
}

#[inline]
pub(crate) fn host_align_up(p: usize) -> usize {
	let mask = host_page_size() - 1;
	((p.wrapping_sub(1)) | mask).wrapping_add(1)
}

#[inline]
pub(crate) fn breakpoint() {
	unsafe {
		#[cfg(target_arch = "x86_64")]
		std::arch::asm!("int3");
		#[cfg(target_arch = "aarch64")]
		std::arch::asm!("brk #0");
	}
}

mod memory_block;
mod syscall_defs;
mod bin;
mod elf;
mod fs;
mod host;
mod cinterface;
mod gdb;
mod context;
mod threading;
mod calling_convention_adapters;

pub trait IStateable {
	fn save_state(&mut self, stream: &mut dyn Write) -> anyhow::Result<()>;
	fn load_state(&mut self, stream: &mut dyn Read) -> anyhow::Result<()>;
}

#[repr(C)]
#[derive(Debug, Clone, Copy, PartialEq, Eq)]
pub struct AddressRange {
	pub start: usize,
	pub size: usize,
}
impl AddressRange {
	pub fn end(&self) -> usize {
		self.start + self.size
	}
	pub fn contains(&self, addr: usize) -> bool {
		addr >= self.start && addr < self.end()
	}
	/// Unsafe: Pointers are unchecked and lifetime is not connected to the AddressRange
	pub unsafe fn slice(&self) -> &'static [u8] {
		std::slice::from_raw_parts(self.start as *const u8, self.size)
	}
	/// Unsafe: Pointers are unchecked and lifetime is not connected to the AddressRange
	pub unsafe fn slice_mut(&self) -> &'static mut [u8] {
		std::slice::from_raw_parts_mut(self.start as *mut u8, self.size)
	}
	/// Unsafe: Pointers are unchecked and mut is not required (TODO: but why?)
	pub unsafe fn zero(&self) {
		std::ptr::write_bytes(self.start as *mut u8, 0, self.size);
	}
	/// Expands an address range to page alignment
	pub fn align_expand(&self) -> AddressRange {
		return AddressRange {
			start: align_down(self.start),
			size: align_up(self.end()) - align_down(self.start),
		}
	}
}
impl IStateable for AddressRange {
	fn save_state(&mut self, stream: &mut dyn Write) -> anyhow::Result<()> {
		bin::write(stream, &self.start)?;
		bin::write(stream, &self.size)?;
		Ok(())
	}
	fn load_state(&mut self, stream: &mut dyn Read) -> anyhow::Result<()> {
		bin::read(stream, &mut self.start)?;
		bin::read(stream, &mut self.size)?;
		Ok(())
	}
}

fn align_down(p: usize) -> usize {
	p & !PAGEMASK
}
fn align_up(p: usize) -> usize {
	((p.wrapping_sub(1)) | PAGEMASK).wrapping_add(1)
}

/// Information about memory layout injected into the guest application
#[repr(C)]
#[derive(Copy, Clone)]
pub struct WbxSysLayout {
	// Keep this all in sync with the C code!

	pub elf: AddressRange,
	pub main_thread: AddressRange,
	pub alt_thread: AddressRange,
	pub sbrk: AddressRange,
	pub sealed: AddressRange,
	pub invis: AddressRange,
	pub plain: AddressRange,
	pub mmap: AddressRange,
}
impl WbxSysLayout {
	pub fn all(&self) -> AddressRange {
		AddressRange {
			start: self.elf.start,
			size: self.mmap.end() - self.elf.start
		}
	}
}

/// Always remove memoryblocks from active ram when possible, to help debug dangling pointers.
/// Severe performance consequences.
static mut ALWAYS_EVICT_BLOCKS: bool = true;

#[cfg(test)]
mod tests {
	#[test]
	fn test_pagesize() {
		let ps = page_size::get();
		assert!(ps >= crate::PAGESIZE && ps.is_power_of_two());
		assert_eq!(crate::host_page_size(), ps);
	}
}
