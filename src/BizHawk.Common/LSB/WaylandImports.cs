using System.Runtime.InteropServices;

namespace BizHawk.Common
{
	public static class WaylandImports
	{
		private const string LIBWL = "libmwf_wayland.so";

		private static bool? _isWaylandActive;

		public static bool IsWaylandActive
		{
			get
			{
				if (_isWaylandActive.HasValue)
				{
					return _isWaylandActive.Value;
				}

				if (OSTailoredCode.CurrentOS != OSTailoredCode.DistinctOS.Linux
					|| Environment.GetEnvironmentVariable("MONO_MWF_FORCE_X11") is not null)
				{
					_isWaylandActive = false;
					return false;
				}

				var hasWaylandEnv = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY"))
					|| Environment.GetEnvironmentVariable("MONO_MWF_WAYLAND") is not null;

				if (!hasWaylandEnv)
				{
					_isWaylandActive = false;
					return false;
				}

				try
				{
					if (mwf_wl_is_active() != 0 || mwf_wl_init() != 0)
					{
						_isWaylandActive = true;
						return true;
					}
				}
				catch (DllNotFoundException)
				{
				}
				catch (EntryPointNotFoundException)
				{
				}

				_isWaylandActive = false;
				return false;
			}
		}

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_wl_init();

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_wl_is_active();

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern IntPtr mwf_wl_get_display();

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_wl_egl_find_toplevel(
			ulong control_hwnd_id,
			out ulong out_toplevel_id,
			out int out_x,
			out int out_y,
			out int out_w,
			out int out_h);

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern int mwf_wl_egl_get_physical_size(
			ulong control_hwnd_id,
			out int out_w,
			out int out_h,
			out uint out_scale_120);

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern IntPtr mwf_wl_egl_create(
			ulong toplevel_hwnd_id,
			ulong control_hwnd_id,
			int x,
			int y,
			int width,
			int height);

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern IntPtr mwf_wl_egl_get_native_window(IntPtr sub);

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_wl_egl_destroy(IntPtr sub);

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_wl_get_key_bitmap(byte[] out_keys);

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_wl_consume_relative_mouse(out double out_dx, out double out_dy);

		[DllImport(LIBWL, CallingConvention = CallingConvention.Cdecl)]
		public static extern void mwf_wl_set_pointer_hidden(int hidden);
	}
}
