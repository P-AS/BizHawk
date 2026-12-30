#nullable enable

using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Windows.Forms;

using BizHawk.Client.Common;
using BizHawk.Common;

namespace BizHawk.Client.EmuHawk
{
	public class FormBase : Form
	{
		private const string PLACEHOLDER_TITLE = "(will take value from WindowTitle/WindowTitleStatic)";

		/// <summary>removes transparency from an image by combining it with a solid background</summary>
		public static Image FillImageBackground(Image img, Color c)
		{
			Bitmap result = new(width: img.Width, height: img.Height);
			using var g = Graphics.FromImage(result);
			g.Clear(c);
			g.DrawImage(img, x: 0, y: 0, width: img.Width, height: img.Height);
			return result;
		}

		public static bool IsDarkTheme => SystemColors.Window.GetBrightness() < 0.5f;

		/// <summary>
		/// Previously replaced <see cref="SystemColors.Control"/> with <see cref="Color.WhiteSmoke"/> under Mono's old beige theme.
		/// Now a no-op because the native Wayland/Unix WinForms driver uses built-in Wine Light and Dark themes directly.
		/// </summary>
		public static void FixBackColorOnControls(Control control)
		{
		}

		public static readonly ToolStripSystemRenderer GlobalToolStripRenderer = new();

		private string? _windowTitleStatic;

		public virtual bool BlocksInputWhenFocused
			=> true;

		public bool MenuIsOpen { get; private set; }

		public Config? Config { get; set; }

		[AllowNull]
		[DesignerSerializationVisibility(DesignerSerializationVisibility.Hidden)]
		public override string Text
		{
			get => base.Text;
			set
			{
				if (DesignMode) return;
				throw new InvalidOperationException("window title can only be changed by calling " + nameof(UpdateWindowTitle) + " (which calls " + nameof(WindowTitle) + " getter)");
			}
		}

		protected virtual string WindowTitle => WindowTitleStatic;

		/// <remarks>To enforce the "static title" semantics for implementations, this getter will be called once and cached.</remarks>
		protected virtual string WindowTitleStatic
		{
			get
			{
				if (DesignMode) return PLACEHOLDER_TITLE;
#pragma warning disable CA1065 // yes, really throw
				throw new NotImplementedException("you have to implement this; the Designer prevents this from being an abstract method");
#pragma warning restore CA1065
			}
		}

		public FormBase() => base.Text = PLACEHOLDER_TITLE;

		protected override void CreateHandle()
		{
			// Mono's XplatUIX11 subtracts window decorations from MinimumSize when setting
			// WM_NORMAL_HINTS, which yields a negative min_height when MinimumSize is unset/small
			// and causes strict XWayland bridges (e.g. xwayland-satellite) to abort on Wayland protocol error.
			if (OSTailoredCode.IsUnixHost && MinimumSize.Height < 64)
			{
				var minW = Math.Max(MinimumSize.Width, 128);
				var minH = 64;
				if (MaximumSize.Width > 0) minW = Math.Min(minW, MaximumSize.Width);
				if (MaximumSize.Height > 0) minH = Math.Min(minH, MaximumSize.Height);
				MinimumSize = new Size(minW, minH);
			}

			base.CreateHandle();
		}

		protected override void OnLoad(EventArgs e)
		{
			try
			{
				base.OnLoad(e);
			}
			catch (Exception ex)
			{
				using ExceptionBox box = new(ex);
				box.ShowDialog(owner: this);
				Close();
				return;
			}
			UpdateWindowTitle();

			if (MainMenuStrip != null)
			{
				MainMenuStrip.MenuActivate += (_, _) => MenuIsOpen = true;
				MainMenuStrip.MenuDeactivate += (_, _) => MenuIsOpen = false;
			}
		}

		public void UpdateWindowTitle()
			=> base.Text = Config?.UseStaticWindowTitles == true
				? (_windowTitleStatic ??= WindowTitleStatic)
				: WindowTitle;

		// Alt key hacks. We need this in order for hotkey bindings with alt to work.
		private const int WM_SYSCOMMAND = 0x0112;
		private const int SC_KEYMENU = 0xF100;
		internal void SendAltCombination(char character)
		{
			var m = new Message { WParam = new IntPtr(SC_KEYMENU), LParam = new IntPtr(character), Msg = WM_SYSCOMMAND, HWnd = Handle };
			if (character == ' ') base.WndProc(ref m);
			else if (character >= 'a' && character <= 'z') base.ProcessDialogChar(character);
		}

		internal void FocusToolStipMenu()
		{
			var m = new Message { WParam = new IntPtr(SC_KEYMENU), LParam = new IntPtr(0), Msg = WM_SYSCOMMAND, HWnd = Handle };
			base.WndProc(ref m);
		}

		protected override void WndProc(ref Message m)
		{
			if (!BlocksInputWhenFocused)
			{
				// this is necessary to trap plain alt keypresses so that only our hotkey system gets them
				if (m.Msg == WM_SYSCOMMAND)
				{
					if (m.WParam.ToInt32() == SC_KEYMENU && m.LParam == IntPtr.Zero)
					{
						return;
					}
				}
			}

			base.WndProc(ref m);
		}

		protected override bool ProcessDialogChar(char charCode)
		{
			if (BlocksInputWhenFocused) return base.ProcessDialogChar(charCode);
			// this is necessary to trap alt+char combinations so that only our hotkey system gets them
			return (ModifierKeys & Keys.Alt) != 0 || base.ProcessDialogChar(charCode);
		}
	}
}
