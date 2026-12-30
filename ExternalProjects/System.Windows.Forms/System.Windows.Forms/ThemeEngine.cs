// Permission is hereby granted, free of charge, to any person obtaining
// a copy of this software and associated documentation files (the
// "Software"), to deal in the Software without restriction, including
// without limitation the rights to use, copy, modify, merge, publish,
// distribute, sublicense, and/or sell copies of the Software, and to
// permit persons to whom the Software is furnished to do so, subject to
// the following conditions:
//
// The above copyright notice and this permission notice shall be
// included in all copies or substantial portions of the Software.
//
// THE SOFTWARE IS PROVIDED "AS IS", WITHOUT WARRANTY OF ANY KIND,
// EXPRESS OR IMPLIED, INCLUDING BUT NOT LIMITED TO THE WARRANTIES OF
// MERCHANTABILITY, FITNESS FOR A PARTICULAR PURPOSE AND
// NONINFRINGEMENT. IN NO EVENT SHALL THE AUTHORS OR COPYRIGHT HOLDERS BE
// LIABLE FOR ANY CLAIM, DAMAGES OR OTHER LIABILITY, WHETHER IN AN ACTION
// OF CONTRACT, TORT OR OTHERWISE, ARISING FROM, OUT OF OR IN CONNECTION
// WITH THE SOFTWARE OR THE USE OR OTHER DEALINGS IN THE SOFTWARE.
//
// Copyright (c) 2004-2006 Novell, Inc.
//
// Authors:
//	Jordi Mas i Hernandez, jordi@ximian.com
//

using System;
using System.Collections;
using System.Drawing;
using System.Reflection;

namespace System.Windows.Forms
{
	internal class ThemeEngine
	{
		static private Theme theme = null;
		static private bool is_dark_mode = false;
		static private int[] known_color_table = null;

		static ThemeEngine ()
		{
			ApplySystemPalette (false);
			theme = new ThemeWin32Classic ();
		}

		public static Theme Current {
			get { return theme; }
		}

		public static bool IsDarkMode {
			get { return is_dark_mode; }
		}

		public static void SetColorScheme (bool dark)
		{
			bool changed = (is_dark_mode != dark);
			is_dark_mode = dark;
			ApplySystemPalette (dark);
			if (theme != null) {
				theme.ResPool.Clear ();
				theme.ResetDefaults ();
			}
			ToolStripManager.RefreshTheme ();
			if (changed) {
				RefreshOpenForms ();
			}
		}

		private static void SetKnownColor (KnownColor kc, Color value)
		{
			if (known_color_table == null) {
				Type kct = typeof (Color).Assembly.GetType ("System.Drawing.KnownColorTable");
				if (kct != null) {
					MethodInfo ensure = kct.GetMethod ("EnsureColorTable", BindingFlags.Static | BindingFlags.NonPublic);
					if (ensure != null) ensure.Invoke (null, null);
					FieldInfo tblField = kct.GetField ("s_colorTable", BindingFlags.Static | BindingFlags.NonPublic);
					if (tblField != null) {
						known_color_table = tblField.GetValue (null) as int[];
					}
				}
			}
			if (known_color_table != null) {
				int idx = (int) kc;
				if (idx >= 0 && idx < known_color_table.Length) {
					known_color_table [idx] = value.ToArgb ();
				}
			}
		}

		private static void ResetCachedSystemResources ()
		{
			try {
				FieldInfo[] penFields = typeof (SystemPens).GetFields (BindingFlags.Static | BindingFlags.NonPublic);
				for (int i = 0; i < penFields.Length; i++) {
					if (penFields [i].FieldType == typeof (Pen)) {
						penFields [i].SetValue (null, null);
					}
				}
			} catch {
			}

			try {
				FieldInfo keyField = typeof (SystemBrushes).GetField ("s_systemBrushesKey", BindingFlags.Static | BindingFlags.NonPublic);
				object sbKey = keyField != null ? keyField.GetValue (null) : null;
				Type gdip = typeof (Color).Assembly.GetType ("System.Drawing.SafeNativeMethods+Gdip");
				if (sbKey != null && gdip != null) {
					PropertyInfo tdProp = gdip.GetProperty ("ThreadData", BindingFlags.Static | BindingFlags.NonPublic);
					IDictionary td = tdProp != null ? tdProp.GetValue (null, null) as IDictionary : null;
					if (td != null) {
						td.Remove (sbKey);
					}
				}
			} catch {
			}
		}

