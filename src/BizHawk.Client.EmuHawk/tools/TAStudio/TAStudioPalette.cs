using System.Drawing;

namespace BizHawk.Client.EmuHawk
{
	/// <remarks>
	/// TODO these colours are obviously related in some way, calculate the lighter/darker shades from a base colour
	/// (I've already used CurrentFrame_InputLog in the definition of SeekFrame_InputLog, they differed only in alpha)
	/// --yoshi
	/// </remarks>
	public readonly struct TAStudioPalette
	{
		private static readonly TAStudioPalette LegacyDefault = new(
			currentFrame_InputLog: Color.FromArgb(0xB5, 0xE7, 0xF7),
			greenZone_FrameCol: Color.FromArgb(0xDD, 0xFF, 0xDD),
			greenZone_InputLog: Color.FromArgb(0xD2, 0xF9, 0xD3),
			greenZone_InputLog_Stated: Color.FromArgb(0xC4, 0xF7, 0xC8),
			greenZone_InputLog_Invalidated: Color.FromArgb(0xE0, 0xFB, 0xE0),
			lagZone_FrameCol: Color.FromArgb(0xFF, 0xDC, 0xDD),
			lagZone_InputLog: Color.FromArgb(0xF4, 0xDA, 0xDA),
			lagZone_InputLog_Stated: Color.FromArgb(0xF0, 0xD0, 0xD2),
			lagZone_InputLog_Invalidated: Color.FromArgb(0xF7, 0xE5, 0xE5),
			marker_FrameCol: Color.FromArgb(0xF7, 0xFF, 0xC9),
			analogEdit_Col: Color.FromArgb(0x90, 0x90, 0x70));

		public static readonly TAStudioPalette Default = new(
//			currentFrame_FrameCol: Color.FromArgb(0xCF, 0xED, 0xFC),
			currentFrame_InputLog: Color.FromArgb(0x8F, 0xD4, 0xF4),
			greenZone_FrameCol: Color.FromArgb(0xC8, 0xF2, 0xC8),
			greenZone_InputLog: Color.FromArgb(0xB8, 0xEE, 0xBA),
			greenZone_InputLog_Stated: Color.FromArgb(0x9C, 0xE3, 0xA1),
			greenZone_InputLog_Invalidated: Color.FromArgb(0xD8, 0xF7, 0xD9),
			lagZone_FrameCol: Color.FromArgb(0xF7, 0xC6, 0xC8),
			lagZone_InputLog: Color.FromArgb(0xF2, 0xBE, 0xBF),
			lagZone_InputLog_Stated: Color.FromArgb(0xE8, 0xA6, 0xA9),
			lagZone_InputLog_Invalidated: Color.FromArgb(0xF8, 0xDA, 0xDA),
			marker_FrameCol: Color.FromArgb(0xF4, 0xF0, 0x98),
			analogEdit_Col: Color.FromArgb(0x90, 0x90, 0x70)); // SuuperW: When editing an analog value, it will be a gray color.

		public static readonly TAStudioPalette Dark = new(
			currentFrame_InputLog: Color.FromArgb(0x25, 0x63, 0x8F),
			greenZone_FrameCol: Color.FromArgb(0x2D, 0x5E, 0x38),
			greenZone_InputLog: Color.FromArgb(0x25, 0x52, 0x30),
			greenZone_InputLog_Stated: Color.FromArgb(0x1D, 0x44, 0x27),
			greenZone_InputLog_Invalidated: Color.FromArgb(0x36, 0x64, 0x40),
			lagZone_FrameCol: Color.FromArgb(0x6E, 0x32, 0x38),
			lagZone_InputLog: Color.FromArgb(0x62, 0x2B, 0x30),
			lagZone_InputLog_Stated: Color.FromArgb(0x52, 0x22, 0x27),
			lagZone_InputLog_Invalidated: Color.FromArgb(0x74, 0x3A, 0x40),
			marker_FrameCol: Color.FromArgb(0x6B, 0x64, 0x24),
			analogEdit_Col: Color.FromArgb(0x66, 0x66, 0x4C));

		private bool EqualsPalette(in TAStudioPalette other) =>
			CurrentFrame_InputLog.ToArgb() == other.CurrentFrame_InputLog.ToArgb()
			&& GreenZone_FrameCol.ToArgb() == other.GreenZone_FrameCol.ToArgb()
			&& GreenZone_InputLog.ToArgb() == other.GreenZone_InputLog.ToArgb()
			&& GreenZone_InputLog_Stated.ToArgb() == other.GreenZone_InputLog_Stated.ToArgb()
			&& GreenZone_InputLog_Invalidated.ToArgb() == other.GreenZone_InputLog_Invalidated.ToArgb()
			&& LagZone_FrameCol.ToArgb() == other.LagZone_FrameCol.ToArgb()
			&& LagZone_InputLog.ToArgb() == other.LagZone_InputLog.ToArgb()
			&& LagZone_InputLog_Stated.ToArgb() == other.LagZone_InputLog_Stated.ToArgb()
			&& LagZone_InputLog_Invalidated.ToArgb() == other.LagZone_InputLog_Invalidated.ToArgb()
			&& Marker_FrameCol.ToArgb() == other.Marker_FrameCol.ToArgb()
			&& AnalogEdit_Col.ToArgb() == other.AnalogEdit_Col.ToArgb();

		public bool IsDefault => EqualsPalette(in Default) || EqualsPalette(in LegacyDefault);

//		public readonly Color CurrentFrame_FrameCol;

		public readonly Color CurrentFrame_InputLog;

//		public readonly Color SeekFrame_InputLog;

		public readonly Color GreenZone_FrameCol;

		public readonly Color GreenZone_InputLog;

		public readonly Color GreenZone_InputLog_Stated;

		public readonly Color GreenZone_InputLog_Invalidated;

		public readonly Color LagZone_FrameCol;

		public readonly Color LagZone_InputLog;

		public readonly Color LagZone_InputLog_Stated;

		public readonly Color LagZone_InputLog_Invalidated;

		public readonly Color Marker_FrameCol;

		public readonly Color AnalogEdit_Col;

		public TAStudioPalette(
//			Color currentFrame_FrameCol,
			Color currentFrame_InputLog,
			Color greenZone_FrameCol,
			Color greenZone_InputLog,
			Color greenZone_InputLog_Stated,
			Color greenZone_InputLog_Invalidated,
			Color lagZone_FrameCol,
			Color lagZone_InputLog,
			Color lagZone_InputLog_Stated,
			Color lagZone_InputLog_Invalidated,
			Color marker_FrameCol,
			Color analogEdit_Col)
		{
//			CurrentFrame_FrameCol = currentFrame_FrameCol;
			CurrentFrame_InputLog = currentFrame_InputLog;
//			SeekFrame_InputLog = Color.FromArgb(0x70, currentFrame_InputLog);
			GreenZone_FrameCol = greenZone_FrameCol;
			GreenZone_InputLog = greenZone_InputLog;
			GreenZone_InputLog_Stated = greenZone_InputLog_Stated;
			GreenZone_InputLog_Invalidated = greenZone_InputLog_Invalidated;
			LagZone_FrameCol = lagZone_FrameCol;
			LagZone_InputLog = lagZone_InputLog;
			LagZone_InputLog_Stated = lagZone_InputLog_Stated;
			LagZone_InputLog_Invalidated = lagZone_InputLog_Invalidated;
			Marker_FrameCol = marker_FrameCol;
			AnalogEdit_Col = analogEdit_Col;
		}
	}
}
