#nullable enable

using System.Collections.Generic;

using BizHawk.Common;

namespace BizHawk.Bizware.Input
{
	internal sealed class WaylandKeyMouseInput : IKeyMouseInput
	{
		private static readonly DistinctKey[] EvdevKeyMap = CreateEvdevKeyMap();

		private readonly byte[] _keyBitmap = new byte[32];
		private readonly bool[] _lastKeyState = new bool[256];

		private static DistinctKey[] CreateEvdevKeyMap()
		{
			var map = new DistinctKey[256];
			for (var i = 0; i < map.Length; i++) map[i] = DistinctKey.Unknown;

			// Linux input-event-codes.h (evdev keycodes)
			map[1] = DistinctKey.Escape;
			map[2] = DistinctKey.D1;
			map[3] = DistinctKey.D2;
			map[4] = DistinctKey.D3;
			map[5] = DistinctKey.D4;
			map[6] = DistinctKey.D5;
			map[7] = DistinctKey.D6;
			map[8] = DistinctKey.D7;
			map[9] = DistinctKey.D8;
			map[10] = DistinctKey.D9;
			map[11] = DistinctKey.D0;
			map[12] = DistinctKey.OemMinus;
			map[13] = DistinctKey.OemPlus;
			map[14] = DistinctKey.Back;
			map[15] = DistinctKey.Tab;
			map[16] = DistinctKey.Q;
			map[17] = DistinctKey.W;
			map[18] = DistinctKey.E;
			map[19] = DistinctKey.R;
			map[20] = DistinctKey.T;
			map[21] = DistinctKey.Y;
			map[22] = DistinctKey.U;
			map[23] = DistinctKey.I;
			map[24] = DistinctKey.O;
			map[25] = DistinctKey.P;
			map[26] = DistinctKey.OemOpenBrackets;
			map[27] = DistinctKey.OemCloseBrackets;
			map[28] = DistinctKey.Return;
			map[29] = DistinctKey.LeftCtrl;
			map[30] = DistinctKey.A;
			map[31] = DistinctKey.S;
			map[32] = DistinctKey.D;
			map[33] = DistinctKey.F;
			map[34] = DistinctKey.G;
			map[35] = DistinctKey.H;
			map[36] = DistinctKey.J;
			map[37] = DistinctKey.K;
			map[38] = DistinctKey.L;
			map[39] = DistinctKey.OemSemicolon;
			map[40] = DistinctKey.OemQuotes;
			map[41] = DistinctKey.OemTilde;
			map[42] = DistinctKey.LeftShift;
			map[43] = DistinctKey.OemPipe;
			map[44] = DistinctKey.Z;
			map[45] = DistinctKey.X;
			map[46] = DistinctKey.C;
			map[47] = DistinctKey.V;
			map[48] = DistinctKey.B;
			map[49] = DistinctKey.N;
			map[50] = DistinctKey.M;
			map[51] = DistinctKey.OemComma;
			map[52] = DistinctKey.OemPeriod;
			map[53] = DistinctKey.OemQuestion;
			map[54] = DistinctKey.RightShift;
			map[55] = DistinctKey.Multiply;
			map[56] = DistinctKey.LeftAlt;
			map[57] = DistinctKey.Space;
			map[58] = DistinctKey.CapsLock;
			map[59] = DistinctKey.F1;
			map[60] = DistinctKey.F2;
			map[61] = DistinctKey.F3;
			map[62] = DistinctKey.F4;
			map[63] = DistinctKey.F5;
			map[64] = DistinctKey.F6;
			map[65] = DistinctKey.F7;
			map[66] = DistinctKey.F8;
			map[67] = DistinctKey.F9;
			map[68] = DistinctKey.F10;
			map[69] = DistinctKey.NumLock;
			map[70] = DistinctKey.Scroll;
			map[71] = DistinctKey.NumPad7;
			map[72] = DistinctKey.NumPad8;
			map[73] = DistinctKey.NumPad9;
			map[74] = DistinctKey.Subtract;
			map[75] = DistinctKey.NumPad4;
			map[76] = DistinctKey.NumPad5;
			map[77] = DistinctKey.NumPad6;
			map[78] = DistinctKey.Add;
			map[79] = DistinctKey.NumPad1;
			map[80] = DistinctKey.NumPad2;
			map[81] = DistinctKey.NumPad3;
			map[82] = DistinctKey.NumPad0;
			map[83] = DistinctKey.Decimal;
			map[86] = DistinctKey.OemBackslash;
			map[87] = DistinctKey.F11;
			map[88] = DistinctKey.F12;
			map[96] = DistinctKey.NumPadEnter;
			map[97] = DistinctKey.RightCtrl;
			map[98] = DistinctKey.Divide;
			map[99] = DistinctKey.PrintScreen;
			map[100] = DistinctKey.RightAlt;
			map[102] = DistinctKey.Home;
			map[103] = DistinctKey.Up;
			map[104] = DistinctKey.PageUp;
			map[105] = DistinctKey.Left;
			map[106] = DistinctKey.Right;
			map[107] = DistinctKey.End;
			map[108] = DistinctKey.Down;
			map[109] = DistinctKey.PageDown;
			map[110] = DistinctKey.Insert;
			map[111] = DistinctKey.Delete;
			map[113] = DistinctKey.VolumeMute;
			map[114] = DistinctKey.VolumeDown;
			map[115] = DistinctKey.VolumeUp;
			map[119] = DistinctKey.Pause;
			map[125] = DistinctKey.LWin;
			map[126] = DistinctKey.RWin;
			map[127] = DistinctKey.Apps;
			map[183] = DistinctKey.F13;
			map[184] = DistinctKey.F14;
			map[185] = DistinctKey.F15;
			map[186] = DistinctKey.F16;
			map[187] = DistinctKey.F17;
			map[188] = DistinctKey.F18;
			map[189] = DistinctKey.F19;
			map[190] = DistinctKey.F20;
			map[191] = DistinctKey.F21;
			map[192] = DistinctKey.F22;
			map[193] = DistinctKey.F23;
			map[194] = DistinctKey.F24;

			return map;
		}

		public void Dispose()
		{
		}

		public IEnumerable<KeyEvent> UpdateKeyInputs(bool handleAltKbLayouts)
		{
			WaylandImports.mwf_wl_get_key_bitmap(_keyBitmap);
			var keyEvents = new List<KeyEvent>();
			for (var keycode = 0; keycode < 256; keycode++)
			{
				var key = EvdevKeyMap[keycode];
				if (key != DistinctKey.Unknown)
				{
					var pressed = (_keyBitmap[keycode >> 3] & (1 << (keycode & 7))) != 0;
					if (_lastKeyState[keycode] != pressed)
					{
						keyEvents.Add(new(key, Pressed: pressed));
						_lastKeyState[keycode] = pressed;
					}
				}
			}

			return keyEvents;
		}

		public (int DeltaX, int DeltaY) UpdateMouseInput()
		{
			WaylandImports.mwf_wl_consume_relative_mouse(out var dx, out var dy);
			return ((int)dx, (int)dy);
		}
	}
}
