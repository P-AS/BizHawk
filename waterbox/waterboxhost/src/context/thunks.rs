use crate::*;
use memory_block::{Protection, pal};
use context::{CALL_GUEST_IMPL_ADDR, Context, flush_icache};
use std::collections::HashMap;

// x86_64 thunk (32 bytes):
// 49 ba .. .. .. .. .. .. .. ..             mov r10, <host_context_ptr>
// 49 bb .. .. .. .. .. .. .. ..             mov r11, <guest_entry_point>
// 48 b8 .. .. .. .. .. .. .. ..             mov rax, <call_guest_impl>
// ff e0                                     jmp rax
#[cfg(target_arch = "x86_64")]
const THUNK_SIZE: usize = 32;

// aarch64 thunk (64 bytes):
// 58000089     ldr x9,  [pc, #16]   // host_context_ptr
// 580000aa     ldr x10, [pc, #20]   // guest_entry_point
// 580000d0     ldr x16, [pc, #24]   // call_guest_impl
// d61f0200     br  x16
// .quad <host_context_ptr>
// .quad <guest_entry_point>
// .quad <call_guest_impl>
#[cfg(target_arch = "aarch64")]
const THUNK_SIZE: usize = 64;

/// tracks thunks for calling into waterbox code
pub struct ThunkManager {
	memory: AddressRange,
	lookup: HashMap<usize, usize>,
}
impl ThunkManager {
	pub fn new() -> anyhow::Result<ThunkManager> {
		// Allocate enough space for at least 128 thunks, rounded up to host page size
		let min_size = 128 * THUNK_SIZE;
		let size = host_align_up(min_size);
		let addr = pal::map_anon(AddressRange { start: 0, size }, Protection::RW)?;
		Ok(ThunkManager {
			memory: addr,
			lookup: HashMap::new(),
		})
	}
	/// Generates a thunk for calling into waterbox.
	/// Only valid so long as this ThunkManager is alive and set_context_ptr is kept up to date
	/// See also `call_guest_simple`, which directly performs a call of the sort that these thunks do, but requires
	/// Context to be passed at the time of call and cannot pass arguments to the guest
	#[cfg(target_arch = "x86_64")]
	pub fn get_thunk_for_proc(&mut self, guest_entry_point: usize, context: *mut Context) -> anyhow::Result<usize> {
		match self.lookup.get(&guest_entry_point) {
			Some(p) => return Ok(*p),
			None => ()
		}
		let offset = self.lookup.len() * THUNK_SIZE;
		let p = self.memory.start + offset;
		if p >= self.memory.end() {
			Err(anyhow!("No room for another thunk!"))
		} else {
			unsafe {
				let dest = &mut &mut self.memory.slice_mut()[offset..offset + THUNK_SIZE];
				// mov r10, <host_context_ptr>
				bin::writeval::<u8>(dest, 0x49)?;
				bin::writeval::<u8>(dest, 0xba)?;
				bin::writeval(dest, context as usize)?;

				// mov r11, <guest_entry_point>
				bin::writeval::<u8>(dest, 0x49)?;
				bin::writeval::<u8>(dest, 0xbb)?;
				bin::writeval(dest, guest_entry_point as usize)?;

				// mov rax, <call_guest_impl>
				bin::writeval::<u8>(dest, 0x48)?;
				bin::writeval::<u8>(dest, 0xb8)?;
				bin::writeval(dest, CALL_GUEST_IMPL_ADDR)?;

				// jmp rax
				bin::writeval::<u8>(dest, 0xff)?;
				bin::writeval::<u8>(dest, 0xe0)?;

				self.lookup.insert(guest_entry_point, p);
				Ok(p)
			}
		}
	}

	#[cfg(target_arch = "aarch64")]
	pub fn get_thunk_for_proc(&mut self, guest_entry_point: usize, context: *mut Context) -> anyhow::Result<usize> {
		match self.lookup.get(&guest_entry_point) {
			Some(p) => return Ok(*p),
			None => ()
		}
		let offset = self.lookup.len() * THUNK_SIZE;
		let p = self.memory.start + offset;
		if p + THUNK_SIZE > self.memory.end() {
			Err(anyhow!("No room for another thunk!"))
		} else {
			unsafe {
				pal::protect(self.memory, Protection::RW)?;
				let dest = &mut &mut self.memory.slice_mut()[offset..offset + THUNK_SIZE];
				// ldr x9, [pc, #16]
				bin::writeval::<u32>(dest, 0x58000089)?;
				// ldr x10, [pc, #20]
				bin::writeval::<u32>(dest, 0x580000aa)?;
				// ldr x16, [pc, #24]
				bin::writeval::<u32>(dest, 0x580000d0)?;
				// br x16
				bin::writeval::<u32>(dest, 0xd61f0200)?;
				// .quad <host_context_ptr>
				bin::writeval(dest, context as usize)?;
				// .quad <guest_entry_point>
				bin::writeval(dest, guest_entry_point)?;
				// .quad <call_guest_impl>
				bin::writeval(dest, CALL_GUEST_IMPL_ADDR)?;

				pal::protect(self.memory, Protection::RX)?;
				flush_icache(p, THUNK_SIZE);
				self.lookup.insert(guest_entry_point, p);
				Ok(p)
			}
		}
	}
}
impl Drop for ThunkManager {
	fn drop(&mut self) {
		unsafe { pal::unmap_anon(self.memory).unwrap(); }
	}
}
