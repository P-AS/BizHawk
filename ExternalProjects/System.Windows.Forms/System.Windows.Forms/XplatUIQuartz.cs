// Native Quartz (Cocoa / AppKit / CoreGraphics) XplatUI driver for Mono System.Windows.Forms
// Renders directly into CPU-backed ARGB32 buffers via libgdiplus/Cairo and presents them
// through Cocoa NSView/CoreGraphics (zero X11, zero Carbon).

using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace System.Windows.Forms {
	internal class XplatUIQuartz : XplatUIDriver {
		private const string LIBQZ = "libmwf_quartz.dylib";

		#region Native Interop
		private const int MWF_QZ_EVENT_NONE = 0;
		private const int MWF_QZ_EVENT_CONFIGURE = 1;
		private const int MWF_QZ_EVENT_CLOSE = 2;
		private const int MWF_QZ_EVENT_POINTER_ENTER = 3;
		private const int MWF_QZ_EVENT_POINTER_LEAVE = 4;
		private const int MWF_QZ_EVENT_POINTER_MOTION = 5;
		private const int MWF_QZ_EVENT_POINTER_BUTTON = 6;
		private const int MWF_QZ_EVENT_POINTER_AXIS = 7;
		private const int MWF_QZ_EVENT_KEY = 8;
		private const int MWF_QZ_EVENT_FOCUS_IN = 9;
		private const int MWF_QZ_EVENT_FOCUS_OUT = 10;
		private const int MWF_QZ_EVENT_POPUP_DONE = 11;
		private const int MWF_QZ_EVENT_SCALE = 12;
		private const int MWF_QZ_EVENT_MENU_CLICK = 13;

		private const int MWF_QZ_STATE_MAXIMIZED = 1 << 0;
		private const int MWF_QZ_STATE_FULLSCREEN = 1 << 1;
		private const int MWF_QZ_STATE_RESIZING = 1 << 2;
		private const int MWF_QZ_STATE_ACTIVATED = 1 << 3;

		private const int MWF_QZ_MOD_SHIFT = 1 << 0;
		private const int MWF_QZ_MOD_CTRL = 1 << 1;
		private const int MWF_QZ_MOD_ALT = 1 << 2;
		private const int MWF_QZ_MOD_SUPER = 1 << 3;
		private const int MWF_QZ_MOD_CAPS = 1 << 4;
		private const int MWF_QZ_MOD_NUM = 1 << 5;

		[StructLayout (LayoutKind.Sequential)]
		private struct MwfQzEvent {
			public int type;
			public int state;
			public ulong hwnd_id;
			public int x;
			public int y;
			public uint code;
			public uint keysym;
			public uint utf32;
			public uint time_ms;
			public int axis_v;
			public int axis_h;
		}

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern int mwf_qz_init ();

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_shutdown ();

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern int mwf_qz_is_active ();

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_wakeup ();

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern int mwf_qz_poll_events (int timeout_ms, [Out] MwfQzEvent [] out_events, int max_events);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_get_screen_size (out int out_w, out int out_h);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr mwf_qz_window_create (
			ulong hwnd_id, int x, int y, int width, int height, int is_popup,
			IntPtr parent_win, int popup_x, int popup_y, int has_decorations, int can_resize);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_move (IntPtr win, int x, int y);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_get_pos (IntPtr win, out int out_x, out int out_y);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_activate (IntPtr win);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_destroy (IntPtr win);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_set_visible (IntPtr win, int visible);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_set_title (IntPtr win, [MarshalAs (UnmanagedType.LPUTF8Str)] string title);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_set_min_max (IntPtr win, int min_w, int min_h, int max_w, int max_h);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_set_state (IntPtr win, int state);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_resize (IntPtr win, int width, int height);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_begin_move (IntPtr win);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr mwf_qz_window_get_buffer (IntPtr win, out int out_w, out int out_h, out int out_stride);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_present (IntPtr win, int x, int y, int w, int h);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern uint mwf_qz_window_get_scale_120 (IntPtr win);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_set_parent (IntPtr win, IntPtr parent_win);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_window_set_popup_pos (IntPtr win, IntPtr parent_win, int popup_x, int popup_y);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_set_cursor (int shape_id);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_set_pointer_hidden (int hidden);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_clipboard_set_text ([MarshalAs (UnmanagedType.LPUTF8Str)] string utf8);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern int mwf_qz_clipboard_get_text (byte [] out_buf, int max_len);

		[UnmanagedFunctionPointer (CallingConvention.Cdecl)]
		private delegate void MwfQzMenuOpenCallback (uint item_id);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_menu_set_open_callback (MwfQzMenuOpenCallback cb);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_menu_clear ([MarshalAs (UnmanagedType.LPUTF8Str)] string app_name);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr mwf_qz_menu_add_top ([MarshalAs (UnmanagedType.LPUTF8Str)] string title, uint item_id);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern IntPtr mwf_qz_menu_add_item (
			IntPtr parent_menu,
			[MarshalAs (UnmanagedType.LPUTF8Str)] string title,
			[MarshalAs (UnmanagedType.LPUTF8Str)] string key_equiv,
			uint key_mods,
			uint item_id,
			int enabled,
			int checked_state,
			int is_separator,
			int has_submenu);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_menu_clear_children (IntPtr submenu);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_register_control_geometry (
			ulong control_hwnd_id, ulong toplevel_hwnd_id,
			int x, int y, int w, int h, int visible);

		[DllImport (LIBQZ, CallingConvention = CallingConvention.Cdecl)]
		private static extern void mwf_qz_unregister_control_geometry (ulong control_hwnd_id);


		#endregion

		#region Internal State Types
		private sealed class QzWindowInfo {
			public IntPtr NativeWindow;
			public Hwnd Hwnd;
			public bool IsPopup;
			public QzWindowInfo PopupParent;
			public FormWindowState WindowState = FormWindowState.Normal;
			public string Title = String.Empty;
			public bool NeedsPresent;
			public Rectangle PendingDamage;
			public Bitmap ScratchBmp;
			public int ScratchW;
			public int ScratchH;
		}

		private sealed class ActivePaintContext {
			public Bitmap ShmBitmap;
			public QzWindowInfo TopInfo;
			public Rectangle TopDamageRect;
		}

		private sealed class QuartzOffscreenDrawable {
			public IntPtr Handle;
			public Bitmap Bitmap;
			public int LogicalW;
			public int LogicalH;
			public float ScaleX;
			public float ScaleY;
		}
		#endregion

		#region Fields
		private static XplatUIQuartz instance;
		private static readonly object instance_lock = new object ();

		private long next_hwnd_id = 100;
		private readonly Dictionary<IntPtr, QzWindowInfo> toplevels = new Dictionary<IntPtr, QzWindowInfo> ();
		private readonly Dictionary<IntPtr, string> window_texts = new Dictionary<IntPtr, string> ();
		private readonly Dictionary<IntPtr, int> cursor_shapes = new Dictionary<IntPtr, int> ();
		private long next_cursor_id = 1000;

		private readonly Queue<object> message_queue = new Queue<object> ();
		private readonly object queue_lock = new object ();
		private readonly List<Timer> timer_list = new List<Timer> ();
		private readonly object timer_lock = new object ();
		private readonly MwfQzEvent [] event_buf = new MwfQzEvent [256];

		private bool initialized;
		private bool themes_enabled;
		private bool quit_posted;
		private bool in_doevents;

		private IntPtr active_window;
		private IntPtr focus_window;
		private IntPtr last_mouse_hwnd;
		private IntPtr pointer_toplevel_hwnd;
		private Point mouse_position;
		private MouseButtons mouse_buttons;
		private Keys modifier_keys;
		private bool caps_lock;
		private bool num_lock;

		private IntPtr grab_hwnd;
		private bool grab_confined;
		private Rectangle grab_area;

		private uint last_click_time;
		private int last_click_x;
		private int last_click_y;
		private uint last_click_button;
		private IntPtr last_click_hwnd;

		private IntPtr caret_hwnd;
		private int caret_x, caret_y, caret_w, caret_h;
		private bool caret_visible;
		private bool caret_on;
		private Timer caret_timer;

		private IntPtr override_cursor;
		private bool cursor_visible = true;

		private Bitmap measure_bmp;
		private Graphics measure_graphics;

		private readonly Dictionary<int, object> clipboard_local = new Dictionary<int, object> ();
		private readonly Dictionary<string, int> clipboard_formats = new Dictionary<string, int> ();
		private int next_clipboard_format_id = 100;

		[ThreadStatic]
		private static Stack<ActivePaintContext> paint_stack;

		internal override event EventHandler Idle;
		#endregion

		#region Singleton & Init
		private XplatUIQuartz ()
		{
			measure_bmp = new Bitmap (1, 1, PixelFormat.Format32bppPArgb);
			measure_graphics = Graphics.FromImage (measure_bmp);
		}

		public static bool TryProbeQuartz ()
		{
			try {
				return mwf_qz_init () != 0;
			} catch (DllNotFoundException) {
				return false;
			} catch (EntryPointNotFoundException) {
				return false;
			}
		}

		public static XplatUIQuartz GetInstance ()
		{
			lock (instance_lock) {
				if (instance == null) {
					instance = new XplatUIQuartz ();
				}
				return instance;
			}
		}

		internal override IntPtr InitializeDriver ()
		{
			if (!initialized) {
				if (mwf_qz_init () == 0) {
					throw new InvalidOperationException ("Failed to connect to Quartz display.");
				}
				initialized = true;
			}
			return IntPtr.Zero;
		}

		internal override void ShutdownDriver (IntPtr token)
		{
			if (initialized) {
				initialized = false;
				mwf_qz_shutdown ();
			}
		}

		internal override void EnableThemes ()
		{
			themes_enabled = true;
		}
		#endregion

		#region Properties
		internal override int CaptionHeight { get { return 24; } }
		internal override Size CursorSize { get { return new Size (24, 24); } }
		internal override bool DragFullWindows { get { return true; } }
		internal override Size DragSize { get { return new Size (4, 4); } }
		internal override Size FrameBorderSize { get { return new Size (4, 4); } }
		internal override Size IconSize { get { return new Size (32, 32); } }
		internal override Size MaxWindowTrackSize {
			get {
				GetDisplaySize (out Size sz);
				return sz;
			}
		}
		internal override bool MenuAccessKeysUnderlined { get { return false; } }
		internal override Size MinimizedWindowSpacingSize { get { return new Size (160, 24); } }
		internal override Size MinimumWindowSize { get { return new Size (112, 32); } }
		internal override Size SmallIconSize { get { return new Size (16, 16); } }
		internal override int MouseButtonCount { get { return 5; } }
		internal override bool MouseButtonsSwapped { get { return false; } }
		internal override bool MouseWheelPresent { get { return true; } }
		internal override Keys ModifierKeys { get { return modifier_keys; } }
		internal override MouseButtons MouseButtons { get { return mouse_buttons; } }
		internal override Point MousePosition { get { return mouse_position; } }
		internal override int KeyboardSpeed { get { return 31; } }
		internal override int KeyboardDelay { get { return 1; } }
		internal override bool ThemesEnabled { get { return themes_enabled; } }

		internal override Rectangle VirtualScreen {
			get {
				GetDisplaySize (out Size sz);
				return new Rectangle (0, 0, sz.Width, sz.Height);
			}
		}

		internal override Rectangle WorkingArea {
			get {
				GetDisplaySize (out Size sz);
				return new Rectangle (0, 0, sz.Width, sz.Height);
			}
		}

		internal override Screen [] AllScreens {
			get {
				Rectangle r = VirtualScreen;
				return new Screen [] { new Screen (true, "Quartz-0", r, r) };
			}
		}

		internal override void GetDisplaySize (out Size size)
		{
			int w = 1920, h = 1080;
			if (initialized) {
				mwf_qz_get_screen_size (out w, out h);
			}
			size = new Size (w > 0 ? w : 1920, h > 0 ? h : 1080);
		}
		#endregion

		#region Coordinate & Hierarchy Helpers
		private static bool StyleSet (int style, WindowStyles bit)
		{
			return (style & (int) bit) == (int) bit;
		}

		private static bool ExStyleSet (int exStyle, WindowExStyles bit)
		{
			return (exStyle & (int) bit) == (int) bit;
		}

		private Hwnd GetTopLevelHwnd (Hwnd hwnd)
		{
			if (hwnd == null) return null;
			Hwnd cur = hwnd;
			int guard = 0;
			while (cur.parent != null && guard++ < 128) {
				cur = cur.parent;
			}
			return cur;
		}

		private QzWindowInfo GetTopLevelInfo (Hwnd hwnd)
		{
			Hwnd top = GetTopLevelHwnd (hwnd);
			if (top == null) return null;
			QzWindowInfo info;
			toplevels.TryGetValue (top.Handle, out info);
			return info;
		}

		private bool IsEffectivelyVisible (Hwnd hwnd)
		{
			Hwnd cur = hwnd;
			int guard = 0;
			while (cur != null && guard++ < 128) {
				if (!cur.visible || cur.zombie) return false;
				cur = cur.parent;
			}
			return true;
		}

		private Point GetOffsetInTopLevel (Hwnd hwnd, bool includeOwnClientOffset)
		{
			int ox = 0;
			int oy = 0;
			if (includeOwnClientOffset) {
				Rectangle cr = hwnd.ClientRect;
				ox += cr.X;
				oy += cr.Y;
			}
			Hwnd cur = hwnd;
			int guard = 0;
			while (cur.parent != null && guard++ < 128) {
				ox += cur.x;
				oy += cur.y;
				Rectangle pcr = cur.parent.ClientRect;
				ox += pcr.X;
				oy += pcr.Y;
				cur = cur.parent;
			}
			return new Point (ox, oy);
		}

		private Rectangle GetClipRectInTopLevel (Hwnd hwnd, bool client)
		{
			Hwnd top = GetTopLevelHwnd (hwnd);
			if (top == null) return Rectangle.Empty;

			Point selfOff = GetOffsetInTopLevel (hwnd, client);
			Rectangle rect = client
				? new Rectangle (selfOff.X, selfOff.Y, hwnd.ClientRect.Width, hwnd.ClientRect.Height)
				: new Rectangle (selfOff.X, selfOff.Y, hwnd.width, hwnd.height);

			Hwnd cur = hwnd.parent;
			int guard = 0;
			while (cur != null && guard++ < 128) {
				Point pOff = GetOffsetInTopLevel (cur, true);
				Rectangle pRect = new Rectangle (pOff.X, pOff.Y, cur.ClientRect.Width, cur.ClientRect.Height);
				rect = Rectangle.Intersect (rect, pRect);
				cur = cur.parent;
			}

			rect = Rectangle.Intersect (rect, new Rectangle (0, 0, top.width, top.height));
			return rect;
		}

		private void SyncControlGeometryRecursive (Hwnd hwnd)
		{
			if (hwnd == null || hwnd.zombie) return;
			Hwnd top = GetTopLevelHwnd (hwnd);
			if (top != null && toplevels.ContainsKey (top.Handle)) {
				Point off = GetOffsetInTopLevel (hwnd, false);
				bool vis = IsEffectivelyVisible (hwnd);
				mwf_qz_register_control_geometry (
					(ulong) hwnd.Handle.ToInt64 (),
					(ulong) top.Handle.ToInt64 (),
					off.X, off.Y,
					Math.Max (1, hwnd.width),
					Math.Max (1, hwnd.height),
					vis ? 1 : 0);
			}
			if (hwnd.children != null) {
				for (int i = 0; i < hwnd.children.Count; i++) {
					Hwnd child = hwnd.children [i] as Hwnd;
					if (child != null) SyncControlGeometryRecursive (child);
				}
			}
		}

		private void PerformNCCalc (Hwnd hwnd)
		{
			if (hwnd == null) return;
			XplatUIWin32.NCCALCSIZE_PARAMS ncp = new XplatUIWin32.NCCALCSIZE_PARAMS ();
			ncp.rgrc1.left = 0;
			ncp.rgrc1.top = 0;
			ncp.rgrc1.right = hwnd.width;
			ncp.rgrc1.bottom = hwnd.height;

			IntPtr ptr = Marshal.AllocHGlobal (Marshal.SizeOf (typeof (XplatUIWin32.NCCALCSIZE_PARAMS)));
			try {
				Marshal.StructureToPtr (ncp, ptr, false);
				NativeWindow.WndProc (hwnd.Handle, Msg.WM_NCCALCSIZE, (IntPtr) 1, ptr);
				ncp = (XplatUIWin32.NCCALCSIZE_PARAMS) Marshal.PtrToStructure (ptr, typeof (XplatUIWin32.NCCALCSIZE_PARAMS));
			} finally {
				Marshal.FreeHGlobal (ptr);
			}

			int cw = Math.Max (0, ncp.rgrc1.right - ncp.rgrc1.left);
			int ch = Math.Max (0, ncp.rgrc1.bottom - ncp.rgrc1.top);
			hwnd.ClientRect = new Rectangle (ncp.rgrc1.left, ncp.rgrc1.top, cw, ch);
		}
		#endregion

		#region Window Management
		private QzWindowInfo ResolvePopupParent (Hwnd hwnd, QzWindowInfo selfInfo)
		{
			if (hwnd == null) return null;

			// 1. For ToolStripDropDown (menus & nested submenus), follow OwnerItem -> Parent (either MenuStrip's Form or parent ToolStripDropDown)
			Control ctrl = Control.FromHandle (hwnd.Handle);
			ToolStripDropDown dd = ctrl as ToolStripDropDown;
			if (dd != null && dd.OwnerItem != null) {
				Control ownerCtrl = dd.OwnerItem.Parent ?? dd.OwnerItem.Owner;
				if (ownerCtrl != null && ownerCtrl.IsHandleCreated) {
					Hwnd ownerHwnd = Hwnd.ObjectFromHandle (ownerCtrl.Handle);
					QzWindowInfo ownerTop = GetTopLevelInfo (ownerHwnd);
					if (ownerTop != null && ownerTop != selfInfo && ownerTop.Hwnd != null && ownerTop.Hwnd.visible) {
						return ownerTop;
					}
				}
			}

			// 2. Explicit owner window
			if (hwnd.owner != null) {
				QzWindowInfo ownerTop = GetTopLevelInfo (hwnd.owner);
				if (ownerTop != null && ownerTop != selfInfo && ownerTop.Hwnd != null && ownerTop.Hwnd.visible) {
					return ownerTop;
				}
			}

			// 3. Currently pointer-focused surface (e.g., parent popup menu during hover)
			if (pointer_toplevel_hwnd != IntPtr.Zero) {
				QzWindowInfo ptrInfo;
				if (toplevels.TryGetValue (pointer_toplevel_hwnd, out ptrInfo) && ptrInfo != selfInfo && ptrInfo.Hwnd != null && ptrInfo.Hwnd.visible) {
					return ptrInfo;
				}
			}

			// 4. Active toplevel window
			if (active_window != IntPtr.Zero) {
				Hwnd act = Hwnd.ObjectFromHandle (active_window);
				QzWindowInfo actTop = GetTopLevelInfo (act);
				if (actTop != null && actTop != selfInfo && actTop.Hwnd != null && actTop.Hwnd.visible) {
					return actTop;
				}
			}

			// 5. Fallback: any visible non-popup toplevel
			foreach (QzWindowInfo cand in toplevels.Values) {
				if (cand != selfInfo && !cand.IsPopup && cand.Hwnd != null && cand.Hwnd.visible) {
					return cand;
				}
			}

			return null;
		}

		internal override IntPtr CreateWindow (CreateParams cp)
		{
			Hwnd hwnd = new Hwnd ();
			IntPtr id = new IntPtr (Interlocked.Increment (ref next_hwnd_id));
			hwnd.WholeWindow = id;
			hwnd.ClientWindow = id;

			int x = cp.X;
			int y = cp.Y;
			int width = cp.Width;
			int height = cp.Height;
			if (x == int.MinValue) x = 100;
			if (y == int.MinValue) y = 100;
			if (width < 1) width = 1;
			if (height < 1) height = 1;

			Hwnd parent = cp.Parent != IntPtr.Zero ? Hwnd.ObjectFromHandle (cp.Parent) : null;
			bool isChild = parent != null || StyleSet (cp.Style, WindowStyles.WS_CHILD);

			hwnd.x = x;
			hwnd.y = y;
			hwnd.width = width;
			hwnd.height = height;
			hwnd.initial_style = cp.WindowStyle;
			hwnd.initial_ex_style = cp.WindowExStyle;
			hwnd.enabled = !StyleSet (cp.Style, WindowStyles.WS_DISABLED);
			hwnd.visible = false;

			if (StyleSet (cp.Style, WindowStyles.WS_BORDER))
				hwnd.border_style = FormBorderStyle.FixedSingle;
			if (StyleSet (cp.Style, WindowStyles.WS_THICKFRAME))
				hwnd.border_style = FormBorderStyle.Sizable;
			if (ExStyleSet (cp.ExStyle, WindowExStyles.WS_EX_CLIENTEDGE))
				hwnd.border_style = FormBorderStyle.Fixed3D;

			hwnd.Parent = parent;

			if (!isChild) {
				bool isPopup = (cp.control is ToolStripDropDown)
					|| (StyleSet (cp.Style, WindowStyles.WS_POPUP) && !StyleSet (cp.Style, WindowStyles.WS_CAPTION));
				bool hasDecorations = StyleSet (cp.Style, WindowStyles.WS_CAPTION) && !isPopup;

				QzWindowInfo parentTopInfo = null;
				int popupX = 0, popupY = 0;

				if (isPopup) {
					parentTopInfo = ResolvePopupParent (hwnd, null);
					if (parentTopInfo != null) {
						popupX = x - parentTopInfo.Hwnd.x;
						popupY = y - parentTopInfo.Hwnd.y;
					}
				} else if (cp.Parent != IntPtr.Zero) {
					parentTopInfo = GetTopLevelInfo (parent);
				}

				bool canResize = StyleSet (cp.Style, WindowStyles.WS_THICKFRAME);
				IntPtr nativeWin = mwf_qz_window_create (
					(ulong) id.ToInt64 (),
					x, y,
					width, height,
					isPopup ? 1 : 0,
					parentTopInfo != null ? parentTopInfo.NativeWindow : IntPtr.Zero,
					popupX, popupY,
					hasDecorations ? 1 : 0,
					canResize ? 1 : 0);

				QzWindowInfo info = new QzWindowInfo {
					NativeWindow = nativeWin,
					Hwnd = hwnd,
					IsPopup = isPopup,
					PopupParent = isPopup ? parentTopInfo : null,
					Title = cp.Caption ?? String.Empty,
				};
				if (!String.IsNullOrEmpty (cp.Caption)) {
					mwf_qz_window_set_title (nativeWin, cp.Caption);
					window_texts [id] = cp.Caption;
				}
				toplevels [id] = info;
			} else if (!String.IsNullOrEmpty (cp.Caption)) {
				window_texts [id] = cp.Caption;
			}

			PerformNCCalc (hwnd);
			SyncControlGeometryRecursive (hwnd);

			SendMessage (id, Msg.WM_CREATE, IntPtr.Zero, IntPtr.Zero);

			if (StyleSet (cp.Style, WindowStyles.WS_VISIBLE)) {
				SetVisible (id, true, false);
			}

			return id;
		}

		internal override IntPtr CreateWindow (IntPtr Parent, int X, int Y, int Width, int Height)
		{
			CreateParams cp = new CreateParams ();
			cp.Parent = Parent;
			cp.X = X;
			cp.Y = Y;
			cp.Width = Width;
			cp.Height = Height;
			if (Parent != IntPtr.Zero) cp.Style = (int) WindowStyles.WS_CHILD;
			return CreateWindow (cp);
		}

		internal override void DestroyWindow (IntPtr handle)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return;

			if (grab_hwnd == handle) UngrabWindow (handle);
			if (focus_window == handle) focus_window = IntPtr.Zero;
			if (active_window == handle) active_window = IntPtr.Zero;
			if (last_mouse_hwnd == handle) last_mouse_hwnd = IntPtr.Zero;
			if (pointer_toplevel_hwnd == handle) pointer_toplevel_hwnd = IntPtr.Zero;
			if (caret_hwnd == handle) DestroyCaret (handle);

			SendMessage (handle, Msg.WM_DESTROY, IntPtr.Zero, IntPtr.Zero);
			mwf_qz_unregister_control_geometry ((ulong) handle.ToInt64 ());


			QzWindowInfo info;
			if (toplevels.TryGetValue (handle, out info)) {
				toplevels.Remove (handle);
				if (info.NativeWindow != IntPtr.Zero) {
					mwf_qz_window_destroy (info.NativeWindow);
					info.NativeWindow = IntPtr.Zero;
				}
			}

			window_texts.Remove (handle);
			menu_collapsed_forms.Remove (handle);
			hwnd.Dispose ();
			PostMessage (handle, Msg.WM_NULL, IntPtr.Zero, IntPtr.Zero);
		}

		private readonly Dictionary<uint, ToolStripItem> menu_items_by_id = new Dictionary<uint, ToolStripItem> ();
		private readonly Dictionary<uint, IntPtr> native_submenus_by_id = new Dictionary<uint, IntPtr> ();
		private readonly Queue<ToolStripItem> pending_menu_clicks = new Queue<ToolStripItem> ();
		private readonly HashSet<IntPtr> menu_collapsed_forms = new HashSet<IntPtr> ();
		private uint next_menu_item_id = 1;
		private MwfQzMenuOpenCallback menu_open_cb;
		private IntPtr active_menu_form_hwnd = IntPtr.Zero;

		private void EnsureMenuCallback ()
		{
			if (menu_open_cb == null) {
				menu_open_cb = new MwfQzMenuOpenCallback (OnNativeMenuOpen);
				mwf_qz_menu_set_open_callback (menu_open_cb);
			}
		}

		private static void ConvertShortcutKeys (Keys keys, out string keyEquiv, out uint mods)
		{
			keyEquiv = String.Empty;
			mods = 0;
			if (keys == Keys.None) return;

			if ((keys & Keys.Control) != 0) mods |= MWF_QZ_MOD_SUPER; // Map Ctrl -> Cmd on macOS
			if ((keys & Keys.Alt) != 0) mods |= MWF_QZ_MOD_ALT;
			if ((keys & Keys.Shift) != 0) mods |= MWF_QZ_MOD_SHIFT;

			Keys kc = keys & Keys.KeyCode;
			if (kc >= Keys.A && kc <= Keys.Z) {
				keyEquiv = ((char) ('a' + (kc - Keys.A))).ToString ();
			} else if (kc >= Keys.D0 && kc <= Keys.D9) {
				keyEquiv = ((char) ('0' + (kc - Keys.D0))).ToString ();
			} else if (kc >= Keys.F1 && kc <= Keys.F12) {
				keyEquiv = ((char) (0xF704 + (kc - Keys.F1))).ToString ();
			} else if (kc == Keys.Return) {
				keyEquiv = "\r";
			} else if (kc == Keys.Escape) {
				keyEquiv = "\u001b";
			} else if (kc == Keys.Delete) {
				keyEquiv = "\u007f";
			} else if (kc == Keys.Back) {
				keyEquiv = "\b";
			} else if (kc == Keys.Tab) {
				keyEquiv = "\t";
			} else if (kc == Keys.Space) {
				keyEquiv = " ";
			}
		}

		private void PopulateNativeSubmenu (IntPtr nativeMenu, ToolStripItemCollection items)
		{
			if (nativeMenu == IntPtr.Zero || items == null) return;
			for (int i = 0; i < items.Count; i++) {
				ToolStripItem item = items [i];
				if (item == null || !item.Available) continue;

				if (item is ToolStripSeparator) {
					mwf_qz_menu_add_item (nativeMenu, String.Empty, String.Empty, 0, 0, 0, 0, 1, 0);
					continue;
				}

				uint id = next_menu_item_id++;
				menu_items_by_id [id] = item;

				ToolStripDropDownItem ddi = item as ToolStripDropDownItem;
				ToolStripMenuItem mi = item as ToolStripMenuItem;
				bool hasSub = ddi != null && (ddi.HasDropDownItems || ddi.DropDownItems.Count > 0 || ddi.HasDropDownListenersForQuartz);
				string keyEquiv = String.Empty;
				uint keyMods = 0;
				if (!hasSub && mi != null && mi.ShortcutKeys != Keys.None) {
					ConvertShortcutKeys (mi.ShortcutKeys, out keyEquiv, out keyMods);
				}

				IntPtr childSub = mwf_qz_menu_add_item (
					nativeMenu,
					item.Text ?? String.Empty,
					keyEquiv,
					keyMods,
					id,
					item.Enabled ? 1 : 0,
					(mi != null && mi.Checked) ? 1 : 0,
					0,
					hasSub ? 1 : 0);

				if (hasSub && childSub != IntPtr.Zero) {
					native_submenus_by_id [id] = childSub;
					PopulateNativeSubmenu (childSub, ddi.DropDownItems);
				}
			}
		}

		private void OnNativeMenuOpen (uint itemId)
		{
			ToolStripItem item;
			IntPtr sub;
			if (!menu_items_by_id.TryGetValue (itemId, out item)) return;
			if (!native_submenus_by_id.TryGetValue (itemId, out sub) || sub == IntPtr.Zero) return;

			ToolStripDropDownItem ddi = item as ToolStripDropDownItem;
			if (ddi == null) return;

			try {
				ddi.RaiseDropDownOpeningForQuartz ();
			} catch {
			}

			mwf_qz_menu_clear_children (sub);
			PopulateNativeSubmenu (sub, ddi.DropDownItems);
		}

		private void SyncGlobalMenuBarForHwnd (IntPtr handle)
		{
			if (handle == IntPtr.Zero) return;
			Form form = Control.FromHandle (handle) as Form;
			if (form == null) return;
			MenuStrip strip = form.MainMenuStrip;
			if (strip == null) return;

			EnsureMenuCallback ();
			active_menu_form_hwnd = handle;

			if (strip.Visible) {
				int menuHeight = strip.Height > 0 ? strip.Height : 24;
				strip.Visible = false;
				if (strip.Dock == DockStyle.Top && menu_collapsed_forms.Add (handle)) {
					form.SuspendLayout ();
					for (int i = 0; i < form.Controls.Count; i++) {
						Control c = form.Controls [i];
						if (c == null || c == strip || c.Dock != DockStyle.None) continue;
						if ((c.Anchor & AnchorStyles.Top) == 0) continue;
						if (c.Top >= menuHeight - 4) {
							int dy = Math.Min (menuHeight, c.Top);
							c.Top -= dy;
							if ((c.Anchor & AnchorStyles.Bottom) != 0) {
								c.Height += dy;
							}
						}
					}
					form.ResumeLayout (true);
				}
			}

			menu_items_by_id.Clear ();
			native_submenus_by_id.Clear ();
			next_menu_item_id = 1;

			string appName = !String.IsNullOrEmpty (Application.ProductName) ? Application.ProductName : "EmuHawk";
			mwf_qz_menu_clear (appName);

			for (int i = 0; i < strip.Items.Count; i++) {
				ToolStripItem top = strip.Items [i];
				if (top == null || !top.Available) continue;
				uint id = next_menu_item_id++;
				menu_items_by_id [id] = top;
				IntPtr sub = mwf_qz_menu_add_top (top.Text ?? String.Empty, id);
				if (sub != IntPtr.Zero) {
					native_submenus_by_id [id] = sub;
					ToolStripDropDownItem ddi = top as ToolStripDropDownItem;
					if (ddi != null) {
						PopulateNativeSubmenu (sub, ddi.DropDownItems);
					}
				}
			}
		}

		internal override bool SetVisible (IntPtr handle, bool visible, bool activate)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return false;

			bool wasVisible = hwnd.visible;
			hwnd.visible = visible;
			hwnd.mapped = visible;

			QzWindowInfo info;
			if (toplevels.TryGetValue (handle, out info)) {
				if (visible && info.IsPopup) {
					QzWindowInfo parentTopInfo = ResolvePopupParent (hwnd, info);
					info.PopupParent = parentTopInfo;
					if (parentTopInfo != null) {
						int px = hwnd.x - parentTopInfo.Hwnd.x;
						int py = hwnd.y - parentTopInfo.Hwnd.y;
						mwf_qz_window_set_popup_pos (info.NativeWindow, parentTopInfo.NativeWindow, px, py);
					}
				} else if (!visible && info.IsPopup) {
					info.PopupParent = null;
				}
				mwf_qz_window_set_visible (info.NativeWindow, visible ? 1 : 0);
				if (visible) {
					if (!info.IsPopup) {
						IntPtr prev = active_window;
						active_window = handle;
						if (prev != IntPtr.Zero && prev != handle) {
							SendMessage (prev, Msg.WM_ACTIVATE, (IntPtr) WindowActiveFlags.WA_INACTIVE, handle);
						}
						SendMessage (handle, Msg.WM_ACTIVATE, (IntPtr) WindowActiveFlags.WA_ACTIVE, prev);
						SyncGlobalMenuBarForHwnd (handle);
					}
					InvalidateSubtree (hwnd, new Rectangle (0, 0, hwnd.width, hwnd.height));
					info.NeedsPresent = true;
				} else {
					PostMessage (handle, Msg.WM_NULL, IntPtr.Zero, IntPtr.Zero);
				}
			} else if (wasVisible != visible) {
				if (visible) {
					InvalidateSubtree (hwnd, new Rectangle (0, 0, hwnd.width, hwnd.height));
				} else if (hwnd.parent != null) {
					Invalidate (hwnd.parent.Handle, new Rectangle (hwnd.x, hwnd.y, hwnd.width, hwnd.height), true);
				}
			}

			SyncControlGeometryRecursive (hwnd);

			if (wasVisible != visible) {
				SendMessage (handle, Msg.WM_SHOWWINDOW, visible ? (IntPtr) 1 : IntPtr.Zero, IntPtr.Zero);
			}
			return true;
		}

		internal override bool IsVisible (IntPtr handle)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			return hwnd != null && hwnd.visible;
		}

		internal override bool IsEnabled (IntPtr handle)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			return hwnd != null && hwnd.enabled;
		}

		internal override void EnableWindow (IntPtr handle, bool Enable)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return;
			hwnd.enabled = Enable;
			// Only invalidate child controls (buttons, textboxes, etc.) on enable toggle;
			// invalidating a top-level Form wipes out non-WM_PAINT surfaces (like GDIPlusControl)
			// when modal dialogs disable their owner.
			if (hwnd.parent != null) {
				Invalidate (handle, new Rectangle (0, 0, hwnd.width, hwnd.height), false);
			}
		}

		internal override IntPtr SetParent (IntPtr handle, IntPtr parent)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return IntPtr.Zero;
			IntPtr oldParent = hwnd.parent != null ? hwnd.parent.Handle : IntPtr.Zero;
			Hwnd newParent = parent != IntPtr.Zero ? Hwnd.ObjectFromHandle (parent) : null;

			// If previously a toplevel and now reparented into a child, destroy native surface
			QzWindowInfo info;
			if (newParent != null && toplevels.TryGetValue (handle, out info)) {
				toplevels.Remove (handle);
				if (info.NativeWindow != IntPtr.Zero) {
					mwf_qz_window_destroy (info.NativeWindow);
				}
			}

			hwnd.Parent = newParent;
			SyncControlGeometryRecursive (hwnd);
			if (newParent != null && IsEffectivelyVisible (hwnd)) {
				InvalidateSubtree (hwnd, new Rectangle (0, 0, hwnd.width, hwnd.height));
			}
			return oldParent;
		}

		internal override IntPtr GetParent (IntPtr handle, bool with_owner)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return IntPtr.Zero;
			if (hwnd.parent != null) return hwnd.parent.Handle;
			if (with_owner && hwnd.owner != null) return hwnd.owner.Handle;
			return IntPtr.Zero;
		}

		internal override void SetWindowPos (IntPtr handle, int x, int y, int width, int height)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return;
			if (width < 0) width = 0;
			if (height < 0) height = 0;

			bool moved = hwnd.x != x || hwnd.y != y;
			bool resized = hwnd.width != width || hwnd.height != height;

			Rectangle oldBounds = new Rectangle (hwnd.x, hwnd.y, hwnd.width, hwnd.height);
			hwnd.x = x;
			hwnd.y = y;
			hwnd.width = width;
			hwnd.height = height;

			QzWindowInfo info;
			if (toplevels.TryGetValue (handle, out info)) {
				if (info.IsPopup && moved) {
					QzWindowInfo p = info.PopupParent ?? ResolvePopupParent (hwnd, info);
					if (p != null) {
						info.PopupParent = p;
						mwf_qz_window_set_popup_pos (info.NativeWindow, p.NativeWindow, x - p.Hwnd.x, y - p.Hwnd.y);
					}
				} else if (moved) {
					mwf_qz_window_move (info.NativeWindow, x, y);
				}
				if (resized && width > 0 && height > 0) {
					mwf_qz_window_resize (info.NativeWindow, width, height);
				}
			}

			if (resized) {
				PerformNCCalc (hwnd);
			}

			SyncControlGeometryRecursive (hwnd);

			if (moved || resized) {
				SendMessage (handle, Msg.WM_WINDOWPOSCHANGED, IntPtr.Zero, IntPtr.Zero);

				if (hwnd.parent != null && hwnd.visible) {
					Invalidate (hwnd.parent.Handle, oldBounds, true);
				}
				if (hwnd.visible) {
					InvalidateSubtree (hwnd, new Rectangle (0, 0, hwnd.width, hwnd.height));
					if (info != null) info.NeedsPresent = true;
				}
			}
		}

		internal override void GetWindowPos (IntPtr handle, bool is_toplevel, out int x, out int y, out int width, out int height, out int client_width, out int client_height)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) {
				x = y = width = height = client_width = client_height = 0;
				return;
			}
			x = hwnd.x;
			y = hwnd.y;
			width = hwnd.width;
			height = hwnd.height;
			client_width = hwnd.ClientRect.Width;
			client_height = hwnd.ClientRect.Height;
		}

		internal override bool CalculateWindowRect (ref Rectangle ClientRect, CreateParams cp, Menu menu, out Rectangle WindowRect)
		{
			// On Quartz with compositor decorations (or borderless), top-level surface size == client size
			if (cp.Parent == IntPtr.Zero && !StyleSet (cp.Style, WindowStyles.WS_CHILD)) {
				WindowRect = ClientRect;
				return true;
			}
			WindowRect = Hwnd.GetWindowRectangle (cp, menu, ClientRect);
			return true;
		}

		internal override FormWindowState GetWindowState (IntPtr handle)
		{
			QzWindowInfo info;
			if (toplevels.TryGetValue (handle, out info)) return info.WindowState;
			return FormWindowState.Normal;
		}

		internal override void SetWindowState (IntPtr handle, FormWindowState state)
		{
			QzWindowInfo info;
			if (!toplevels.TryGetValue (handle, out info)) return;
			info.WindowState = state;
			int st = state == FormWindowState.Minimized ? 1 : (state == FormWindowState.Maximized ? 2 : 0);
			mwf_qz_window_set_state (info.NativeWindow, st);
		}

		internal override void SetWindowMinMax (IntPtr handle, Rectangle maximized, Size min, Size max)
		{
			QzWindowInfo info;
			if (!toplevels.TryGetValue (handle, out info)) return;
			int minW = Math.Max (0, min.Width);
			int minH = Math.Max (0, min.Height);
			int maxW = Math.Max (0, max.Width);
			int maxH = Math.Max (0, max.Height);
			mwf_qz_window_set_min_max (info.NativeWindow, minW, minH, maxW, maxH);
		}

		internal override void SetWindowStyle (IntPtr handle, CreateParams cp)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return;
			hwnd.initial_style = cp.WindowStyle;
			hwnd.initial_ex_style = cp.WindowExStyle;
		}

		internal override void SetBorderStyle (IntPtr handle, FormBorderStyle border_style)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return;
			hwnd.border_style = border_style;
			PerformNCCalc (hwnd);
		}

		internal override void SetMenu (IntPtr handle, Menu menu)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) return;
			hwnd.menu = menu;
			RequestNCRecalc (handle);
		}

		internal override bool Text (IntPtr handle, string text)
		{
			window_texts [handle] = text ?? String.Empty;
			QzWindowInfo info;
			if (toplevels.TryGetValue (handle, out info)) {
				info.Title = text ?? String.Empty;
				mwf_qz_window_set_title (info.NativeWindow, info.Title);
			}
			return true;
		}

		internal override bool GetText (IntPtr handle, out string text)
		{
			if (!window_texts.TryGetValue (handle, out text)) text = String.Empty;
			return true;
		}

		internal override void Activate (IntPtr handle)
		{
			IntPtr prev = active_window;
			active_window = handle;
			if (prev != IntPtr.Zero && prev != handle) {
				SendMessage (prev, Msg.WM_ACTIVATE, (IntPtr) WindowActiveFlags.WA_INACTIVE, handle);
			}
			if (handle != IntPtr.Zero) {
				SendMessage (handle, Msg.WM_ACTIVATE, (IntPtr) WindowActiveFlags.WA_ACTIVE, prev);
			}
		}

		internal override void SetModal (IntPtr handle, bool Modal)
		{
		}

		internal override bool SetZOrder (IntPtr hWnd, IntPtr AfterhWnd, bool Top, bool Bottom)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (hWnd);
			if (hwnd == null || hwnd.parent == null || hwnd.parent.children == null) return true;
			ArrayList list = hwnd.parent.children;
			if (!list.Contains (hwnd)) return true;
			list.Remove (hwnd);
			// In our Z-order convention, index 0 = back (painted first), last = front (painted last, hit-tested first)
			if (Top) {
				list.Add (hwnd);
			} else if (Bottom) {
				list.Insert (0, hwnd);
			} else if (AfterhWnd != IntPtr.Zero) {
				Hwnd after = Hwnd.ObjectFromHandle (AfterhWnd);
				int idx = after != null ? list.IndexOf (after) : -1;
				if (idx >= 0) list.Insert (idx, hwnd);
				else list.Add (hwnd);
			} else {
				list.Add (hwnd);
			}
			if (IsEffectivelyVisible (hwnd)) {
				InvalidateSubtree (hwnd.parent, new Rectangle (hwnd.x, hwnd.y, hwnd.width, hwnd.height));
			}
			return true;
		}

		internal override bool SetTopmost (IntPtr hWnd, bool Enabled)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (hWnd);
			if (hwnd != null) hwnd.topmost = Enabled;
			return true;
		}

		internal override bool SetOwner (IntPtr hWnd, IntPtr hWndOwner)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (hWnd);
			if (hwnd == null) return false;
			hwnd.owner = hWndOwner != IntPtr.Zero ? Hwnd.ObjectFromHandle (hWndOwner) : null;
			QzWindowInfo info;
			if (toplevels.TryGetValue (hWnd, out info)) {
				QzWindowInfo ownerInfo = hwnd.owner != null ? GetTopLevelInfo (hwnd.owner) : null;
				mwf_qz_window_set_parent (info.NativeWindow, ownerInfo != null ? ownerInfo.NativeWindow : IntPtr.Zero);
			}
			return true;
		}

		internal override void BeginMoveResize (IntPtr handle)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			QzWindowInfo info = GetTopLevelInfo (hwnd);
			if (info != null) mwf_qz_window_begin_move (info.NativeWindow);
		}

		internal override double GetWindowTransparency (IntPtr handle) { return 1.0; }
		internal override void SetWindowTransparency (IntPtr handle, double transparency, Color key) { }
		internal override TransparencySupport SupportsTransparency () { return TransparencySupport.None; }
		internal override void SetIcon (IntPtr handle, Icon icon) { }
		internal override void SetAllowDrop (IntPtr handle, bool value) { }
		internal override DragDropEffects StartDrag (IntPtr handle, object data, DragDropEffects allowedEffects) { return DragDropEffects.None; }
		#endregion

		#region Painting (Double-Buffered wl_shm ARGB32, Strict Top-Down Tree Order)
		private void MarkDirty (Hwnd hwnd, bool client)
		{
			if (hwnd == null || hwnd.zombie || !IsEffectivelyVisible (hwnd)) return;
			if (client) {
				hwnd.expose_pending = true;
			} else {
				hwnd.nc_expose_pending = true;
			}
			if (initialized) mwf_qz_wakeup ();
		}

		private void InvalidateSubtree (Hwnd hwnd, Rectangle rc)
		{
			if (hwnd == null || hwnd.zombie || !IsEffectivelyVisible (hwnd)) return;
			if (hwnd.parent != null && GetClipRectInTopLevel (hwnd, false).IsEmpty) return;
			if (rc.Width <= 0 || rc.Height <= 0) {
				rc = new Rectangle (0, 0, Math.Max (1, hwnd.width), Math.Max (1, hwnd.height));
			}

			if (hwnd.ClientRect.X != 0 || hwnd.ClientRect.Y != 0 ||
			    hwnd.ClientRect.Width != hwnd.width || hwnd.ClientRect.Height != hwnd.height) {
				hwnd.AddNcInvalidArea (new Rectangle (0, 0, hwnd.width, hwnd.height));
				MarkDirty (hwnd, false);
			}

			hwnd.AddInvalidArea (rc);
			MarkDirty (hwnd, true);

			if (hwnd.children != null) {
				for (int i = 0; i < hwnd.children.Count; i++) {
					Hwnd child = hwnd.children [i] as Hwnd;
					if (child == null || !child.visible || child.zombie) continue;
					Rectangle cBounds = new Rectangle (child.x, child.y, child.width, child.height);
					Rectangle inter = Rectangle.Intersect (rc, cBounds);
					if (!inter.IsEmpty) {
						int cw = child.ClientRect.Width > 0 ? child.ClientRect.Width : child.width;
						int ch = child.ClientRect.Height > 0 ? child.ClientRect.Height : child.height;
						Rectangle childLocal = new Rectangle (
							Math.Max (0, inter.X - child.x - child.ClientRect.X),
							Math.Max (0, inter.Y - child.y - child.ClientRect.Y),
							Math.Min (cw, inter.Width),
							Math.Min (ch, inter.Height));
						InvalidateSubtree (child, childLocal);
					}
				}
			}
		}

		private bool FindNextPaintInSubtree (Hwnd root, out IntPtr handle, out Msg paintMsg)
		{
			if (root == null || root.zombie || !root.visible) {
				handle = IntPtr.Zero;
				paintMsg = Msg.WM_NULL;
				return false;
			}
			if (root.nc_expose_pending) {
				handle = root.Handle;
				paintMsg = Msg.WM_NCPAINT;
				return true;
			}
			if (root.expose_pending) {
				handle = root.Handle;
				paintMsg = Msg.WM_PAINT;
				return true;
			}
			if (root.children != null) {
				for (int i = 0; i < root.children.Count; i++) {
					Hwnd child = root.children [i] as Hwnd;
					if (child != null && FindNextPaintInSubtree (child, out handle, out paintMsg)) {
						return true;
					}
				}
			}
			handle = IntPtr.Zero;
			paintMsg = Msg.WM_NULL;
			return false;
		}

		private bool TryGetNextPaintMessage (out MSG msg)
		{
			foreach (QzWindowInfo info in toplevels.Values) {
				if (info.Hwnd == null || !info.Hwnd.visible || info.Hwnd.zombie) continue;
				IntPtr h;
				Msg pm;
				if (FindNextPaintInSubtree (info.Hwnd, out h, out pm)) {
					msg = new MSG { hwnd = h, message = pm };
					return true;
				}
			}
			msg = default (MSG);
			return false;
		}

		internal override void Invalidate (IntPtr handle, Rectangle rc, bool clear)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null || hwnd.zombie) return;
			Rectangle full = new Rectangle (0, 0, Math.Max (1, hwnd.width), Math.Max (1, hwnd.height));
			if (clear || rc.IsEmpty) {
				rc = full;
			} else {
				// Expand partial invalidation rects by 2 logical px so anti-aliased strokes and 1px borders
				// at fractional HiDPI scales (e.g. 1.75x) never leave stray fringe pixels outside the clip rect.
				rc.Inflate (2, 2);
				rc = Rectangle.Intersect (rc, full);
				if (rc.IsEmpty) return;
			}
			InvalidateSubtree (hwnd, rc);
		}

		internal override void InvalidateNC (IntPtr handle)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null || hwnd.zombie) return;
			hwnd.AddNcInvalidArea (new Rectangle (0, 0, Math.Max (1, hwnd.width), Math.Max (1, hwnd.height)));
			MarkDirty (hwnd, false);
		}

		private bool HasDirtyAncestor (Hwnd hwnd)
		{
			Hwnd cur = hwnd != null ? hwnd.parent : null;
			int guard = 0;
			while (cur != null && guard++ < 128) {
				if (cur.expose_pending || cur.nc_expose_pending) return true;
				cur = cur.parent;
			}
			return false;
		}

		internal override void UpdateWindow (IntPtr handle)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null || hwnd.zombie || !IsEffectivelyVisible (hwnd)) return;
			// Do not paint a child prematurely while an ancestor is still dirty (the ancestor's paint would overwrite it)
			if (HasDirtyAncestor (hwnd)) return;
			IntPtr ph;
			Msg pm;
			int guard = 0;
			while (FindNextPaintInSubtree (hwnd, out ph, out pm) && guard++ < 4096) {
				SendMessage (ph, pm, IntPtr.Zero, IntPtr.Zero);
			}
			FlushPresents ();
		}

		private void GetHandleScale (IntPtr handle, out float sx, out float sy)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			QzWindowInfo topInfo = hwnd != null ? GetTopLevelInfo (hwnd) : null;
			if (topInfo != null && topInfo.NativeWindow != IntPtr.Zero) {
				uint s120 = mwf_qz_window_get_scale_120 (topInfo.NativeWindow);
				float s = s120 >= 60 ? s120 / 120.0f : 1.0f;
				sx = s;
				sy = s;
				return;
			}
			sx = 1.0f;
			sy = 1.0f;
		}

		internal override void CreateOffscreenDrawable (IntPtr handle, int width, int height, out object offscreen_drawable)
		{
			if (width < 1) width = 1;
			if (height < 1) height = 1;
			float sx, sy;
			GetHandleScale (handle, out sx, out sy);
			int pw = Math.Max (1, (int) Math.Ceiling (width * sx) + 1);
			int ph = Math.Max (1, (int) Math.Ceiling (height * sy) + 1);
			offscreen_drawable = new QuartzOffscreenDrawable {
				Handle = handle,
				Bitmap = new Bitmap (pw, ph, PixelFormat.Format32bppPArgb),
				LogicalW = width,
				LogicalH = height,
				ScaleX = sx,
				ScaleY = sy,
			};
		}

		internal override void DestroyOffscreenDrawable (object offscreen_drawable)
		{
			QuartzOffscreenDrawable d = offscreen_drawable as QuartzOffscreenDrawable;
			if (d != null) {
				if (d.Bitmap != null) {
					d.Bitmap.Dispose ();
					d.Bitmap = null;
				}
				return;
			}
			base.DestroyOffscreenDrawable (offscreen_drawable);
		}

		internal override Graphics GetOffscreenGraphics (object offscreen_drawable)
		{
			QuartzOffscreenDrawable d = offscreen_drawable as QuartzOffscreenDrawable;
			if (d == null) return base.GetOffscreenGraphics (offscreen_drawable);
			float sx, sy;
			GetHandleScale (d.Handle, out sx, out sy);
			int pw = Math.Max (1, (int) Math.Ceiling (d.LogicalW * sx) + 1);
			int ph = Math.Max (1, (int) Math.Ceiling (d.LogicalH * sy) + 1);
			if (d.Bitmap == null || d.Bitmap.Width != pw || d.Bitmap.Height != ph || d.ScaleX != sx || d.ScaleY != sy) {
				if (d.Bitmap != null) d.Bitmap.Dispose ();
				d.Bitmap = new Bitmap (pw, ph, PixelFormat.Format32bppPArgb);
				d.ScaleX = sx;
				d.ScaleY = sy;
			}
			Graphics g = Graphics.FromImage (d.Bitmap);
			if (d.ScaleX != 1.0f || d.ScaleY != 1.0f) {
				g.ScaleTransform (d.ScaleX, d.ScaleY);
			}
			return g;
		}

		internal override void BlitFromOffscreen (IntPtr dest_handle, Graphics dest_dc, object offscreen_drawable, Graphics offscreen_dc, Rectangle r)
		{
			QuartzOffscreenDrawable d = offscreen_drawable as QuartzOffscreenDrawable;
			if (d == null || d.Bitmap == null) {
				base.BlitFromOffscreen (dest_handle, dest_dc, offscreen_drawable, offscreen_dc, r);
				return;
			}
			if (d.ScaleX == 1.0f && d.ScaleY == 1.0f) {
				dest_dc.DrawImage (d.Bitmap, r, r, GraphicsUnit.Pixel);
				return;
			}
			RectangleF src = new RectangleF (
				r.X * d.ScaleX,
				r.Y * d.ScaleY,
				r.Width * d.ScaleX,
				r.Height * d.ScaleY);
			RectangleF dst = new RectangleF (r.X, r.Y, r.Width, r.Height);
			dest_dc.DrawImage (d.Bitmap, dst, src, GraphicsUnit.Pixel);
		}

		internal override Graphics CreateGraphics (IntPtr handle)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			QzWindowInfo topInfo = hwnd != null ? GetTopLevelInfo (hwnd) : null;
			if (topInfo != null && topInfo.NativeWindow != IntPtr.Zero) {
				int bw, bh, stride;
				IntPtr bufPtr = mwf_qz_window_get_buffer (topInfo.NativeWindow, out bw, out bh, out stride);
				if (bufPtr != IntPtr.Zero && bw > 0 && bh > 0) {
					Bitmap bmp = new Bitmap (bw, bh, stride, PixelFormat.Format32bppPArgb, bufPtr);
					Graphics g = Graphics.FromImage (bmp);
					float sx = (topInfo.Hwnd != null && topInfo.Hwnd.width > 0) ? (float) bw / topInfo.Hwnd.width : 1.0f;
					float sy = (topInfo.Hwnd != null && topInfo.Hwnd.height > 0) ? (float) bh / topInfo.Hwnd.height : 1.0f;
					if (sx != 1.0f || sy != 1.0f) {
						g.ScaleTransform (sx, sy);
						g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
						g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
					}
					Point off = GetOffsetInTopLevel (hwnd, true);
					Rectangle clip = GetClipRectInTopLevel (hwnd, true);
					if (!clip.IsEmpty) g.SetClip (clip);
					g.TranslateTransform (off.X, off.Y);
					topInfo.NeedsPresent = true;
					topInfo.PendingDamage = new Rectangle (0, 0, topInfo.Hwnd.width, topInfo.Hwnd.height);
					return g;
				}
			}
			return Graphics.FromImage (new Bitmap (1, 1, PixelFormat.Format32bppPArgb));
		}

		internal override PaintEventArgs PaintEventStart (ref Message msg, IntPtr handle, bool client)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (handle);
			if (hwnd == null) {
				Bitmap dummy = new Bitmap (1, 1, PixelFormat.Format32bppPArgb);
				return new PaintEventArgs (Graphics.FromImage (dummy), Rectangle.Empty);
			}

			QzWindowInfo topInfo = GetTopLevelInfo (hwnd);
			Bitmap shmBmp = null;
			Graphics g = null;
			Rectangle paintClipLocal;
			Rectangle topDamage = Rectangle.Empty;

			if (client) {
				paintClipLocal = hwnd.Invalid;
				if (paintClipLocal.IsEmpty) {
					paintClipLocal = new Rectangle (0, 0, Math.Max (1, hwnd.ClientRect.Width), Math.Max (1, hwnd.ClientRect.Height));
				}
				hwnd.expose_pending = false;
				hwnd.ClearInvalidArea ();
				// Because parent and child share one wl_shm canvas, painting a container overwrites overlapping children;
				// ensure those children repaint immediately afterward in top-down order before the frame is presented.
				if (hwnd.children != null && hwnd.children.Count > 0) {
					for (int i = 0; i < hwnd.children.Count; i++) {
						Hwnd child = hwnd.children [i] as Hwnd;
						if (child == null || !child.visible || child.zombie) continue;
						Rectangle cBounds = new Rectangle (child.x, child.y, child.width, child.height);
						Rectangle inter = Rectangle.Intersect (paintClipLocal, cBounds);
						if (!inter.IsEmpty && !GetClipRectInTopLevel (child, true).IsEmpty) {
							int cw = child.ClientRect.Width > 0 ? child.ClientRect.Width : child.width;
							int ch = child.ClientRect.Height > 0 ? child.ClientRect.Height : child.height;
							Rectangle childLocal = new Rectangle (
								Math.Max (0, inter.X - child.x - child.ClientRect.X),
								Math.Max (0, inter.Y - child.y - child.ClientRect.Y),
								Math.Min (cw, inter.Width),
								Math.Min (ch, inter.Height));
							InvalidateSubtree (child, childLocal);
						}
					}
				}
			} else {
				paintClipLocal = hwnd.nc_invalid;
				if (paintClipLocal.IsEmpty) {
					paintClipLocal = new Rectangle (0, 0, Math.Max (1, hwnd.width), Math.Max (1, hwnd.height));
				}
				hwnd.nc_expose_pending = false;
				hwnd.ClearNcInvalidArea ();
			}

			if (topInfo != null && topInfo.NativeWindow != IntPtr.Zero) {
				Rectangle visClip = GetClipRectInTopLevel (hwnd, client);
				if (!visClip.IsEmpty) {
					int bw, bh, stride;
					IntPtr bufPtr = mwf_qz_window_get_buffer (topInfo.NativeWindow, out bw, out bh, out stride);
					if (bufPtr != IntPtr.Zero && bw > 0 && bh > 0) {
						shmBmp = new Bitmap (bw, bh, stride, PixelFormat.Format32bppPArgb, bufPtr);
						g = Graphics.FromImage (shmBmp);

						float sx = (topInfo.Hwnd != null && topInfo.Hwnd.width > 0) ? (float) bw / topInfo.Hwnd.width : 1.0f;
						float sy = (topInfo.Hwnd != null && topInfo.Hwnd.height > 0) ? (float) bh / topInfo.Hwnd.height : 1.0f;

						Point off = GetOffsetInTopLevel (hwnd, client);
						Rectangle invTop = new Rectangle (off.X + paintClipLocal.X, off.Y + paintClipLocal.Y,
						                                  paintClipLocal.Width, paintClipLocal.Height);
						Rectangle finalClip = Rectangle.Intersect (visClip, invTop);
						if (finalClip.IsEmpty) finalClip = visClip;

						if (sx != 1.0f || sy != 1.0f) {
							g.ScaleTransform (sx, sy);
							g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
							g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
						}
						g.SetClip (finalClip);
						g.TranslateTransform (off.X, off.Y);
						if (client && hwnd.user_clip != null) {
							g.IntersectClip (hwnd.user_clip);
						}
						topDamage = finalClip;
					}
				}
			}

			if (g == null) {
				shmBmp = new Bitmap (1, 1, PixelFormat.Format32bppPArgb);
				g = Graphics.FromImage (shmBmp);
			}

			if (paint_stack == null) paint_stack = new Stack<ActivePaintContext> ();
			paint_stack.Push (new ActivePaintContext {
				ShmBitmap = shmBmp,
				TopInfo = topInfo,
				TopDamageRect = topDamage,
			});

			return new PaintEventArgs (g, paintClipLocal);
		}

		internal override void PaintEventEnd (ref Message msg, IntPtr handle, bool client, PaintEventArgs pevent)
		{
			if (pevent != null) {
				if (client && caret_visible && caret_on && caret_hwnd == handle && caret_w > 0 && caret_h > 0 && pevent.Graphics != null) {
					Control c = Control.FromHandle (handle);
					Color caretColor = c != null ? c.ForeColor : SystemColors.WindowText;
					using (SolidBrush br = new SolidBrush (caretColor)) {
						pevent.Graphics.FillRectangle (br, caret_x, caret_y, Math.Max (1, caret_w), caret_h);
					}
				}
				if (pevent.Graphics != null) {
					pevent.Graphics.Dispose ();
					pevent.SetGraphics (null);
				}
				pevent.Dispose ();
			}

			if (paint_stack != null && paint_stack.Count > 0) {
				ActivePaintContext ctx = paint_stack.Pop ();
				if (ctx.ShmBitmap != null) ctx.ShmBitmap.Dispose ();
				if (ctx.TopInfo != null && !ctx.TopDamageRect.IsEmpty) {
					if (!ctx.TopInfo.NeedsPresent) {
						ctx.TopInfo.PendingDamage = ctx.TopDamageRect;
					} else {
						ctx.TopInfo.PendingDamage = Rectangle.Union (ctx.TopInfo.PendingDamage, ctx.TopDamageRect);
					}
					ctx.TopInfo.NeedsPresent = true;
				}
			}
		}

		private void FlushPresents ()
		{
			foreach (QzWindowInfo info in toplevels.Values) {
				if (info.NeedsPresent && info.NativeWindow != IntPtr.Zero && info.Hwnd != null && info.Hwnd.visible) {
					Rectangle d = info.PendingDamage;
					info.NeedsPresent = false;
					info.PendingDamage = Rectangle.Empty;
					mwf_qz_window_present (info.NativeWindow, d.X, d.Y, d.Width, d.Height);
				}
			}
		}
		#endregion

		#region Hit Testing & Input Dispatch
		private Hwnd HitTestControl (Hwnd root, int topX, int topY, out int localX, out int localY)
		{
			Point rootClient = root.ClientRect.Location;
			int relX = topX - rootClient.X;
			int relY = topY - rootClient.Y;

			// Walk children in reverse order (last = topmost in Z-order)
			if (root.children != null) {
				for (int i = root.children.Count - 1; i >= 0; i--) {
					Hwnd child = root.children [i] as Hwnd;
					if (child == null || !child.visible || child.zombie) continue;
					if (relX >= child.x && relX < child.x + child.width &&
					    relY >= child.y && relY < child.y + child.height) {
						return HitTestControl (child, relX - child.x, relY - child.y, out localX, out localY);
					}
				}
			}

			localX = relX;
			localY = relY;
			return root;
		}

		private static IntPtr MakeLParam (int x, int y)
		{
			return new IntPtr ((y << 16) | (x & 0xFFFF));
		}

		private IntPtr GetMouseWParam ()
		{
			int w = 0;
			if ((mouse_buttons & MouseButtons.Left) != 0) w |= (int) MsgButtons.MK_LBUTTON;
			if ((mouse_buttons & MouseButtons.Right) != 0) w |= (int) MsgButtons.MK_RBUTTON;
			if ((mouse_buttons & MouseButtons.Middle) != 0) w |= (int) MsgButtons.MK_MBUTTON;
			if ((mouse_buttons & MouseButtons.XButton1) != 0) w |= (int) MsgButtons.MK_XBUTTON1;
			if ((mouse_buttons & MouseButtons.XButton2) != 0) w |= (int) MsgButtons.MK_XBUTTON2;
			if ((modifier_keys & Keys.Shift) != 0) w |= (int) MsgButtons.MK_SHIFT;
			if ((modifier_keys & Keys.Control) != 0) w |= (int) MsgButtons.MK_CONTROL;
			return new IntPtr (w);
		}

		private void UpdateMouseEnterLeave (IntPtr targetHandle, int localX, int localY)
		{
			if (last_mouse_hwnd == targetHandle) return;
			if (last_mouse_hwnd != IntPtr.Zero) {
				Hwnd oldH = Hwnd.ObjectFromHandle (last_mouse_hwnd);
				if (oldH != null && !oldH.zombie) {
					PostMessage (last_mouse_hwnd, Msg.WM_MOUSELEAVE, IntPtr.Zero, IntPtr.Zero);
				}
			}
			last_mouse_hwnd = targetHandle;
			if (targetHandle != IntPtr.Zero) {
				PostMessage (targetHandle, Msg.WM_MOUSE_ENTER, IntPtr.Zero, MakeLParam (localX, localY));
			}
		}

		private void ResolvePointerTarget (Hwnd topHwnd, int topX, int topY, out IntPtr targetHandle, out int localX, out int localY)
		{
			if (grab_hwnd != IntPtr.Zero) {
				Hwnd gh = Hwnd.ObjectFromHandle (grab_hwnd);
				if (gh != null && !gh.zombie) {
					Point off = GetOffsetInTopLevel (gh, true);
					Hwnd gTop = GetTopLevelHwnd (gh);
					if (gTop == topHwnd) {
						targetHandle = grab_hwnd;
						localX = topX - off.X;
						localY = topY - off.Y;
						return;
					} else {
						targetHandle = grab_hwnd;
						localX = topX + topHwnd.x - (gTop.x + off.X);
						localY = topY + topHwnd.y - (gTop.y + off.Y);
						return;
					}
				}
			}
			Hwnd hit = HitTestControl (topHwnd, topX, topY, out localX, out localY);
			targetHandle = hit != null ? hit.Handle : topHwnd.Handle;
		}

		private void UpdateCursorForHwnd (IntPtr handle)
		{
			if (!cursor_visible) {
				mwf_qz_set_cursor (-1);
				return;
			}
			IntPtr cur = override_cursor;
			if (cur == IntPtr.Zero) {
				Hwnd h = Hwnd.ObjectFromHandle (handle);
				while (h != null && cur == IntPtr.Zero) {
					cur = h.cursor;
					h = h.parent;
				}
			}
			int shape = 0;
			if (cur != IntPtr.Zero) {
				cursor_shapes.TryGetValue (cur, out shape);
			}
			mwf_qz_set_cursor (shape);
		}

		private void DrainPendingMenuClicks ()
		{
			while (pending_menu_clicks.Count > 0) {
				ToolStripItem clicked = pending_menu_clicks.Dequeue ();
				if (clicked != null && clicked.Enabled) {
					try {
						clicked.PerformClick ();
					} catch {
					}
				}
			}
		}

		private void ProcessQuartzEvents (int timeoutMs)
		{
			MwfQzEvent [] local_buf = new MwfQzEvent [256];
			int count = mwf_qz_poll_events (timeoutMs, local_buf, local_buf.Length);
			for (int i = 0; i < count; i++) {
				MwfQzEvent ev = local_buf [i];
				IntPtr topHandle = new IntPtr ((long) ev.hwnd_id);
				Hwnd topHwnd = Hwnd.ObjectFromHandle (topHandle);
				QzWindowInfo topInfo = null;
				if (topHwnd != null) toplevels.TryGetValue (topHandle, out topInfo);

				switch (ev.type) {
					case MWF_QZ_EVENT_CONFIGURE: {
						if (topHwnd == null || topInfo == null) break;
						bool activated = (ev.state & MWF_QZ_STATE_ACTIVATED) != 0;
						bool maximized = (ev.state & MWF_QZ_STATE_MAXIMIZED) != 0;
						topInfo.WindowState = maximized ? FormWindowState.Maximized : FormWindowState.Normal;

						int newW = Math.Max (1, ev.x);
						int newH = Math.Max (1, ev.y);
						if (topInfo.IsPopup && topInfo.PopupParent != null && topInfo.PopupParent.Hwnd != null) {
							topHwnd.x = topInfo.PopupParent.Hwnd.x + ev.axis_v;
							topHwnd.y = topInfo.PopupParent.Hwnd.y + ev.axis_h;
						}
						if (newW != topHwnd.width || newH != topHwnd.height) {
							topHwnd.width = newW;
							topHwnd.height = newH;
							PerformNCCalc (topHwnd);
							SyncControlGeometryRecursive (topHwnd);

							SendMessage (topHandle, Msg.WM_WINDOWPOSCHANGED, IntPtr.Zero, IntPtr.Zero);
						}

						if (activated && active_window != topHandle && !topInfo.IsPopup) {
							Activate (topHandle);
						}

						if (topHwnd.visible) {
							InvalidateSubtree (topHwnd, new Rectangle (0, 0, topHwnd.width, topHwnd.height));
							topInfo.NeedsPresent = true;
						}
						break;
					}

					case MWF_QZ_EVENT_CLOSE: {
						if (topHwnd != null) {
							PostMessage (topHandle, Msg.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
						}
						break;
					}

					case MWF_QZ_EVENT_POPUP_DONE: {
						if (topHwnd != null) {
							Control pctrl = Control.FromHandle (topHandle);
							ToolStripDropDown pdd = pctrl as ToolStripDropDown;
							if (pdd != null && pdd.Visible) {
								pdd.Close (ToolStripDropDownCloseReason.AppClicked);
							} else {
								PostMessage (topHandle, Msg.WM_CANCELMODE, IntPtr.Zero, IntPtr.Zero);
								SetVisible (topHandle, false, false);
							}
						}
						break;
					}

					case MWF_QZ_EVENT_SCALE: {
						if (topHwnd != null && topInfo != null && topHwnd.visible) {
							InvalidateSubtree (topHwnd, new Rectangle (0, 0, topHwnd.width, topHwnd.height));
							topInfo.NeedsPresent = true;
						}
						break;
					}

					case MWF_QZ_EVENT_FOCUS_IN: {
						if (topHwnd != null && topInfo != null && !topInfo.IsPopup) {
							Activate (topHandle);
							SyncGlobalMenuBarForHwnd (topHandle);
							if (focus_window == IntPtr.Zero || GetTopLevelHwnd (Hwnd.ObjectFromHandle (focus_window)) != topHwnd) {
								SetFocus (topHandle);
							}
						}
						break;
					}

					case MWF_QZ_EVENT_FOCUS_OUT: {
						if (topHwnd != null && active_window == topHandle) {
							active_window = IntPtr.Zero;
							SendMessage (topHandle, Msg.WM_ACTIVATE, (IntPtr) WindowActiveFlags.WA_INACTIVE, IntPtr.Zero);
						}
						break;
					}

					case MWF_QZ_EVENT_MENU_CLICK: {
						ToolStripItem clicked;
						if (menu_items_by_id.TryGetValue (ev.code, out clicked) && clicked != null && clicked.Enabled) {
							pending_menu_clicks.Enqueue (clicked);
						}
						break;
					}

					case MWF_QZ_EVENT_POINTER_ENTER:
					case MWF_QZ_EVENT_POINTER_MOTION: {
						if (topHwnd == null) break;
						pointer_toplevel_hwnd = topHandle;
						mouse_position = new Point (topHwnd.x + ev.x, topHwnd.y + ev.y);
						IntPtr target;
						int lx, ly;
						ResolvePointerTarget (topHwnd, ev.x, ev.y, out target, out lx, out ly);
						UpdateMouseEnterLeave (target, lx, ly);
						UpdateCursorForHwnd (target);
						PostMessage (target, Msg.WM_MOUSEMOVE, GetMouseWParam (), MakeLParam (lx, ly));
						break;
					}

					case MWF_QZ_EVENT_POINTER_LEAVE: {
						if (pointer_toplevel_hwnd == topHandle) pointer_toplevel_hwnd = IntPtr.Zero;
						UpdateMouseEnterLeave (IntPtr.Zero, 0, 0);
						break;
					}

					case MWF_QZ_EVENT_POINTER_BUTTON: {
						if (topHwnd == null) break;
						pointer_toplevel_hwnd = topHandle;
						mouse_position = new Point (topHwnd.x + ev.x, topHwnd.y + ev.y);
						bool pressed = ev.state != 0;
						IntPtr target;
						int lx, ly;
						ResolvePointerTarget (topHwnd, ev.x, ev.y, out target, out lx, out ly);

						Msg msg = Msg.WM_NULL;
						int extraWParam = 0;
						// mwf_quartz.h: 1=left, 2=right, 3=middle, 4=x1, 5=x2
						if (ev.code == 1) {
							if (pressed) mouse_buttons |= MouseButtons.Left; else mouse_buttons &= ~MouseButtons.Left;
							msg = pressed ? Msg.WM_LBUTTONDOWN : Msg.WM_LBUTTONUP;
						} else if (ev.code == 2) {
							if (pressed) mouse_buttons |= MouseButtons.Right; else mouse_buttons &= ~MouseButtons.Right;
							msg = pressed ? Msg.WM_RBUTTONDOWN : Msg.WM_RBUTTONUP;
						} else if (ev.code == 3) {
							if (pressed) mouse_buttons |= MouseButtons.Middle; else mouse_buttons &= ~MouseButtons.Middle;
							msg = pressed ? Msg.WM_MBUTTONDOWN : Msg.WM_MBUTTONUP;
						} else if (ev.code == 4 || ev.code == 5) {
							MouseButtons xb = ev.code == 4 ? MouseButtons.XButton1 : MouseButtons.XButton2;
							if (pressed) mouse_buttons |= xb; else mouse_buttons &= ~xb;
							msg = pressed ? (Msg) 0x020B : (Msg) 0x020C; // WM_XBUTTONDOWN / WM_XBUTTONUP
							extraWParam = (ev.code == 4 ? 1 : 2) << 16;
						}

						if (msg != Msg.WM_NULL) {
							if (pressed) {
								if (target == last_click_hwnd && ev.code == last_click_button &&
								    (ev.time_ms - last_click_time) <= (uint) DoubleClickTime &&
								    Math.Abs (ev.x - last_click_x) <= DoubleClickSize.Width &&
								    Math.Abs (ev.y - last_click_y) <= DoubleClickSize.Height) {
									if (msg == Msg.WM_LBUTTONDOWN) msg = Msg.WM_LBUTTONDBLCLK;
									else if (msg == Msg.WM_RBUTTONDOWN) msg = Msg.WM_RBUTTONDBLCLK;
									else if (msg == Msg.WM_MBUTTONDOWN) msg = Msg.WM_MBUTTONDBLCLK;
									last_click_time = 0;
								} else {
									last_click_time = ev.time_ms;
									last_click_x = ev.x;
									last_click_y = ev.y;
									last_click_button = ev.code;
									last_click_hwnd = target;
								}
							}

							IntPtr wp = new IntPtr (GetMouseWParam ().ToInt32 () | extraWParam);
							PostMessage (target, msg, wp, MakeLParam (lx, ly));
						}
						break;
					}

					case MWF_QZ_EVENT_POINTER_AXIS: {
						if (topHwnd == null) break;
						IntPtr target;
						int lx, ly;
						ResolvePointerTarget (topHwnd, ev.x, ev.y, out target, out lx, out ly);
						if (ev.axis_v != 0) {
							int wp = (ev.axis_v << 16) | (GetMouseWParam ().ToInt32 () & 0xFFFF);
							PostMessage (target, Msg.WM_MOUSEWHEEL, new IntPtr (wp), MakeLParam (topHwnd.x + ev.x, topHwnd.y + ev.y));
						}
						break;
					}

					case MWF_QZ_EVENT_KEY: {
						bool pressed = (ev.state & 1) != 0;
						int mods = ev.state >> 8;
						Keys mk = Keys.None;
						if ((mods & MWF_QZ_MOD_SHIFT) != 0) mk |= Keys.Shift;
						if ((mods & MWF_QZ_MOD_CTRL) != 0) mk |= Keys.Control;
						if ((mods & MWF_QZ_MOD_ALT) != 0) mk |= Keys.Alt;
						modifier_keys = mk;
						caps_lock = (mods & MWF_QZ_MOD_CAPS) != 0;
						num_lock = (mods & MWF_QZ_MOD_NUM) != 0;

						IntPtr target = focus_window != IntPtr.Zero ? focus_window : topHandle;
						if (target == IntPtr.Zero) break;

						int vk = MacKeyCodeToVirtualKey (ev.code);
						bool isAlt = (mods & MWF_QZ_MOD_ALT) != 0 && (mods & MWF_QZ_MOD_CTRL) == 0;
						Msg kmsg = pressed
							? (isAlt ? Msg.WM_SYSKEYDOWN : Msg.WM_KEYDOWN)
							: (isAlt ? Msg.WM_SYSKEYUP : Msg.WM_KEYUP);

						IntPtr lparam = new IntPtr (1 | (((int) ev.code & 0xFF) << 16) | (pressed ? 0 : (1 << 30) | (1 << 31)));
						PostMessage (target, kmsg, new IntPtr (vk), lparam);

						if (pressed && ev.utf32 > 0 && ev.utf32 <= 0xFFFF) {
							Msg cmsg = isAlt ? Msg.WM_SYSCHAR : Msg.WM_CHAR;
							PostMessage (target, cmsg, new IntPtr ((int) ev.utf32), lparam);
						}
						break;
					}
				}
			}
		}

		private static int MacKeyCodeToVirtualKey (uint kc)
		{
			switch (kc) {
				case 0x00: return 'A';
				case 0x01: return 'S';
				case 0x02: return 'D';
				case 0x03: return 'F';
				case 0x04: return 'H';
				case 0x05: return 'G';
				case 0x06: return 'Z';
				case 0x07: return 'X';
				case 0x08: return 'C';
				case 0x09: return 'V';
				case 0x0B: return 'B';
				case 0x0C: return 'Q';
				case 0x0D: return 'W';
				case 0x0E: return 'E';
				case 0x0F: return 'R';
				case 0x10: return 'Y';
				case 0x11: return 'T';
				case 0x12: return '1';
				case 0x13: return '2';
				case 0x14: return '3';
				case 0x15: return '4';
				case 0x16: return '6';
				case 0x17: return '5';
				case 0x18: return (int) VirtualKeys.VK_OEM_PLUS;
				case 0x19: return '9';
				case 0x1A: return '7';
				case 0x1B: return (int) VirtualKeys.VK_OEM_MINUS;
				case 0x1C: return '8';
				case 0x1D: return '0';
				case 0x1E: return (int) VirtualKeys.VK_OEM_6;
				case 0x1F: return 'O';
				case 0x20: return 'U';
				case 0x21: return (int) VirtualKeys.VK_OEM_4;
				case 0x22: return 'I';
				case 0x23: return 'P';
				case 0x24: return (int) VirtualKeys.VK_RETURN;
				case 0x25: return 'L';
				case 0x26: return 'J';
				case 0x27: return (int) VirtualKeys.VK_OEM_7;
				case 0x28: return 'K';
				case 0x29: return (int) VirtualKeys.VK_OEM_1;
				case 0x2A: return (int) VirtualKeys.VK_OEM_5;
				case 0x2B: return (int) VirtualKeys.VK_OEM_COMMA;
				case 0x2C: return (int) VirtualKeys.VK_OEM_2;
				case 0x2D: return 'N';
				case 0x2E: return 'M';
				case 0x2F: return (int) VirtualKeys.VK_OEM_PERIOD;
				case 0x30: return (int) VirtualKeys.VK_TAB;
				case 0x31: return (int) VirtualKeys.VK_SPACE;
				case 0x32: return (int) VirtualKeys.VK_OEM_3;
				case 0x33: return (int) VirtualKeys.VK_BACK;
				case 0x35: return (int) VirtualKeys.VK_ESCAPE;
				case 0x36: return (int) VirtualKeys.VK_RWIN;
				case 0x37: return (int) VirtualKeys.VK_LWIN;
				case 0x38: return (int) VirtualKeys.VK_SHIFT;
				case 0x39: return (int) VirtualKeys.VK_CAPITAL;
				case 0x3A: return (int) VirtualKeys.VK_MENU;
				case 0x3B: return (int) VirtualKeys.VK_CONTROL;
				case 0x3C: return (int) VirtualKeys.VK_SHIFT;
				case 0x3D: return (int) VirtualKeys.VK_MENU;
				case 0x3E: return (int) VirtualKeys.VK_CONTROL;
				case 0x41: return (int) VirtualKeys.VK_DECIMAL;
				case 0x43: return (int) VirtualKeys.VK_MULTIPLY;
				case 0x45: return (int) VirtualKeys.VK_ADD;
				case 0x47: return (int) VirtualKeys.VK_NUMLOCK;
				case 0x4B: return (int) VirtualKeys.VK_DIVIDE;
				case 0x4C: return (int) VirtualKeys.VK_RETURN;
				case 0x4E: return (int) VirtualKeys.VK_SUBTRACT;
				case 0x52: return (int) VirtualKeys.VK_NUMPAD0;
				case 0x53: return (int) VirtualKeys.VK_NUMPAD1;
				case 0x54: return (int) VirtualKeys.VK_NUMPAD2;
				case 0x55: return (int) VirtualKeys.VK_NUMPAD3;
				case 0x56: return (int) VirtualKeys.VK_NUMPAD4;
				case 0x57: return (int) VirtualKeys.VK_NUMPAD5;
				case 0x58: return (int) VirtualKeys.VK_NUMPAD6;
				case 0x59: return (int) VirtualKeys.VK_NUMPAD7;
				case 0x5B: return (int) VirtualKeys.VK_NUMPAD8;
				case 0x5C: return (int) VirtualKeys.VK_NUMPAD9;
				case 0x60: return (int) VirtualKeys.VK_F5;
				case 0x61: return (int) VirtualKeys.VK_F6;
				case 0x62: return (int) VirtualKeys.VK_F7;
				case 0x63: return (int) VirtualKeys.VK_F3;
				case 0x64: return (int) VirtualKeys.VK_F8;
				case 0x65: return (int) VirtualKeys.VK_F9;
				case 0x67: return (int) VirtualKeys.VK_F11;
				case 0x6D: return (int) VirtualKeys.VK_F10;
				case 0x6E: return (int) VirtualKeys.VK_APPS;
				case 0x6F: return (int) VirtualKeys.VK_F12;
				case 0x72: return (int) VirtualKeys.VK_INSERT;
				case 0x73: return (int) VirtualKeys.VK_HOME;
				case 0x74: return (int) VirtualKeys.VK_PRIOR;
				case 0x75: return (int) VirtualKeys.VK_DELETE;
				case 0x76: return (int) VirtualKeys.VK_F4;
				case 0x77: return (int) VirtualKeys.VK_END;
				case 0x78: return (int) VirtualKeys.VK_F2;
				case 0x79: return (int) VirtualKeys.VK_NEXT;
				case 0x7A: return (int) VirtualKeys.VK_F1;
				case 0x7B: return (int) VirtualKeys.VK_LEFT;
				case 0x7C: return (int) VirtualKeys.VK_RIGHT;
				case 0x7D: return (int) VirtualKeys.VK_DOWN;
				case 0x7E: return (int) VirtualKeys.VK_UP;
				default: return 0;
			}
		}
		#endregion

		#region Message Loop & Timers
		private void CheckTimers (DateTime now)
		{
			Timer [] snapshot;
			lock (timer_lock) {
				if (timer_list.Count == 0) return;
				snapshot = timer_list.ToArray ();
			}
			for (int i = 0; i < snapshot.Length; i++) {
				Timer t = snapshot [i];
				if (t.Enabled && t.Expires <= now) {
					t.FireTick ();
					t.Update (now);
				}
			}
		}

		private int NextTimerTimeoutMs ()
		{
			DateTime now = DateTime.UtcNow;
			int best = 50;
			lock (timer_lock) {
				for (int i = 0; i < timer_list.Count; i++) {
					Timer t = timer_list [i];
					if (!t.Enabled) continue;
					double ms = (t.Expires - now).TotalMilliseconds;
					if (ms <= 0) return 0;
					if (ms < best) best = (int) ms;
				}
			}
			return best;
		}

		private bool TryDequeueMessage (out MSG msg, bool remove)
		{
			while (true) {
				object item;
				lock (queue_lock) {
					if (message_queue.Count == 0) {
						msg = default (MSG);
						return false;
					}
					item = remove ? message_queue.Dequeue () : message_queue.Peek ();
				}
				if (item is GCHandle) {
					if (!remove) {
						lock (queue_lock) {
							if (message_queue.Count > 0 && message_queue.Peek () is GCHandle)
								message_queue.Dequeue ();
						}
					}
					XplatUIDriverSupport.ExecuteClientMessage ((GCHandle) item);
					continue;
				}
				msg = (MSG) item;
				if (msg.hwnd != IntPtr.Zero) {
					Hwnd h = Hwnd.ObjectFromHandle (msg.hwnd);
					if (h == null || h.zombie) {
						if (!remove) {
							lock (queue_lock) {
								if (message_queue.Count > 0) message_queue.Dequeue ();
							}
						}
						continue;
					}
				}
				return true;
			}
		}

		internal override object StartLoop (Thread thread)
		{
			quit_posted = false;
			return new object ();
		}

		internal override void EndLoop (Thread thread)
		{
		}

		internal override void PostQuitMessage (int exitCode)
		{
			quit_posted = true;
			PostMessage (IntPtr.Zero, Msg.WM_QUIT, new IntPtr (exitCode), IntPtr.Zero);
		}

		internal override bool PostMessage (IntPtr hwnd, Msg message, IntPtr wParam, IntPtr lParam)
		{
			MSG m = new MSG ();
			m.hwnd = hwnd;
			m.message = message;
			m.wParam = wParam;
			m.lParam = lParam;
			lock (queue_lock) {
				message_queue.Enqueue (m);
			}
			if (initialized) mwf_qz_wakeup ();
			return true;
		}

		internal override IntPtr SendMessage (IntPtr hwnd, Msg message, IntPtr wParam, IntPtr lParam)
		{
			return NativeWindow.WndProc (hwnd, message, wParam, lParam);
		}

		internal override void SendAsyncMethod (AsyncMethodData method)
		{
			GCHandle handle = GCHandle.Alloc (method);
			lock (queue_lock) {
				message_queue.Enqueue (handle);
			}
			if (initialized) mwf_qz_wakeup ();
		}

		private long last_poll_ticks;

		internal override bool PeekMessage (object queue_id, ref MSG msg, IntPtr hWnd, int wFilterMin, int wFilterMax, uint flags)
		{
			bool remove = (flags & (uint) PeekMessageFlags.PM_REMOVE) != 0;
			if (TryDequeueMessage (out msg, remove)) {
				return true;
			}
			if (TryGetNextPaintMessage (out msg)) {
				return true;
			}
			ProcessQuartzEvents (0);
			CheckTimers (DateTime.UtcNow);
			if (TryDequeueMessage (out msg, remove)) {
				return true;
			}
			if (TryGetNextPaintMessage (out msg)) {
				return true;
			}
			FlushPresents ();
			return false;
		}

		internal override bool GetMessage (object queue_id, ref MSG msg, IntPtr hWnd, int wFilterMin, int wFilterMax)
		{
			while (true) {
				if (TryDequeueMessage (out msg, true)) {
					if (msg.message == Msg.WM_QUIT) return false;
					return true;
				}

				if (TryGetNextPaintMessage (out msg)) {
					return true;
				}

				long nowTicks = DateTime.UtcNow.Ticks;
				if (nowTicks - last_poll_ticks >= TimeSpan.TicksPerMillisecond) {
					last_poll_ticks = nowTicks;
					ProcessQuartzEvents (0);
					DrainPendingMenuClicks ();
					CheckTimers (DateTime.UtcNow);
				}

				if (TryDequeueMessage (out msg, true)) {
					if (msg.message == Msg.WM_QUIT) return false;
					return true;
				}

				if (TryGetNextPaintMessage (out msg)) {
					return true;
				}

				FlushPresents ();

				if (Idle != null) {
					Idle (this, EventArgs.Empty);
				}

				if (TryDequeueMessage (out msg, true)) {
					if (msg.message == Msg.WM_QUIT) return false;
					return true;
				}

				if (TryGetNextPaintMessage (out msg)) {
					return true;
				}

				FlushPresents ();

				if (quit_posted) {
					msg.message = Msg.WM_QUIT;
					return false;
				}

				int timeout = NextTimerTimeoutMs ();
				last_poll_ticks = DateTime.UtcNow.Ticks;
				ProcessQuartzEvents (timeout);
				DrainPendingMenuClicks ();
				CheckTimers (DateTime.UtcNow);
			}
		}

		internal override bool TranslateMessage (ref MSG msg)
		{
			return false;
		}

		internal override IntPtr DispatchMessage (ref MSG msg)
		{
			IntPtr ret = NativeWindow.WndProc (msg.hwnd, msg.message, msg.wParam, msg.lParam);
			if (msg.message == Msg.WM_PAINT || msg.message == Msg.WM_NCPAINT) {
				Hwnd h = Hwnd.ObjectFromHandle (msg.hwnd);
				if (h != null) {
					if (msg.message == Msg.WM_PAINT) h.expose_pending = false;
					else h.nc_expose_pending = false;
				}
				// Present immediately once the toplevel has no more pending dirty children
				QzWindowInfo topInfo = GetTopLevelInfo (h);
				if (topInfo != null && topInfo.NeedsPresent) {
					IntPtr dummyH;
					Msg dummyM;
					if (!FindNextPaintInSubtree (topInfo.Hwnd, out dummyH, out dummyM)) {
						FlushPresents ();
					}
				}
			}
			return ret;
		}

		internal override void DoEvents ()
		{
			bool prev = in_doevents;
			in_doevents = true;
			try {
				MSG msg = new MSG ();
				int limit = 256;
				while (limit-- > 0 && PeekMessage (null, ref msg, IntPtr.Zero, 0, 0, (uint) PeekMessageFlags.PM_REMOVE)) {
					if (msg.message == Msg.WM_QUIT) {
						PostQuitMessage (msg.wParam.ToInt32 ());
						break;
					}
					Message m = Message.Create (msg.hwnd, (int) msg.message, msg.wParam, msg.lParam);
					if (Application.FilterMessage (ref m)) {
						continue;
					}

					// Mirror Application.RunLoop keyboard/click handling for open ToolStripDropDown menus
					if (Application.KeyboardCapture != null) {
						if (msg.message == Msg.WM_KEYDOWN || msg.message == Msg.WM_SYSKEYDOWN ||
						    msg.message == Msg.WM_KEYUP || msg.message == Msg.WM_SYSKEYUP ||
						    msg.message == Msg.WM_CHAR || msg.message == Msg.WM_SYSCHAR) {
							m.HWnd = Application.KeyboardCapture.Handle;
							if (Application.KeyboardCapture.PreProcessControlMessageInternal (ref m) == PreProcessControlState.MessageProcessed) {
								continue;
							}
						} else if (msg.message == Msg.WM_LBUTTONDOWN || msg.message == Msg.WM_RBUTTONDOWN || msg.message == Msg.WM_MBUTTONDOWN) {
							Control c2 = Control.FromHandle (msg.hwnd);
							if (c2 == null) {
								ToolStripManager.FireAppClicked ();
							} else if (!Control.IsChild (Application.KeyboardCapture.Handle, msg.hwnd)) {
								Point c2_point = c2.PointToScreen (new Point (
									(int) (short) (m.LParam.ToInt32 () & 0xffff),
									(int) (short) (m.LParam.ToInt32 () >> 16)));
								while (Application.KeyboardCapture != null &&
								       !Application.KeyboardCapture.ClientRectangle.Contains (Application.KeyboardCapture.PointToClient (c2_point))) {
									Application.KeyboardCapture.Dismiss ();
								}
							}
						}
					}

					TranslateMessage (ref msg);
					DispatchMessage (ref msg);
				}
				FlushPresents ();
				DrainPendingMenuClicks ();
			} finally {
				in_doevents = prev;
			}
		}

		internal override void RaiseIdle (EventArgs e)
		{
			if (Idle != null) Idle (this, e);
		}

		internal override void SetTimer (Timer timer)
		{
			lock (timer_lock) {
				if (!timer_list.Contains (timer)) timer_list.Add (timer);
			}
			if (initialized) mwf_qz_wakeup ();
		}

		internal override void KillTimer (Timer timer)
		{
			lock (timer_lock) {
				timer_list.Remove (timer);
			}
		}

		internal override void HandleException (Exception e)
		{
			Console.Error.WriteLine (e);
		}

		internal override IntPtr DefWndProc (ref Message msg)
		{
			Hwnd hwnd = Hwnd.ObjectFromHandle (msg.HWnd);
			switch ((Msg) msg.Msg) {
				case Msg.WM_PAINT:
					if (hwnd != null) hwnd.expose_pending = false;
					return IntPtr.Zero;
				case Msg.WM_NCPAINT:
					if (hwnd != null) hwnd.nc_expose_pending = false;
					return IntPtr.Zero;
				case Msg.WM_NCCALCSIZE:
					if (hwnd != null && msg.WParam == (IntPtr) 1 && !toplevels.ContainsKey (hwnd.Handle)) {
						XplatUIWin32.NCCALCSIZE_PARAMS ncp = (XplatUIWin32.NCCALCSIZE_PARAMS) Marshal.PtrToStructure (msg.LParam, typeof (XplatUIWin32.NCCALCSIZE_PARAMS));
						Control ctrl = Control.FromHandle (hwnd.Handle);
						if (ctrl != null) {
							Hwnd.Borders rect = Hwnd.GetBorders (ctrl.GetCreateParams (), null);
							ncp.rgrc1.top += rect.top;
							ncp.rgrc1.bottom -= rect.bottom;
							ncp.rgrc1.left += rect.left;
							ncp.rgrc1.right -= rect.right;
							Marshal.StructureToPtr (ncp, msg.LParam, true);
						}
					}
					return IntPtr.Zero;
				case Msg.WM_NCHITTEST:
					return (IntPtr) HitTest.HTCLIENT;
				case Msg.WM_SETCURSOR:
					if (hwnd != null) UpdateCursorForHwnd (hwnd.Handle);
					return (IntPtr) 1;
			}
			return IntPtr.Zero;
		}
		#endregion

		#region Focus, Capture, Coordinates, Cursors, Caret, Misc
		internal override IntPtr GetFocus () { return focus_window; }

		internal override void SetFocus (IntPtr hwnd)
		{
			if (focus_window == hwnd) return;
			IntPtr prev = focus_window;
			focus_window = hwnd;
			if (prev != IntPtr.Zero) {
				SendMessage (prev, Msg.WM_KILLFOCUS, hwnd, IntPtr.Zero);
			}
			if (hwnd != IntPtr.Zero) {
				SendMessage (hwnd, Msg.WM_SETFOCUS, prev, IntPtr.Zero);
			}
		}

		internal override IntPtr GetActive () { return active_window; }
		internal override IntPtr GetPreviousWindow (IntPtr hwnd) { return hwnd; }

		internal override void GrabWindow (IntPtr hwnd, IntPtr ConfineToHwnd)
		{
			grab_hwnd = hwnd;
			grab_confined = ConfineToHwnd != IntPtr.Zero;
			if (grab_confined) {
				Hwnd ch = Hwnd.ObjectFromHandle (ConfineToHwnd);
				if (ch != null) grab_area = new Rectangle (ch.x, ch.y, ch.width, ch.height);
			}
		}

		internal override void GrabInfo (out IntPtr hwnd, out bool GrabConfined, out Rectangle GrabArea)
		{
			hwnd = grab_hwnd;
			GrabConfined = grab_confined;
			GrabArea = grab_area;
		}

		internal override void UngrabWindow (IntPtr hwnd)
		{
			bool was = grab_hwnd != IntPtr.Zero;
			grab_hwnd = IntPtr.Zero;
			grab_confined = false;
			grab_area = Rectangle.Empty;
			if (was && hwnd != IntPtr.Zero) {
				SendMessage (hwnd, Msg.WM_CAPTURECHANGED, IntPtr.Zero, IntPtr.Zero);
			}
		}

		internal override void ScreenToClient (IntPtr hwnd, ref int x, ref int y)
		{
			Hwnd h = Hwnd.ObjectFromHandle (hwnd);
			if (h == null) return;
			Hwnd top = GetTopLevelHwnd (h);
			Point off = GetOffsetInTopLevel (h, true);
			x -= (top.x + off.X);
			y -= (top.y + off.Y);
		}

		internal override void ClientToScreen (IntPtr hwnd, ref int x, ref int y)
		{
			Hwnd h = Hwnd.ObjectFromHandle (hwnd);
			if (h == null) return;
			Hwnd top = GetTopLevelHwnd (h);
			Point off = GetOffsetInTopLevel (h, true);
			x += (top.x + off.X);
			y += (top.y + off.Y);
		}

		internal override void GetCursorPos (IntPtr hwnd, out int x, out int y)
		{
			x = mouse_position.X;
			y = mouse_position.Y;
			if (hwnd != IntPtr.Zero) {
				ScreenToClient (hwnd, ref x, ref y);
			}
		}

		internal override void SetCursorPos (IntPtr hwnd, int x, int y)
		{
			// Quartz does not allow arbitrary pointer warping; update logical tracking
			if (hwnd != IntPtr.Zero) ClientToScreen (hwnd, ref x, ref y);
			mouse_position = new Point (x, y);
		}

		internal override void SetCursor (IntPtr hwnd, IntPtr cursor)
		{
			Hwnd h = Hwnd.ObjectFromHandle (hwnd);
			if (h != null) h.cursor = cursor;
			if (last_mouse_hwnd == hwnd) UpdateCursorForHwnd (hwnd);
		}

		internal override void ShowCursor (bool show)
		{
			cursor_visible = show;
			if (initialized) mwf_qz_set_pointer_hidden (show ? 0 : 1);
		}

		internal override void OverrideCursor (IntPtr cursor)
		{
			override_cursor = cursor;
			if (last_mouse_hwnd != IntPtr.Zero) UpdateCursorForHwnd (last_mouse_hwnd);
		}

		internal override IntPtr DefineCursor (Bitmap bitmap, Bitmap mask, Color cursor_pixel, Color mask_pixel, int xHotSpot, int yHotSpot)
		{
			IntPtr id = new IntPtr (Interlocked.Increment (ref next_cursor_id));
			cursor_shapes [id] = 0;
			return id;
		}

		internal override IntPtr DefineStdCursor (StdCursor id)
		{
			IntPtr handle = new IntPtr (Interlocked.Increment (ref next_cursor_id));
			int shape = 0;
			switch (id) {
				case StdCursor.Cross: shape = 1; break;
				case StdCursor.IBeam: shape = 2; break;
				case StdCursor.WaitCursor: shape = 3; break;
				case StdCursor.Hand: shape = 4; break;
				case StdCursor.SizeNS:
				case StdCursor.HSplit: shape = 5; break;
				case StdCursor.SizeWE:
				case StdCursor.VSplit: shape = 6; break;
				case StdCursor.SizeNESW: shape = 7; break;
				case StdCursor.SizeNWSE: shape = 8; break;
				case StdCursor.SizeAll: shape = 9; break;
				case StdCursor.No: shape = 10; break;
				case StdCursor.AppStarting: shape = 11; break;
				case StdCursor.Help: shape = 12; break;
				default: shape = 0; break;
			}
			cursor_shapes [handle] = shape;
			return handle;
		}

		internal override Bitmap DefineStdCursorBitmap (StdCursor id)
		{
			return new Bitmap (16, 16, PixelFormat.Format32bppPArgb);
		}

		internal override void DestroyCursor (IntPtr cursor)
		{
			cursor_shapes.Remove (cursor);
		}

		internal override void GetCursorInfo (IntPtr cursor, out int width, out int height, out int hotspot_x, out int hotspot_y)
		{
			width = 24; height = 24; hotspot_x = 0; hotspot_y = 0;
		}

		internal override Region GetClipRegion (IntPtr hwnd)
		{
			Hwnd h = Hwnd.ObjectFromHandle (hwnd);
			return h != null ? h.user_clip : null;
		}

		internal override void SetClipRegion (IntPtr hwnd, Region region)
		{
			Hwnd h = Hwnd.ObjectFromHandle (hwnd);
			if (h != null) h.user_clip = region;
		}

		private void InvalidateCaretRect ()
		{
			if (caret_hwnd == IntPtr.Zero || caret_w <= 0 || caret_h <= 0) return;
			Hwnd h = Hwnd.ObjectFromHandle (caret_hwnd);
			if (h == null || h.zombie) return;
			Invalidate (caret_hwnd, new Rectangle (caret_x - 1, caret_y - 1, Math.Max (2, caret_w) + 2, caret_h + 2), false);
		}

		private void EnsureCaretTimer ()
		{
			if (caret_timer == null) {
				caret_timer = new Timer ();
				caret_timer.Interval = 530;
				caret_timer.Tick += delegate {
					if (caret_hwnd == IntPtr.Zero || !caret_visible) {
						caret_timer.Stop ();
						return;
					}
					caret_on = !caret_on;
					InvalidateCaretRect ();
				};
			}
		}

		internal override void CreateCaret (IntPtr hwnd, int width, int height)
		{
			if (caret_hwnd != IntPtr.Zero && caret_visible) {
				caret_visible = false;
				caret_on = false;
				InvalidateCaretRect ();
			}
			caret_hwnd = hwnd;
			caret_w = Math.Max (1, width);
			caret_h = Math.Max (1, height);
			caret_visible = false;
			caret_on = false;
			if (caret_timer != null) caret_timer.Stop ();
		}

		internal override void DestroyCaret (IntPtr hwnd)
		{
			if (caret_hwnd == hwnd) {
				bool wasVisible = caret_visible;
				caret_visible = false;
				caret_on = false;
				if (caret_timer != null) caret_timer.Stop ();
				if (wasVisible) InvalidateCaretRect ();
				caret_hwnd = IntPtr.Zero;
			}
		}

		internal override void SetCaretPos (IntPtr hwnd, int x, int y)
		{
			if (caret_hwnd == hwnd) {
				bool moved = caret_x != x || caret_y != y;
				if (caret_visible && moved) {
					bool prevOn = caret_on;
					caret_on = false;
					if (prevOn) InvalidateCaretRect ();
				}
				caret_x = x;
				caret_y = y;
				if (caret_visible) {
					caret_on = true;
					EnsureCaretTimer ();
					caret_timer.Stop ();
					caret_timer.Start ();
					InvalidateCaretRect ();
				}
			}
		}

		internal override void CaretVisible (IntPtr hwnd, bool visible)
		{
			if (caret_hwnd == hwnd) {
				if (caret_visible == visible) return;
				caret_visible = visible;
				if (visible) {
					caret_on = true;
					EnsureCaretTimer ();
					caret_timer.Stop ();
					caret_timer.Start ();
					InvalidateCaretRect ();
				} else {
					caret_on = false;
					if (caret_timer != null) caret_timer.Stop ();
					InvalidateCaretRect ();
				}
			}
		}

		internal override void ScrollWindow (IntPtr hwnd, Rectangle rectangle, int XAmount, int YAmount, bool with_children)
		{
			Invalidate (hwnd, rectangle, true);
		}

		internal override void ScrollWindow (IntPtr hwnd, int XAmount, int YAmount, bool with_children)
		{
			Hwnd h = Hwnd.ObjectFromHandle (hwnd);
			if (h != null) Invalidate (hwnd, new Rectangle (0, 0, h.width, h.height), true);
		}

		internal override bool GetFontMetrics (Graphics g, Font font, out int ascent, out int descent)
		{
			FontFamily ff = font.FontFamily;
			ascent = ff.GetCellAscent (font.Style);
			descent = ff.GetCellDescent (font.Style);
			return true;
		}

		internal override SizeF GetAutoScaleSize (Font font)
		{
			const string magic_string = "The quick brown fox jumped over the lazy dog.";
			const double magic_number = 44.549996948242189;
			float width;
			lock (measure_graphics) {
				width = (float) (measure_graphics.MeasureString (magic_string, font).Width / magic_number);
			}
			return new SizeF (width, font.Height);
		}

		internal override bool IsKeyLocked (VirtualKeys key)
		{
			if (key == VirtualKeys.VK_CAPITAL) return caps_lock;
			if (key == VirtualKeys.VK_NUMLOCK) return num_lock;
			return false;
		}

		internal override Point GetMenuOrigin (IntPtr hwnd)
		{
			Hwnd h = Hwnd.ObjectFromHandle (hwnd);
			return h != null ? h.MenuOrigin : Point.Empty;
		}

		internal override void MenuToScreen (IntPtr hwnd, ref int x, ref int y)
		{
			ClientToScreen (hwnd, ref x, ref y);
		}

		internal override void ScreenToMenu (IntPtr hwnd, ref int x, ref int y)
		{
			ScreenToClient (hwnd, ref x, ref y);
		}

		internal override void RequestNCRecalc (IntPtr hwnd)
		{
			Hwnd h = Hwnd.ObjectFromHandle (hwnd);
			if (h == null) return;
			PerformNCCalc (h);
			SyncControlGeometryRecursive (h);
			InvalidateNC (hwnd);
			Invalidate (hwnd, new Rectangle (0, 0, h.width, h.height), true);
		}

		internal override void ResetMouseHover (IntPtr hwnd) { }
		internal override void RequestAdditionalWM_NCMessages (IntPtr hwnd, bool hover, bool leave) { }
		internal override void AudibleAlert (AlertType alert) { }
		internal override bool SystrayAdd (IntPtr hwnd, string tip, Icon icon, out ToolTip tt) { tt = null; return false; }
		internal override bool SystrayChange (IntPtr hwnd, string tip, Icon icon, ref ToolTip tt) { return false; }
		internal override void SystrayRemove (IntPtr hwnd, ref ToolTip tt) { }
		internal override void SystrayBalloon (IntPtr hwnd, int timeout, string title, string text, ToolTipIcon icon) { }
		internal override void DrawReversibleLine (Point start, Point end, Color backColor) { }
		internal override void DrawReversibleRectangle (IntPtr handle, Rectangle rect, int line_width) { }
		internal override void FillReversibleRectangle (Rectangle rectangle, Color backColor) { }
		internal override void DrawReversibleFrame (Rectangle rectangle, Color backColor, FrameStyle style) { }
		internal override int SendInput (IntPtr hwnd, Queue keys) { return 0; }
		internal override void SetForegroundWindow (IntPtr handle) { Activate (handle); }
		#endregion

		#region Clipboard
		internal override IntPtr ClipboardOpen (bool primary_selection)
		{
			return new IntPtr (1);
		}

		internal override void ClipboardClose (IntPtr handle) { }

		internal override int ClipboardGetID (IntPtr handle, string format)
		{
			if (format == DataFormats.UnicodeText || format == DataFormats.Text || format == DataFormats.StringFormat)
				return 13; // CF_UNICODETEXT
			int id;
			if (!clipboard_formats.TryGetValue (format, out id)) {
				id = next_clipboard_format_id++;
				clipboard_formats [format] = id;
			}
			return id;
		}

		internal override void ClipboardStore (IntPtr handle, object obj, int id, XplatUI.ObjectToClipboard converter, bool copy)
		{
			if (obj == null) {
				clipboard_local.Clear ();
				return;
			}
			clipboard_local [id] = obj;
			if (obj is string s && initialized) {
				mwf_qz_clipboard_set_text (s);
			}
		}

		internal override int [] ClipboardAvailableFormats (IntPtr handle)
		{
			List<int> list = new List<int> (clipboard_local.Keys);
			if (!list.Contains (13)) list.Add (13);
			return list.ToArray ();
		}

		internal override object ClipboardRetrieve (IntPtr handle, int id, XplatUI.ClipboardToObject converter)
		{
			if (id == 13 || id == 1) {
				if (initialized) {
					byte [] buf = new byte [65536];
					int n = mwf_qz_clipboard_get_text (buf, buf.Length);
					if (n >= 0) return Encoding.UTF8.GetString (buf, 0, n);
				}
			}
			object obj;
			if (clipboard_local.TryGetValue (id, out obj)) return obj;
			return null;
		}
		#endregion
	}
}
