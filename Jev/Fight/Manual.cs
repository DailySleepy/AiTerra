using Terraria;

namespace AiTerra
{
	// 人工模式总闸(P 键 / HTTP /manual):开着时操控层统一收口让给人手;切入人工时顺带清理残留控制态
	public static class Manual
	{
		public static bool On;

		public static void Set(bool on, string source = null)
		{
			bool entering = on && !On;
			On = on;
			if (entering)
			{
				Combat.Stop();
				Dodge.YieldForWork();
				WofFight.Set(false, "转人工");
				PlanteraLure.Stop("转人工");
				BroomRide.StopFly("转人工");
				Bot.Oxygen.Reset();
				KeyPress.Clear();
				HttpServerSystem.PendingControl = null;
				StateSnapshotPlayer.JumpPlaceEnabled = false;
				Halt.All();
			}
			string tag = string.IsNullOrEmpty(source) ? "" : $" ({source})";
			DiagLog.Write("[manual] " + (on ? "转人工" : "恢复自动") + tag);
		}

		public static void Toggle()
		{
			bool human = !On;
			Set(human, "key");
			string banner = human ? "人工" : "自动";
			Main.NewText($"[AiTerra] {banner}", 255, 220, 120);
		}
	}
}
