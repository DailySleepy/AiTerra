using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Xna.Framework;
using Terraria;

namespace AiTerra
{
	// 【召 boss 前先看一眼】(12-06 克 K12:/tile_use 按石巨人祭坛一按就召。那两把团灭的三个原因 ——
	// 重生点在神庙(护士撤退全 skipped)、神庙太黑、出生点/护士 —— 召之前都看得出来)。
	// 只警告不拦:/tile_use 按祭坛、/summon 用召唤物的回包和状态里带 precheck(字符串数组,空 = 没发现问题),也记进日志。
	//   ① 重生点离最近的护士超过 NurseRetreat.NurseFarCells 格 → 打 boss 残血时护士撤退会失效
	//   ② 召唤点一圈太暗(只在本机算得出光照的范围里看:离人一屏以内)
	//   ③ 队友不在召唤点附近(活着、MateNearCells 格内的一个都没有)
	public static class BossPrecheck
	{
		const int MateNearCells = 150;
		// 一屏以内光照图才是算过的;再远 Lighting.Brightness 读出来是 0,不能当"黑"
		const int LitCols = 50, LitRows = 28;
		const int DarkCols = 25, DarkRows = 12;
		const float DarkAvg = 0.30f;

		public static List<string> Check(Player p, int x, int y)
		{
			var w = new List<string>();
			if (p == null || !p.active) return w;
			if (!NurseRetreat.SpawnNearNurse(p, out _, out string nt))
				w.Add($"spawn_far_from_nurse: {nt}。打 boss 残血时护士撤退会失效(回城够不着护士),要用就先 /set_spawn 到护士 {NurseRetreat.NurseFarCells} 格内的床");
			string dark = Dark(p, x, y);
			if (dark.Length > 0) w.Add(dark);
			string mates = Mates(p, x, y);
			if (mates.Length > 0) w.Add(mates);
			w.AddRange(SupplyWatch.PrecheckWarnings(p));
			return w;
		}

		// 召唤点一圈(左右 DarkCols、上下 DarkRows)空着的格的平均亮度
		static string Dark(Player p, int x, int y)
		{
			int px = (int)(p.Center.X / 16f), py = (int)(p.Center.Y / 16f);
			if (Math.Abs(px - x) > LitCols || Math.Abs(py - y) > LitRows) return "";   // 离得远,到了再看(召之前会再查一次)
			float sum = 0f; int n = 0;
			for (int yy = y - DarkRows; yy <= y + DarkRows; yy += 2)
				for (int xx = x - DarkCols; xx <= x + DarkCols; xx += 3)
				{
					if (!Predicates.InBounds(xx, yy) || Predicates.IsWall(xx, yy)) continue;
					sum += Lighting.Brightness(xx, yy); n++;
				}
			if (n < 10) return "";
			float avg = sum / n;
			return avg < DarkAvg
				? $"too_dark: 召唤点 ({x},{y}) 一圈平均亮度 {avg:0.00}(低于 {DarkAvg:0.00}),打起来看不清拳头/弹幕;先插火把(石巨人会打灭火把,用活火块、粘性荧光棒更稳)"
				: "";
		}

		static string Mates(Player p, int x, int y)
		{
			if (Main.netMode != Terraria.ID.NetmodeID.MultiplayerClient) return "";
			var c = new Vector2(x * 16f + 8f, y * 16f + 8f);
			var far = new List<string>();
			int near = 0, any = 0;
			for (int i = 0; i < Main.maxPlayers; i++)
			{
				var m = Main.player[i];
				if (m == null || !m.active || i == Main.myPlayer) continue;
				if (p.team != 0 && m.team != p.team) continue;
				any++;
				int d = (int)(Vector2.Distance(m.Center, c) / 16f);
				if (!m.dead && d <= MateNearCells) { near++; continue; }
				far.Add(m.dead ? $"{m.name}(死了)" : $"{m.name}(离召唤点 {d} 格)");
			}
			if (any == 0 || near > 0 && far.Count == 0) return "";
			return near == 0
				? $"mates_away: 队友都不在召唤点 {MateNearCells} 格内:{string.Join("、", far)};一个人召,残血时护士撤退不会回城(场上只剩自己),最好等队友到了再召"
				: $"mates_partly_away: 还有队友不在召唤点 {MateNearCells} 格内:{string.Join("、", far)}";
		}

		public static string Json(List<string> w) => "[" + string.Join(",", w.Select(s => "\"" + HttpServerSystem.JsonEscPublic(s) + "\"")) + "]";
	}
}