		private static void ApplySystemPalette (bool dark)
		{
			if (!dark) {
				// Wine default Light theme (light.msstyles) palette — zero external/GTK color dependencies
				SetKnownColor (KnownColor.Control, Color.FromArgb (240, 240, 240));
				SetKnownColor (KnownColor.ButtonFace, Color.FromArgb (240, 240, 240));
				SetKnownColor (KnownColor.ControlLight, Color.FromArgb (227, 227, 227));
				SetKnownColor (KnownColor.ControlLightLight, Color.FromArgb (255, 255, 255));
				SetKnownColor (KnownColor.ButtonHighlight, Color.FromArgb (255, 255, 255));
				SetKnownColor (KnownColor.ControlDark, Color.FromArgb (160, 160, 160));
				SetKnownColor (KnownColor.ButtonShadow, Color.FromArgb (160, 160, 160));
				SetKnownColor (KnownColor.ControlDarkDark, Color.FromArgb (105, 105, 105));
				SetKnownColor (KnownColor.ControlText, Color.FromArgb (0, 0, 0));

				SetKnownColor (KnownColor.Window, Color.FromArgb (255, 255, 255));
				SetKnownColor (KnownColor.WindowText, Color.FromArgb (0, 0, 0));
				SetKnownColor (KnownColor.WindowFrame, Color.FromArgb (100, 100, 100));

				SetKnownColor (KnownColor.Menu, Color.FromArgb (240, 240, 240));
				SetKnownColor (KnownColor.MenuBar, Color.FromArgb (240, 240, 240));
				SetKnownColor (KnownColor.MenuText, Color.FromArgb (0, 0, 0));
				SetKnownColor (KnownColor.MenuHighlight, Color.FromArgb (48, 150, 250));

				SetKnownColor (KnownColor.Highlight, Color.FromArgb (48, 150, 250));
				SetKnownColor (KnownColor.HighlightText, Color.FromArgb (255, 255, 255));
				SetKnownColor (KnownColor.HotTrack, Color.FromArgb (0, 102, 204));
				SetKnownColor (KnownColor.GrayText, Color.FromArgb (109, 109, 109));

				SetKnownColor (KnownColor.ScrollBar, Color.FromArgb (200, 200, 200));
				SetKnownColor (KnownColor.AppWorkspace, Color.FromArgb (171, 171, 171));
				SetKnownColor (KnownColor.Desktop, Color.FromArgb (0, 0, 0));

				SetKnownColor (KnownColor.ActiveCaption, Color.FromArgb (153, 180, 209));
				SetKnownColor (KnownColor.GradientActiveCaption, Color.FromArgb (185, 209, 234));
				SetKnownColor (KnownColor.ActiveCaptionText, Color.FromArgb (0, 0, 0));
				SetKnownColor (KnownColor.ActiveBorder, Color.FromArgb (180, 180, 180));

				SetKnownColor (KnownColor.InactiveCaption, Color.FromArgb (191, 205, 219));
				SetKnownColor (KnownColor.GradientInactiveCaption, Color.FromArgb (215, 228, 242));
				SetKnownColor (KnownColor.InactiveCaptionText, Color.FromArgb (67, 78, 84));
				SetKnownColor (KnownColor.InactiveBorder, Color.FromArgb (244, 247, 252));

				SetKnownColor (KnownColor.Info, Color.FromArgb (255, 255, 225));
				SetKnownColor (KnownColor.InfoText, Color.FromArgb (0, 0, 0));
			} else {
				// Dark variant derived from Wine Light theme
				SetKnownColor (KnownColor.Control, Color.FromArgb (45, 45, 48));
				SetKnownColor (KnownColor.ButtonFace, Color.FromArgb (45, 45, 48));
				SetKnownColor (KnownColor.ControlLight, Color.FromArgb (62, 62, 66));
				SetKnownColor (KnownColor.ControlLightLight, Color.FromArgb (82, 82, 88));
				SetKnownColor (KnownColor.ButtonHighlight, Color.FromArgb (82, 82, 88));
				SetKnownColor (KnownColor.ControlDark, Color.FromArgb (28, 28, 30));
				SetKnownColor (KnownColor.ButtonShadow, Color.FromArgb (28, 28, 30));
				SetKnownColor (KnownColor.ControlDarkDark, Color.FromArgb (18, 18, 20));
				SetKnownColor (KnownColor.ControlText, Color.FromArgb (240, 240, 240));

				SetKnownColor (KnownColor.Window, Color.FromArgb (30, 30, 32));
				SetKnownColor (KnownColor.WindowText, Color.FromArgb (240, 240, 240));
				SetKnownColor (KnownColor.WindowFrame, Color.FromArgb (70, 70, 74));

				SetKnownColor (KnownColor.Menu, Color.FromArgb (37, 37, 40));
				SetKnownColor (KnownColor.MenuBar, Color.FromArgb (45, 45, 48));
				SetKnownColor (KnownColor.MenuText, Color.FromArgb (240, 240, 240));
				SetKnownColor (KnownColor.MenuHighlight, Color.FromArgb (48, 150, 250));

				SetKnownColor (KnownColor.Highlight, Color.FromArgb (48, 150, 250));
				SetKnownColor (KnownColor.HighlightText, Color.FromArgb (255, 255, 255));
				SetKnownColor (KnownColor.HotTrack, Color.FromArgb (77, 166, 255));
				SetKnownColor (KnownColor.GrayText, Color.FromArgb (130, 130, 135));

				SetKnownColor (KnownColor.ScrollBar, Color.FromArgb (56, 56, 60));
				SetKnownColor (KnownColor.AppWorkspace, Color.FromArgb (32, 32, 35));
				SetKnownColor (KnownColor.Desktop, Color.FromArgb (18, 18, 20));

				SetKnownColor (KnownColor.ActiveCaption, Color.FromArgb (38, 64, 96));
				SetKnownColor (KnownColor.GradientActiveCaption, Color.FromArgb (48, 82, 122));
				SetKnownColor (KnownColor.ActiveCaptionText, Color.FromArgb (240, 240, 240));
				SetKnownColor (KnownColor.ActiveBorder, Color.FromArgb (70, 70, 74));

				SetKnownColor (KnownColor.InactiveCaption, Color.FromArgb (52, 52, 56));
				SetKnownColor (KnownColor.GradientInactiveCaption, Color.FromArgb (60, 60, 64));
				SetKnownColor (KnownColor.InactiveCaptionText, Color.FromArgb (165, 165, 170));
				SetKnownColor (KnownColor.InactiveBorder, Color.FromArgb (42, 42, 45));

				SetKnownColor (KnownColor.Info, Color.FromArgb (48, 48, 52));
				SetKnownColor (KnownColor.InfoText, Color.FromArgb (240, 240, 240));
			}

			ResetCachedSystemResources ();
		}

		private static void RefreshControlRecursive (Control c)
		{
			if (c == null || c.IsDisposed) return;
			if (c.IsHandleCreated) {
				c.Invalidate (true);
			}
			for (int i = 0; i < c.Controls.Count; i++) {
				RefreshControlRecursive (c.Controls [i]);
			}
		}

		private static void RefreshOpenForms ()
		{
			try {
				FormCollection forms = Application.OpenForms;
				Form[] snapshot = new Form [forms.Count];
				for (int i = 0; i < snapshot.Length; i++) {
					snapshot [i] = forms [i];
				}
				for (int i = 0; i < snapshot.Length; i++) {
					RefreshControlRecursive (snapshot [i]);
				}
			} catch {
			}
		}
	}
}
